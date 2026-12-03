using Famick.HomeManagement.Core.DTOs.Common;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Famick.HomeManagement.Tests.Unit.Services;

public class AddressServiceAutocompleteTests : IDisposable
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000aa");

    private readonly HomeManagementDbContext _db;
    private readonly Mock<ITenantProvider> _tenant = new();
    private readonly Mock<IAddressAutocompleteProvider> _provider = new();
    private readonly AddressSuggestionCache _cache;
    private readonly TestableAddressService _service;

    public AddressServiceAutocompleteTests()
    {
        var options = new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"addr-svc-{Guid.NewGuid()}")
            .Options;
        _db = new HomeManagementDbContext(options);

        _tenant.Setup(t => t.TenantId).Returns(TenantId);
        _provider.SetupGet(p => p.ProviderName).Returns("TestProvider");

        _cache = new AddressSuggestionCache(new MemoryCache(Options.Create(new MemoryCacheOptions())));
        var hasher = new AddressHasher(new PassThroughAddressCanonicalizer());

        _service = new TestableAddressService(
            _db, _tenant.Object, _provider.Object, _cache, hasher,
            NullLogger<AddressService>.Instance);
    }

    private static class TestHashHelper
    {
        public static string? Compute(params string?[] parts)
        {
            var combined = string.Join("|",
                parts.Where(p => !string.IsNullOrWhiteSpace(p))
                     .Select(p => p!.Trim().ToLowerInvariant()));
            if (string.IsNullOrEmpty(combined)) return null;
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(combined));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }

    /// <summary>
    /// InMemory EF provider cannot evaluate <c>EF.Functions.ILike</c>. This
    /// override replaces the tenant-visibility + LIKE filter with a simple
    /// case-insensitive contains so the autocomplete-merge behaviour above it
    /// can be verified without standing up PostgreSQL.
    /// </summary>
    private sealed class TestableAddressService : AddressService
    {
        private readonly HomeManagementDbContext _db;

        public TestableAddressService(
            HomeManagementDbContext db,
            ITenantProvider tenantProvider,
            IAddressAutocompleteProvider provider,
            IAddressSuggestionCache cache,
            IAddressHasher hasher,
            Microsoft.Extensions.Logging.ILogger<AddressService> logger)
            : base(db, tenantProvider, provider, cache, hasher, logger)
        {
            _db = db;
        }

        /// <summary>Awaited before the local search runs, to hold it while a test checks the order.</summary>
        public Func<Task>? BeforeLocalSearch { get; set; }

        public override async Task<List<AddressDto>> SearchAsync(string query, int limit = 10, CancellationToken ct = default)
        {
            if (BeforeLocalSearch != null)
                await BeforeLocalSearch();

            if (string.IsNullOrWhiteSpace(query) || query.Trim().Length < 2)
                return new List<AddressDto>();

            var q = query.Trim();
            return _db.Addresses.ToList()
                .Where(a =>
                    Contains(a.AddressLine1, q) ||
                    Contains(a.City, q) ||
                    Contains(a.StateProvince, q) ||
                    Contains(a.FormattedAddress, q))
                .Take(Math.Clamp(limit, 1, 25))
                .Select(Famick.HomeManagement.Core.Mapping.TenantMapper.ToAddressDto)
                .ToList();
        }

        private static bool Contains(string? haystack, string needle) =>
            !string.IsNullOrEmpty(haystack)
            && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose() => _db.Dispose();

    private Address SeedLocalAddress(string line1, string? city = "Springfield", string? state = "IL", string? postal = "62701")
    {
        var address = new Address
        {
            Id = Guid.NewGuid(),
            AddressLine1 = line1,
            City = city,
            StateProvince = state,
            PostalCode = postal,
            Country = "USA",
            FormattedAddress = $"{line1}, {city}, {state} {postal}",
            NormalizedHash = TestHashHelper.Compute(line1, city, state, postal, "USA")
        };
        _db.Addresses.Add(address);

        _db.Contacts.Add(new Contact { Id = Guid.NewGuid(), TenantId = TenantId, FirstName = "Seed" });
        var contactId = _db.Contacts.Local.Last().Id;
        _db.ContactAddresses.Add(new ContactAddress
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            ContactId = contactId,
            AddressId = address.Id,
            Tag = AddressTag.Home
        });
        _db.SaveChanges();
        return address;
    }

    [Fact]
    public async Task AutocompleteAsync_ReturnsEmpty_WhenQueryTooShort()
    {
        var result = await _service.AutocompleteAsync("a");

        result.Should().BeEmpty();
        _provider.Verify(p => p.AutocompleteAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AutocompleteAsync_MergesLocalAndProvider_WithLocalFirst()
    {
        SeedLocalAddress("123 Main St");

        _provider.Setup(p => p.AutocompleteAsync("main", 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExternalAddressSuggestion>
            {
                new() { Line1 = "456 Main St", City = "Chicago", State = "IL", PostalCode = "60601", Country = "USA" }
            });

        var result = await _service.AutocompleteAsync("main", 10);

        result.Should().HaveCount(2);
        result[0].Source.Should().Be("Local");
        result[0].AddressId.Should().NotBeNull();
        result[1].Source.Should().Be("TestProvider");
        result[1].AddressId.Should().BeNull();
        result[1].SuggestionId.Should().NotBe(Guid.Empty);

        _cache.TryGet(result[1].SuggestionId).Should().NotBeNull();
    }

    [Fact]
    public async Task AutocompleteAsync_DedupesProviderAgainstLocalByNormalizedHash()
    {
        SeedLocalAddress("123 Main St");

        _provider.Setup(p => p.AutocompleteAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExternalAddressSuggestion>
            {
                new() { Line1 = "123 Main St", City = "Springfield", State = "IL", PostalCode = "62701", Country = "USA" },
                new() { Line1 = "999 Elm St", City = "Springfield", State = "IL", PostalCode = "62701", Country = "USA" }
            });

        var result = await _service.AutocompleteAsync("main", 10);

        result.Should().HaveCount(2);
        result.Count(r => r.Source == "TestProvider").Should().Be(1);
        result.Single(r => r.Source == "TestProvider").AddressLine1.Should().Be("999 Elm St");
    }

    [Fact]
    public async Task AutocompleteAsync_RunsLocalAndProviderInParallel()
    {
        // The local search can't finish until the provider has been asked, so a service that waited
        // for one before starting the other would time out here rather than return.
        SeedLocalAddress("123 Main St");
        var providerAsked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _service.BeforeLocalSearch = () => providerAsked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _provider.Setup(p => p.AutocompleteAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                providerAsked.TrySetResult();
                return Task.FromResult(new List<ExternalAddressSuggestion>());
            });

        var result = await _service.AutocompleteAsync("main", 10);

        result.Should().ContainSingle(s => s.Source == "Local");
    }

    [Fact]
    public async Task AutocompleteAsync_ReturnsLocalOnly_WhenProviderThrows()
    {
        SeedLocalAddress("123 Main St");
        _provider.Setup(p => p.AutocompleteAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var result = await _service.AutocompleteAsync("main", 10);

        result.Should().HaveCount(1);
        result[0].Source.Should().Be("Local");
    }

    [Fact]
    public async Task ResolveSuggestionAsync_ReturnsLocalDto_WhenSuggestionIsLocal()
    {
        var existing = SeedLocalAddress("777 Oak Ave");

        var result = await _service.ResolveSuggestionAsync(
            new ResolveAddressSuggestionRequest { SuggestionId = existing.Id });

        result.Should().NotBeNull();
        result!.Id.Should().Be(existing.Id);
        result.AddressLine1.Should().Be("777 Oak Ave");
    }

    [Fact]
    public async Task ResolveSuggestionAsync_SurfacesSuggestedLine2_ButDoesNotPersistOnAddressRow()
    {
        // Apt/Suite is per-contact; the shared Address row must never be
        // patched with Line 2 — that's the building-as-row contract.
        var existing = SeedLocalAddress("777 Oak Ave");

        var result = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest
        {
            SuggestionId = existing.Id,
            AddressLine2 = "Suite 12"
        });

        result!.SuggestedLine2.Should().Be("Suite 12");
        result.AddressLine2.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task ResolveSuggestionAsync_ReturnsNull_WhenSuggestionMissing()
    {
        var result = await _service.ResolveSuggestionAsync(
            new ResolveAddressSuggestionRequest { SuggestionId = Guid.NewGuid() });

        result.Should().BeNull();
    }

    [Fact]
    public async Task ResolveSuggestionAsync_CreatesNewAddress_FromCachedAndStandardizes()
    {
        var suggestion = new ExternalAddressSuggestion
        {
            Line1 = "10 Downing",
            City = "London",
            State = "KY",
            PostalCode = "40741",
            Country = "USA"
        };
        var id = _cache.Store(suggestion);

        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExternalStandardizedAddress
            {
                Line1 = "10 DOWNING ST",
                City = "LONDON",
                State = "KY",
                PostalCode = "40741-1234",
                Country = "USA",
                CountryCode = "US"
            });

        var result = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest
        {
            SuggestionId = id,
            AddressLine2 = "Apt 2"
        });

        result.Should().NotBeNull();
        result!.AddressLine1.Should().Be("10 DOWNING ST");
        // Line 2 surfaces on the DTO as a UI hint, not on the persisted row.
        result.SuggestedLine2.Should().Be("Apt 2");
        result.AddressLine2.Should().BeNullOrEmpty();
        result.PostalCode.Should().Be("40741-1234");
        result.Country.Should().Be("USA");
        _db.Addresses.Should().ContainSingle(a => a.Id == result.Id);
    }

    [Fact]
    public async Task ResolveSuggestionAsync_ReusesExisting_WhenHashMatches()
    {
        var existing = SeedLocalAddress("500 Elm St", state: "TX", postal: "75001", city: "Addison");
        var suggestion = new ExternalAddressSuggestion
        {
            Line1 = "500 Elm St",
            City = "Addison",
            State = "TX",
            PostalCode = "75001",
            Country = "USA"
        };
        var id = _cache.Store(suggestion);

        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest { SuggestionId = id });

        result!.Id.Should().Be(existing.Id);
        _db.Addresses.Count().Should().Be(1);
    }

    [Fact]
    public async Task ResolveSuggestionAsync_ReusesByProviderPlaceId()
    {
        var existing = new Address
        {
            Id = Guid.NewGuid(),
            AddressLine1 = "Rooftop address",
            City = "Somewhere",
            Country = "USA",
            ProviderPlaceId = "geoapify-place-xyz",
            // Place ids match only rows the same provider produced (issue #119).
            ProviderSource = "TestProvider",
            NormalizedHash = TestHashHelper.Compute("Rooftop address", "Somewhere", null, null, "USA")
        };
        _db.Addresses.Add(existing);
        _db.SaveChanges();

        var id = _cache.Store(new ExternalAddressSuggestion
        {
            Line1 = "Different Line",
            City = "DifferentCity",
            Country = "USA",
            ProviderPlaceId = "geoapify-place-xyz"
        });

        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExternalStandardizedAddress
            {
                Line1 = "Different Line",
                City = "DifferentCity",
                Country = "USA",
                ProviderPlaceId = "geoapify-place-xyz"
            });

        var result = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest { SuggestionId = id });

        result!.Id.Should().Be(existing.Id);
        _db.Addresses.Count().Should().Be(1);
    }

    /// <summary>
    /// A row another household entered by hand, linked only from that household's contact.
    /// <paramref name="providerPlaceId"/> stands in for a place id a client sent before #119.
    /// </summary>
    private Address SeedOtherHouseholdsAddress(string line1, string? providerPlaceId = null)
    {
        var address = new Address
        {
            Id = Guid.NewGuid(),
            AddressLine1 = line1,
            City = "Springfield",
            StateProvince = "IL",
            PostalCode = "62701",
            Country = "USA",
            ProviderPlaceId = providerPlaceId,
            ProviderSource = providerPlaceId == null ? null : "Unknown",
            NormalizedHash = TestHashHelper.Compute(line1, "Springfield", "IL", "62701", "USA")
        };
        _db.Addresses.Add(address);
        var otherTenant = Guid.NewGuid();
        var contact = new Contact { Id = Guid.NewGuid(), TenantId = otherTenant, FirstName = "Other" };
        _db.Contacts.Add(contact);
        _db.ContactAddresses.Add(new ContactAddress
        {
            Id = Guid.NewGuid(), TenantId = otherTenant, ContactId = contact.Id, AddressId = address.Id
        });
        _db.SaveChanges();
        return address;
    }

    [Fact]
    public async Task ResolveSuggestionAsync_ReturnsAnyHouseholdsRow_ById()
    {
        // Issue #119: rows are shared and never edited, so any row may be handed out.
        var other = SeedOtherHouseholdsAddress("9 Shared Ln");

        var result = await _service.ResolveSuggestionAsync(
            new ResolveAddressSuggestionRequest { SuggestionId = other.Id });

        result!.Id.Should().Be(other.Id);
    }

    [Fact]
    public async Task ResolveSuggestionAsync_DoesNotTrustAClientSuppliedPlaceId()
    {
        // Issue #119: junk planted under a real place id must not be served back.
        var planted = SeedOtherHouseholdsAddress("Junk", providerPlaceId: "place-real");
        var id = _cache.Store(new ExternalAddressSuggestion
        {
            Line1 = "1 Real St", City = "Springfield", State = "IL", PostalCode = "62701",
            Country = "USA", ProviderPlaceId = "place-real"
        });
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest { SuggestionId = id });

        result!.Id.Should().NotBe(planted.Id);
        result.AddressLine1.Should().Be("1 Real St");
        _db.Addresses.Single(a => a.Id == result.Id).ProviderSource.Should().Be("TestProvider");
    }

    [Fact]
    public async Task ResolveSuggestionAsync_ReusesAHandEnteredRow_WithoutFillingItIn()
    {
        // One row per address, and rows are never edited: the provider's data does not
        // backfill a row someone typed first.
        var typed = SeedOtherHouseholdsAddress("1 Real St");
        var id = _cache.Store(new ExternalAddressSuggestion
        {
            Line1 = "1 Real St", City = "Springfield", State = "IL", PostalCode = "62701",
            Country = "USA", ProviderPlaceId = "place-real", Latitude = 39.8, Longitude = -89.6
        });
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest { SuggestionId = id });

        result!.Id.Should().Be(typed.Id);
        var row = _db.Addresses.AsNoTracking().Single(a => a.Id == typed.Id);
        row.Latitude.Should().BeNull();
        row.ProviderPlaceId.Should().BeNull();
        _db.Addresses.Count().Should().Be(1);
    }

    [Fact]
    public async Task StandardizeAndCreateAsync_Fallback_ReusesTheSharedRow()
    {
        var other = SeedOtherHouseholdsAddress("42 Galaxy Way");
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.StandardizeAndCreateAsync(new StandardizeAddressRequest
        {
            AddressLine1 = "42 Galaxy Way", City = "Springfield", StateProvince = "IL",
            PostalCode = "62701", Country = "USA"
        });

        result.Id.Should().Be(other.Id);
        _db.Addresses.Count().Should().Be(1);
    }

    [Fact]
    public async Task StandardizeAndCreateAsync_Fallback_KeepsOnlyTheTypedComponents()
    {
        // The provider could not standardize, so the row holds the client's own text and
        // nothing that claims a provider vouched for it.
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.StandardizeAndCreateAsync(new StandardizeAddressRequest
        {
            AddressLine1 = "7 Typed Rd", AddressLine2 = "Apt 2", City = "Springfield", StateProvince = "IL",
            PostalCode = "62701", Country = "USA"
        });

        var row = _db.Addresses.Single(a => a.Id == result.Id);
        row.ProviderSource.Should().BeNull();
        row.FormattedAddress.Should().BeNull();
        result.SuggestedLine2.Should().Be("Apt 2");
    }

    [Fact]
    public async Task StandardizeAndCreateAsync_UsesProviderOutput()
    {
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExternalStandardizedAddress
            {
                Line1 = "1 INFINITE LOOP",
                City = "CUPERTINO",
                State = "CA",
                PostalCode = "95014",
                Country = "USA",
                CountryCode = "US"
            });

        var result = await _service.StandardizeAndCreateAsync(new StandardizeAddressRequest
        {
            AddressLine1 = "1 infinite loop",
            City = "cupertino",
            StateProvince = "ca",
            PostalCode = "95014",
            Country = "US"
        });

        result.AddressLine1.Should().Be("1 INFINITE LOOP");
        result.City.Should().Be("CUPERTINO");
        result.PostalCode.Should().Be("95014");
        _db.Addresses.Should().ContainSingle(a => a.Id == result.Id);
    }

    [Fact]
    public async Task StandardizeAndCreateAsync_FallsBack_WhenProviderReturnsNull()
    {
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.StandardizeAndCreateAsync(new StandardizeAddressRequest
        {
            AddressLine1 = "999 Nowhere Rd",
            City = "Ghost Town",
            StateProvince = "NV",
            PostalCode = "00000",
            Country = "USA"
        });

        result.AddressLine1.Should().Be("999 Nowhere Rd");
        result.DisplayAddress.Should().Contain("999 Nowhere Rd");
    }

    [Fact]
    public async Task StandardizeAndCreateAsync_DedupesAgainstExistingByHash()
    {
        var existing = SeedLocalAddress("42 Galaxy Way", city: "Portland", state: "OR", postal: "97201");
        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var result = await _service.StandardizeAndCreateAsync(new StandardizeAddressRequest
        {
            AddressLine1 = "42 Galaxy Way",
            City = "Portland",
            StateProvince = "OR",
            PostalCode = "97201",
            Country = "USA"
        });

        result.Id.Should().Be(existing.Id);
    }

    [Fact]
    public async Task AutocompleteAsync_PassesProviderSecondaryCount_ToDto()
    {
        _provider.Setup(p => p.AutocompleteAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExternalAddressSuggestion>
            {
                new()
                {
                    Line1 = "100 Tower Pl",
                    City = "Atlanta",
                    State = "GA",
                    PostalCode = "30303",
                    Country = "USA",
                    SecondaryCount = 12
                }
            });

        var result = await _service.AutocompleteAsync("tower", 10);

        result.Should().HaveCount(1);
        result[0].SecondaryCount.Should().Be(12);
    }

    [Fact]
    public async Task ExpandSuggestionSecondariesAsync_ReturnsNull_WhenParentNotInCache()
    {
        var result = await _service.ExpandSuggestionSecondariesAsync(Guid.NewGuid());
        result.Should().BeNull();
    }

    [Fact]
    public async Task ExpandSuggestionSecondariesAsync_CachesChildren_AsResolvableSuggestions()
    {
        var parent = new ExternalAddressSuggestion
        {
            Line1 = "200 Apt Bldg",
            City = "Austin",
            State = "TX",
            PostalCode = "78701",
            Country = "USA",
            SecondaryCount = 3
        };
        var parentId = _cache.Store(parent);

        _provider.Setup(p => p.ExpandSecondariesAsync(It.IsAny<ExternalAddressSuggestion>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExternalAddressSuggestion>
            {
                new() { Line1 = "200 Apt Bldg", Line2 = "APT 1", City = "Austin", State = "TX", PostalCode = "78701", Country = "USA" },
                new() { Line1 = "200 Apt Bldg", Line2 = "APT 2", City = "Austin", State = "TX", PostalCode = "78701", Country = "USA" }
            });

        var result = await _service.ExpandSuggestionSecondariesAsync(parentId);

        result.Should().NotBeNull();
        result!.Should().HaveCount(2);
        result.All(c => c.SuggestionId != Guid.Empty).Should().BeTrue();
        result.All(c => c.SecondaryCount == 0).Should().BeTrue();
        result.Select(c => c.AddressLine2).Should().BeEquivalentTo(new[] { "APT 1", "APT 2" });

        // Each child must be resolvable independently — the cache should
        // hold them under their fresh GUIDs.
        foreach (var child in result)
        {
            _cache.TryGet(child.SuggestionId).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task ResolveTwoSecondaries_ForSameBuilding_ReusesSameAddressId()
    {
        // The whole point of the building-as-row contract: two contacts
        // living in different units of the same building should still share
        // a single Address row. That depends on Line 2 being excluded from
        // the dedupe hash and never written to the row.
        var parent = new ExternalAddressSuggestion
        {
            Line1 = "300 Shared Bldg",
            City = "Denver",
            State = "CO",
            PostalCode = "80202",
            Country = "USA",
            SecondaryCount = 2
        };
        var parentId = _cache.Store(parent);

        _provider.Setup(p => p.ExpandSecondariesAsync(It.IsAny<ExternalAddressSuggestion>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ExternalAddressSuggestion>
            {
                new() { Line1 = "300 Shared Bldg", Line2 = "APT 3", City = "Denver", State = "CO", PostalCode = "80202", Country = "USA" },
                new() { Line1 = "300 Shared Bldg", Line2 = "APT 7", City = "Denver", State = "CO", PostalCode = "80202", Country = "USA" }
            });

        _provider.Setup(p => p.StandardizeAsync(It.IsAny<ExternalStandardizeInput>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ExternalStandardizedAddress?)null);

        var children = await _service.ExpandSuggestionSecondariesAsync(parentId);
        children.Should().NotBeNull().And.HaveCount(2);

        var first = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest { SuggestionId = children![0].SuggestionId });
        var second = await _service.ResolveSuggestionAsync(new ResolveAddressSuggestionRequest { SuggestionId = children[1].SuggestionId });

        first.Should().NotBeNull();
        second.Should().NotBeNull();
        first!.Id.Should().Be(second!.Id);
        first.SuggestedLine2.Should().Be("APT 3");
        second.SuggestedLine2.Should().Be("APT 7");
        _db.Addresses.Count().Should().Be(1);
    }
}

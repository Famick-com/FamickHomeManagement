using System.Net;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.Platform;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.Plugins.OpenFoodFacts;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Plugins;

/// <summary>
/// Open Food Facts asks for "AppName/Version (contact email)" on every request: the configured
/// contact, or on a self-hosted server its administrator.
/// </summary>
public class OpenFoodFactsUserAgentTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    private readonly List<string> _userAgents = [];
    private readonly HomeManagementDbContext _db = new(
        new DbContextOptionsBuilder<HomeManagementDbContext>()
            .UseInMemoryDatabase($"off-user-agent-{Guid.NewGuid()}")
            .Options);

    [Fact]
    public async Task The_configured_contact_is_sent()
    {
        var plugin = await Plugin(ServerPlatform.Cloud, """{ "contactEmail": "support@example.com" }""");

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().Be("FamickHomeManagement/1.0 (support@example.com)");
    }

    [Fact]
    public async Task A_self_hosted_server_sends_its_first_administrators_email()
    {
        Seed("viewer@example.com", Role.Viewer, createdDaysAgo: 30);
        Seed("gone@example.com", Role.Admin, createdDaysAgo: 20, active: false);
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        Seed("later@example.com", Role.Admin, createdDaysAgo: 1);
        var plugin = await Plugin(ServerPlatform.SelfHosted);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().Be("FamickHomeManagement/1.0 (owner@example.com)");
    }

    [Fact]
    public async Task A_home_assistant_add_on_sends_its_administrators_email()
    {
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        var plugin = await Plugin(ServerPlatform.HomeAssistant);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().Contain("(owner@example.com)");
    }

    [Fact]
    public async Task An_administrator_leaving_is_not_named()
    {
        Seed("leaving@example.com", Role.Admin, createdDaysAgo: 20, deletionRequested: true);
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        var plugin = await Plugin(ServerPlatform.SelfHosted);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().Contain("(owner@example.com)");
    }

    [Fact]
    public async Task A_failed_administrator_read_still_searches()
    {
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        _db.Dispose();
        var plugin = await Plugin(ServerPlatform.SelfHosted);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().EndWith("(https://github.com/Famick-com)");
    }

    [Fact]
    public async Task A_contact_that_is_not_text_is_ignored()
    {
        var plugin = await Plugin(ServerPlatform.Cloud, """{ "contactEmail": 42 }""");

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().EndWith("(https://github.com/Famick-com)");
    }

    [Theory]
    [InlineData("""{ "contactEmail": "not an email" }""")]
    [InlineData("""{ "contactEmail": 42 }""")]
    [InlineData("""{ "contactEmail": "" }""")]
    public async Task A_contact_set_but_unusable_never_falls_back_to_the_administrator(string config)
    {
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        var plugin = await Plugin(ServerPlatform.SelfHosted, config);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().EndWith("(https://github.com/Famick-com)");
    }

    [Fact]
    public async Task Reloading_without_settings_drops_the_configured_contact()
    {
        var plugin = await Plugin(ServerPlatform.Cloud, """{ "contactEmail": "support@example.com" }""");
        await plugin.InitAsync(null);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().EndWith("(https://github.com/Famick-com)");
    }

    [Fact]
    public async Task A_configured_contact_wins_over_the_administrator()
    {
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        var plugin = await Plugin(ServerPlatform.SelfHosted, """{ "contactEmail": "kitchen@example.com" }""");

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().Contain("(kitchen@example.com)");
    }

    [Fact]
    public async Task The_cloud_never_sends_a_households_administrator()
    {
        Seed("owner@example.com", Role.Admin, createdDaysAgo: 10);
        var plugin = await Plugin(ServerPlatform.Cloud);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().Be("FamickHomeManagement/1.0 (https://github.com/Famick-com)");
    }

    [Fact]
    public async Task A_server_with_no_administrator_yet_sends_the_project_address()
    {
        var plugin = await Plugin(ServerPlatform.SelfHosted);

        await plugin.LookupAsync("cheerios");

        _userAgents.Should().ContainSingle().Which.Should().EndWith("(https://github.com/Famick-com)");
    }

    [Theory]
    [InlineData("support@example.com", "support@example.com")]
    [InlineData("  support@example.com ", "support@example.com")]
    [InlineData("support@example.com) evil (", null)]
    [InlineData("a(b@example.com", null)]
    [InlineData("support@example.com\r\nX-Injected: 1", null)]
    [InlineData("Support <support@example.com>", null)]
    [InlineData("not an email", null)]
    [InlineData("a\\b@example.com", null)]
    [InlineData("\"a\"@example.com", "\"a\"@example.com")]
    [InlineData("a\u007f@example.com", null)]
    [InlineData("josé@example.com", null)]
    [InlineData("", null)]
    public void Only_a_plain_email_is_used(string email, string? used)
    {
        var usable = OpenFoodFactsPlugin.UsableEmail(email);

        usable.Should().Be(used);
        if (usable != null)
        {
            new HttpRequestMessage().Headers.UserAgent.TryParseAdd($"FamickHomeManagement/1.0 ({usable})")
                .Should().BeTrue("an accepted address is valid in the header");
        }
    }

    private void Seed(string email, Role role, int createdDaysAgo, bool active = true, bool deletionRequested = false)
    {
        var created = DateTime.UtcNow.AddDays(-createdDaysAgo);
        var user = new User
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            Email = email,
            Username = email,
            FirstName = email.Split('@')[0],
            LastName = "Seed",
            PasswordHash = "x",
            IsActive = active,
            DeletionRequestedAt = deletionRequested ? DateTime.UtcNow : null,
            CreatedAt = created,
            UpdatedAt = created,
        };
        _db.Users.Add(user);
        _db.UserRoles.Add(new UserRole
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            UserId = user.Id,
            Role = role,
            CreatedAt = created,
            UpdatedAt = created,
        });
        _db.SaveChanges();
    }

    private async Task<OpenFoodFactsPlugin> Plugin(ServerPlatform platform, string? config = null)
    {
        var handler = new StubHandler(request =>
        {
            _userAgents.Add(request.Headers.UserAgent.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{ "count": 0, "hits": [] }""", Encoding.UTF8, "application/json"),
            };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));
        var services = new ServiceCollection().AddSingleton(_db).BuildServiceProvider();

        var plugin = new OpenFoodFactsPlugin(
            factory.Object,
            services.GetRequiredService<IServiceScopeFactory>(),
            new PlatformInfo(platform),
            NullLogger<OpenFoodFactsPlugin>.Instance);
        await plugin.InitAsync(config is null ? null : JsonDocument.Parse(config).RootElement);
        return plugin;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}

/// <summary>Brands as Open Food Facts tags them, made readable for a product.</summary>
public class OpenFoodFactsBrandsTests
{
    [Theory]
    [InlineData("general-mills", "General Mills")]
    [InlineData("kellogg-s", "Kellogg's")]
    [InlineData("cheerios", "Cheerios")]
    [InlineData("General Mills", "General Mills")]
    [InlineData("McCormick", "McCormick")]
    [InlineData("cheerios, general-mills", "Cheerios, General Mills")]
    [InlineData("General Mills, general-mills", "General Mills")]
    [InlineData("pepperidge farm", "Pepperidge Farm")]
    [InlineData("365-everyday-value", "365 Everyday Value")]
    [InlineData("ben-s-original", "Ben's Original")]
    [InlineData("häagen-dazs", "Häagen Dazs")]
    [InlineData("a--b", "A B")]
    [InlineData(" , ", null)]
    [InlineData(null, null)]
    public void Tags_become_names(string? brands, string? readable) =>
        OpenFoodFactsBrands.Readable(brands).Should().Be(readable);
}

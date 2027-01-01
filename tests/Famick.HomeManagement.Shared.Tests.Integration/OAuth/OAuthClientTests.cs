using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Web.Shared.OAuth;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenIddict.Abstractions;
using Xunit;

namespace Famick.HomeManagement.Shared.Tests.Integration.OAuth;

/// <summary>How a client becomes known: by the document its id points at, or by configuration.</summary>
public partial class OAuthServerTests
{
    private readonly string _caller = new IPAddress(Guid.NewGuid().ToByteArray()).ToString();
    private readonly string _documentId = $"https://client-{Guid.NewGuid():N}.example/oauth/client.json";

    [Fact]
    public async Task A_client_known_by_its_document_connects_and_renews()
    {
        Publish(_documentId, Document());
        var member = await SeedMemberAsync();

        var asked = await GetAsync(Authorize(("client_id", _documentId)));
        var pending = await ConsentAsync(c => c.GetPendingAsync(Query(asked.Headers.Location!)["request"]));
        pending!.ClientName.Should().Be("Document assistant");
        pending.ReadOnlyByDefault.Should().BeFalse();

        var tokens = await ExchangeAsync(
            await CodeAsync(member, changes: ("client_id", _documentId)), ("client_id", _documentId));
        tokens.Status.Should().Be(HttpStatusCode.OK);
        (await PostAsync("/oauth/token", ("grant_type", "refresh_token"), ("client_id", _documentId),
            ("refresh_token", tokens["refresh_token"]))).Status.Should().Be(HttpStatusCode.OK);
        fixture.Sites.Fetches(_documentId).Should().Be(1, "both hosts use the saved copy");
    }

    [Theory]
    [InlineData("http://localhost:3118/callback", "http://localhost:3118/callback")]
    [InlineData("http://localhost:3118/callback", "http://localhost:51234/callback")]
    [InlineData("http://localhost/callback", "http://localhost:51234/callback")]
    [InlineData("http://127.0.0.1/callback", "http://127.0.0.1:51234/callback")]
    [InlineData("http://[::1]/callback", "http://[::1]:51234/callback")]
    public async Task An_app_on_the_members_computer_is_answered_on_any_port(string listed, string asked)
    {
        Publish(_documentId, Document(redirectUris: [listed]));

        (await GetAsync(Authorize(("client_id", _documentId), ("redirect_uri", asked))))
            .StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Theory]
    [InlineData("https://assistant.example/other")]
    [InlineData("https://assistant.example/callback/")]
    [InlineData("https://assistant.example:8443/callback")]
    [InlineData("https://assistant.example/callback?next=1")]
    [InlineData("http://assistant.example/callback")]
    [InlineData("http://localhost:51234/other")]
    [InlineData("http://127.0.0.1:51234/callback")]
    [InlineData("assistant://callback")]
    [InlineData("http://localhost:51234/callback\n")]
    [InlineData("http:\\\\localhost:51234/callback")]
    [InlineData("http://loopback:51234/callback")]
    public async Task Only_the_return_addresses_the_document_lists_are_used(string asked)
    {
        Publish(_documentId, Document(redirectUris:
            [Callback, "http://localhost/callback", "http://assistant.example/callback", "assistant://callback"]));

        await ShouldRefuseAsync(_documentId, ("redirect_uri", asked));
        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Theory]
    [InlineData("""{"client_id":"https://someone-else.example/client.json","redirect_uris":["https://assistant.example/callback"]}""")]
    [InlineData("""{"redirect_uris":["https://assistant.example/callback"]}""")]
    [InlineData("""{"client_id":"$ID"}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":[]}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["http://assistant.example/callback",7,null]}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"client_secret":"x"}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"token_endpoint_auth_method":"private_key_jwt"}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"token_endpoint_auth_method":"private_key_jwt","token_endpoint_auth_methods_supported":["private_key_jwt",7,null]}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"token_endpoint_auth_method":"private_key_jwt","token_endpoint_auth_methods_supported":"none"}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"token_endpoint_auth_methods_supported":["private_key_jwt"]}""")]
    [InlineData("""{"client_id":"\ud800","redirect_uris":["https://assistant.example/callback"]}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["\ud800"]}""")]
    [InlineData("""["$ID"]""")]
    [InlineData("not json")]
    [InlineData("")]
    public async Task A_document_that_does_not_hold_up_is_refused(string document)
    {
        Publish(_documentId, document.Replace("$ID", _documentId));

        await ShouldRefuseAsync(_documentId);
        (await KnownAsync(_documentId)).Should().BeNull();
    }

    [Theory]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"]}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"token_endpoint_auth_methods_supported":"private_key_jwt"}""")]
    [InlineData("""{"client_id":"$ID","redirect_uris":["https://assistant.example/callback"],"token_endpoint_auth_method":"none","token_endpoint_auth_methods_supported":["private_key_jwt"]}""")]
    public async Task A_document_that_leaves_room_for_PKCE_alone_is_accepted(string document)
    {
        Publish(_documentId, document.Replace("$ID", _documentId));

        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    /// <summary>The way ChatGPT's document is written.</summary>
    [Fact]
    public async Task A_client_that_prefers_signed_assertions_connects_without_one()
    {
        Publish(_documentId, JsonSerializer.Serialize(new
        {
            client_id = _documentId,
            client_name = "Document assistant",
            redirect_uris = new[] { Callback },
            token_endpoint_auth_method = "private_key_jwt",
            token_endpoint_auth_methods_supported = new[] { "none", "private_key_jwt" },
            token_endpoint_auth_signing_alg = "RS256",
            jwks_uri = "https://assistant.example/jwks.json",
            grant_types = new[] { "authorization_code", "refresh_token", "urn:ietf:params:oauth:grant-type:jwt-bearer" }
        }));
        var code = await CodeAsync(await SeedMemberAsync(), changes: ("client_id", _documentId));

        // An assertion nobody checks must not pass for proof
        (await ExchangeAsync(code, ("client_id", _documentId),
            ("client_assertion_type", "urn:ietf:params:oauth:client-assertion-type:jwt-bearer"),
            ("client_assertion", "e30.e30.c2ln"))).Status.Should().Be(HttpStatusCode.Unauthorized);

        var tokens = await ExchangeAsync(code, ("client_id", _documentId));
        tokens.Status.Should().Be(HttpStatusCode.OK);
        (await PostAsync("/oauth/token", ("grant_type", "refresh_token"), ("client_id", _documentId),
            ("refresh_token", tokens["refresh_token"]))).Status.Should().Be(HttpStatusCode.OK);
        (await KnownAsync(_documentId))!.ClientType.Should().Be(OpenIddictConstants.ClientTypes.Public);
    }

    [Fact]
    public async Task A_name_is_kept_short_and_storable()
    {
        Publish(_documentId, Document(name: "\0" + new string('x', 5000)));

        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        (await KnownAsync(_documentId))!.DisplayName.Should().Be(new string('x', 200));

        var other = $"https://other-{Guid.NewGuid():N}.example/client.json";
        Publish(other, Document(other, name: new string('x', 199) + "😀"));
        (await GetAsync(Authorize(("client_id", other)))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await KnownAsync(other))!.DisplayName.Should().Be(new string('x', 199));
    }

    [Fact]
    public async Task An_unusable_return_address_does_not_spoil_the_rest()
    {
        Publish(_documentId, Document(redirectUris:
            ["https://assistant.example/cb?iss=x", "https://assistant.example/" + new string('x', 1000), Callback]));

        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode.Should().Be(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task A_document_that_sends_us_elsewhere_is_not_followed()
    {
        var elsewhere = $"https://elsewhere-{Guid.NewGuid():N}.example/client.json";
        Publish(elsewhere, Document());
        fixture.Sites.Answer(_documentId, () => new HttpResponseMessage(HttpStatusCode.Found)
        {
            Headers = { Location = new Uri(elsewhere) }
        });

        await ShouldRefuseAsync(_documentId);

        fixture.Sites.Fetches(elsewhere).Should().Be(0);
    }

    [Fact]
    public async Task A_large_or_broken_document_is_refused()
    {
        Publish(_documentId, Document(name: new string('x', 30_000)));
        await ShouldRefuseAsync(_documentId);

        foreach (var problem in new Exception[] { new IOException(), new InvalidDataException(), new InvalidOperationException() })
        {
            fixture.Sites.Answer(_documentId, () => new HttpResponseMessage { Content = new StreamContent(new BrokenStream(problem)) });
            await ShouldRefuseAsync(_documentId);
        }
    }

    [Theory]
    [InlineData("https://client.example")]
    [InlineData("https://client.example/")]
    [InlineData("https://user@client.example/client.json")]
    [InlineData("https://client.example/client.json#part")]
    [InlineData("https://client.example/a/../client.json")]
    [InlineData("https://CLIENT.example/client.json")]
    [InlineData("https://client.example:443/client.json")]
    [InlineData("https://client.example:8443/client.json")]
    [InlineData("http://client.example/client.json")]
    [InlineData("https://")]
    [InlineData("https://\u200d.example/client.json")]
    [InlineData("https://client.example/client.json\0")]
    public async Task An_id_that_is_not_a_plain_document_address_is_never_fetched(string clientId)
    {
        await ShouldRefuseAsync(clientId);

        fixture.Sites.Fetches(clientId).Should().Be(0);
    }

    /// <summary>With the parts a host really gets, which on a self-hosted server sits on a home network.</summary>
    [Theory]
    [InlineData("https://127.0.0.1/client.json")]
    [InlineData("https://localhost/client.json")]
    [InlineData("https://10.0.0.5/client.json")]
    [InlineData("https://192.168.1.1/client.json")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/client.json")]
    [InlineData("https://[fd00::1]/client.json")]
    public async Task An_internal_address_is_never_connected_to(string address)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureManagement:mcp_server_enabled"] = "true",
            ["BaseUrl"] = BaseUrl,
            ["OutboundFetch:AllowPrivateNetworks"] = "true"
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddOAuthServer(configuration, NullLogger.Instance);
        await using var provider = services.BuildServiceProvider();
        var fetcher = provider.GetRequiredKeyedService<IOutboundHttpFetcher>("famick-oauth-client-metadata");

        var fetch = () => fetcher.GetAsync(new Uri(address), 1000);

        (await fetch.Should().ThrowAsync<OutboundFetchException>())
            .Which.Failure.Should().Be(OutboundFetchFailure.AddressNotAllowed);
    }

    [Fact]
    public async Task A_document_is_read_again_after_a_day()
    {
        Publish(_documentId, Document());
        await GetAsync(Authorize(("client_id", _documentId)));
        Publish(_documentId, Document(name: "Renamed", redirectUris: ["https://assistant.example/moved"]));

        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        await AgeAsync(_documentId, TimeSpan.FromHours(25));
        await ShouldRefuseAsync(_documentId);
        (await GetAsync(Authorize(("client_id", _documentId), ("redirect_uri", "https://assistant.example/moved"))))
            .StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await KnownAsync(_documentId))!.DisplayName.Should().Be("Renamed");
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, 6, true)]
    [InlineData(HttpStatusCode.TooManyRequests, 6, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 8, false)]
    [InlineData(HttpStatusCode.NotFound, 2, false)]
    public async Task The_last_copy_serves_a_week_while_the_site_is_down(HttpStatusCode status, int days, bool serves)
    {
        Publish(_documentId, Document());
        await GetAsync(Authorize(("client_id", _documentId)));
        await AgeAsync(_documentId, TimeSpan.FromDays(days));
        fixture.Sites.Answer(_documentId, () => new HttpResponseMessage(status));

        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode
            .Should().Be(serves ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Requests_at_the_same_moment_save_one_client()
    {
        Publish(_documentId, Document());

        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => GetAsync(Authorize(("client_id", _documentId)))));

        answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Redirect);
        await AgeAsync(_documentId, TimeSpan.FromDays(2));
        answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => GetAsync(Authorize(("client_id", _documentId)))));
        answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Redirect);
        (await KnownAsync(_documentId)).Should().NotBeNull();
    }

    [Fact]
    public async Task One_caller_can_only_have_so_many_documents_fetched()
    {
        Publish(_documentId, Document());
        await GetAsync(Authorize(("client_id", _documentId)));
        await AgeAsync(_documentId, TimeSpan.FromDays(30));
        var ids = Enumerable.Range(0, 30).Select(n => $"https://many-{n}-{Guid.NewGuid():N}.example/client.json").ToList();
        foreach (var id in ids)
        {
            await ShouldRefuseAsync(id);
        }

        ids.Sum(fixture.Sites.Fetches).Should().BeInRange(19, 20, "each of the two hosts allows ten a minute");
        (await GetAsync(Authorize())).StatusCode.Should().Be(HttpStatusCode.Redirect, "a known client is not held up");
        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode
            .Should().Be(HttpStatusCode.Redirect, "nor is one whose copy is too old");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK)]
    public async Task A_refused_client_stays_refused_until_its_document_is_back(HttpStatusCode status)
    {
        Publish(_documentId, Document());
        await GetAsync(Authorize(("client_id", _documentId)));
        await AgeAsync(_documentId, TimeSpan.FromDays(2));
        fixture.Sites.Answer(_documentId, () => new HttpResponseMessage(status));
        await ShouldRefuseAsync(_documentId);

        fixture.Sites.Answer(_documentId, () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await ShouldRefuseAsync(_documentId);

        Publish(_documentId, Document());
        (await GetAsync(Authorize(("client_id", _documentId)))).StatusCode.Should().Be(HttpStatusCode.Redirect);

        await AgeAsync(_documentId, TimeSpan.FromDays(2));
        fixture.Sites.Answer(_documentId, () => new HttpResponseMessage(status));
        for (var request = 0; request < 30; request++)
        {
            await ShouldRefuseAsync(_documentId);
        }
        fixture.Sites.Fetches(_documentId).Should().BeLessThan(30, "the caller's limit was used up on the way");
    }

    [Fact]
    public async Task Cleanup_drops_documents_nobody_is_connected_through()
    {
        var used = $"https://used-{Guid.NewGuid():N}.example/client.json";
        Publish(_documentId, Document());
        Publish(used, Document(used));
        await GetAsync(Authorize(("client_id", _documentId)));
        await CodeAsync(await SeedMemberAsync(), changes: ("client_id", used));
        await using var db = fixture.CreateDbContext();

        await OAuthConnections.RemoveExpiredAsync(db, DateTime.UtcNow, default);
        (await KnownAsync(_documentId)).Should().NotBeNull("a day has not passed");

        await db.OAuthSignInRequests.Where(r => r.ClientId == _documentId).ExecuteDeleteAsync();
        await AgeAsync(_documentId, TimeSpan.FromDays(3));
        await AgeAsync(used, TimeSpan.FromDays(3));
        await OAuthConnections.RemoveExpiredAsync(db, DateTime.UtcNow, default);

        (await KnownAsync(_documentId)).Should().BeNull();
        (await KnownAsync(used)).Should().NotBeNull();
        (await KnownAsync(_clientId)).Should().NotBeNull("the host set that one up");
    }

    [Fact]
    public async Task A_client_nobody_connected_through_makes_room_for_the_next()
    {
        var next = $"https://next-{Guid.NewGuid():N}.example/client.json";
        Publish(_documentId, Document());
        Publish(next, Document(next));
        await GetAsync(Authorize(("client_id", _documentId)));
        await AgeAsync(_documentId, TimeSpan.FromHours(2));
        await using (var db = fixture.CreateDbContext())
        {
            await db.OAuthSignInRequests.Where(r => r.ClientId == _documentId).ExecuteDeleteAsync();
        }

        await GetAsync(Authorize(("client_id", next)));

        (await KnownAsync(_documentId)).Should().BeNull();
        (await KnownAsync(_clientId)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_configured_client_connects_with_its_secret_until_it_is_disabled()
    {
        var id = $"configured-{Guid.NewGuid():N}";
        await ConfigureAsync(id, ("ClientSecret", "first"), ("DisplayName", "Speaker"), ("ReadOnlyByDefault", "true"));
        var member = await SeedMemberAsync();
        var known = await KnownAsync(id);
        known!.DisplayName.Should().Be("Speaker");
        known.ClientSecret.Should().NotContain("first", "only a hash is kept");
        var asked = Query((await GetAsync(Authorize(("client_id", id)))).Headers.Location!)["request"];
        (await ConsentAsync(c => c.GetPendingAsync(asked)))!.ReadOnlyByDefault.Should().BeTrue();

        var code = await CodeAsync(member, changes: ("client_id", id));
        (await ExchangeAsync(code, ("client_id", id))).Status.Should().NotBe(HttpStatusCode.OK);
        (await ExchangeAsync(code, ("client_id", id), ("client_secret", "first"))).Status.Should().Be(HttpStatusCode.OK);

        await ConfigureAsync(id, ("ClientSecret", "second"), ("DisplayName", "Speaker 2"));
        (await KnownAsync(id))!.DisplayName.Should().Be("Speaker 2");
        code = await CodeAsync(member, changes: ("client_id", id));
        (await ExchangeAsync(code, ("client_id", id), ("client_secret", "first"))).Status.Should().NotBe(HttpStatusCode.OK);
        var tokens = await ExchangeAsync(code, ("client_id", id), ("client_secret", "second"));
        tokens.Status.Should().Be(HttpStatusCode.OK);
        Task<Answer> Renew() => PostAsync("/oauth/token", ("grant_type", "refresh_token"), ("client_id", id),
            ("client_secret", "second"), ("refresh_token", tokens["refresh_token"]));

        await ConfigureAsync(id, ("Disabled", "true"));
        await ShouldRefuseAsync(id);
        (await Renew()).Status.Should().NotBe(HttpStatusCode.OK);

        await ConfigureAsync(id, ("ClientSecret", "second"));
        (await Renew()).Status.Should().Be(HttpStatusCode.OK, "its connections were kept");
    }

    [Theory]
    [InlineData("ClientSecret", "")]
    [InlineData("ReadOnlyByDefault", "yes")]
    [InlineData("RedirectUris:0", "not an address")]
    [InlineData("RedirectUris:0", "http://localhost:80/callback")]
    [InlineData("Dissabled", "true")]
    [InlineData("Public", "true")]
    public async Task A_mistake_in_a_configured_client_leaves_it_as_it_was(string setting, string value)
    {
        var id = $"configured-{Guid.NewGuid():N}";
        await ConfigureAsync(id, ("ClientSecret", "first"));
        var before = await KnownAsync(id);

        await ConfigureAsync(id, ("ClientSecret", "second"), ("DisplayName", "Changed"), (setting, value));

        (await KnownAsync(id)).Should().BeEquivalentTo(before);
    }

    [Fact]
    public async Task A_client_configured_without_a_secret_says_so()
    {
        var id = $"configured-{Guid.NewGuid():N}";
        await ConfigureAsync(id, ("Public", "true"));

        var code = await CodeAsync(await SeedMemberAsync(), changes: ("client_id", id));

        (await ExchangeAsync(code, ("client_id", id))).Status.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("http://localhost:3118/callback", "http://localhost:3118/callback", true)]
    [InlineData("http://localhost:3118/callback", "http://localhost:51234/callback", false)]
    [InlineData("http://localhost:3118/callback", "http://localhost/callback", false)]
    [InlineData("http://localhost/callback", "http://localhost:51234/callback", true)]
    public async Task A_configured_port_is_the_only_one(string listed, string asked, bool allowed)
    {
        var id = $"configured-{Guid.NewGuid():N}";
        await ConfigureAsync(id, ("Public", "true"), ("RedirectUris:0", listed));

        (await GetAsync(Authorize(("client_id", id), ("redirect_uri", asked)))).StatusCode
            .Should().Be(allowed ? HttpStatusCode.Redirect : HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task The_configuration_goes_before_a_document()
    {
        Publish(_documentId, Document());
        await GetAsync(Authorize(("client_id", _documentId)));
        await ConfigureAsync(_documentId, ("ClientSecret", "s"), ("DisplayName", "Configured"));
        var bare = $"https://bare-{Guid.NewGuid():N}.example";
        await ConfigureAsync(bare, ("Public", "true"));

        foreach (var id in new[] { _documentId, bare })
        {
            (await GetAsync(Authorize(("client_id", id)))).StatusCode.Should().Be(HttpStatusCode.Redirect);
        }

        (await KnownAsync(_documentId))!.DisplayName.Should().Be("Configured");
        fixture.Sites.Fetches(_documentId).Should().Be(1, "only before it was configured");
        await ConfigureAsync(_documentId, ("Disabled", "true"));
        await ShouldRefuseAsync(_documentId);
    }

    [Fact]
    public async Task Hosts_starting_together_agree_on_a_new_client()
    {
        var id = $"configured-{Guid.NewGuid():N}";

        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ConfigureAsync(id, ("ClientSecret", "s"))));

        (await KnownAsync(id)).Should().NotBeNull();
    }

    /// <summary>Starts a host with this client in its configuration, and stops it again.</summary>
    private async Task ConfigureAsync(string clientId, params (string Name, string Value)[] settings)
    {
        const string section = "OAuthServer:Clients:0:";
        var configuration = new Dictionary<string, string?>
        {
            [section + "ClientId"] = clientId,
            [section + "RedirectUris:0"] = Callback
        };
        foreach (var (name, value) in settings)
        {
            configuration[section + name] = value;
        }
        await (await fixture.StartWithAsync(configuration)).DisposeAsync();
    }

    private void Publish(string address, string document) => fixture.Sites.Answer(address, () => new HttpResponseMessage
    {
        Content = new StringContent(document, Encoding.UTF8, "application/json")
    });

    private string Document(string? clientId = null, string name = "Document assistant", string[]? redirectUris = null) =>
        JsonSerializer.Serialize(new
        {
            client_id = clientId ?? _documentId,
            client_name = name,
            redirect_uris = redirectUris ?? [Callback],
            token_endpoint_auth_method = "none",
            grant_types = new[] { "authorization_code", "refresh_token" }
        });

    private async Task ShouldRefuseAsync(string clientId, params (string, string?)[] changes)
    {
        var response = await GetAsync(Authorize([("client_id", clientId), .. changes]));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
    }

    private async Task<OAuthClient?> KnownAsync(string clientId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.Set<OAuthClient>().SingleOrDefaultAsync(c => c.ClientId == clientId);
    }

    private async Task AgeAsync(string clientId, TimeSpan age)
    {
        await using var db = fixture.CreateDbContext();
        var fetched = DateTime.UtcNow - age;
        await db.Set<OAuthClient>().Where(c => c.ClientId == clientId)
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.MetadataFetchedAt, fetched));
    }

    private sealed class BrokenStream(Exception problem) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            throw problem;
    }
}

/// <summary>Stands in for the internet, and counts what is asked of it.</summary>
public sealed class StubSites
{
    private readonly ConcurrentDictionary<string, Func<HttpResponseMessage>> _answers = new();
    private readonly ConcurrentDictionary<string, int> _fetches = new();

    public void Answer(string address, Func<HttpResponseMessage> answer) => _answers[address] = answer;

    public int Fetches(string address) => _fetches.GetValueOrDefault(address);

    public HttpMessageHandler Handler() => new StubHandler(this);

    private sealed class StubHandler(StubSites sites) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.AbsoluteUri;
            sites._fetches.AddOrUpdate(address, 1, (_, count) => count + 1);
            return Task.FromResult(sites._answers.TryGetValue(address, out var answer)
                ? answer()
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}

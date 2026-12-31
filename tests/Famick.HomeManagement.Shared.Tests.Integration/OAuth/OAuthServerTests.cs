using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Entities;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.FeatureFlags;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.Data;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Mcp;
using Famick.HomeManagement.Mcp.Authentication;
using Famick.HomeManagement.TestSupport.Containers;
using Famick.HomeManagement.Web.Shared.Authentication;
using Famick.HomeManagement.Web.Shared.OAuth;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Famick.HomeManagement.Shared.Tests.Integration.OAuth;

/// <summary>
/// The OAuth server over HTTP and against a real database, driven by a client registered for the
/// test. Two copies of the host run side by side, as in the cloud, and take turns answering.
/// </summary>
public partial class OAuthServerTests(OAuthHostsFixture fixture) : IClassFixture<OAuthHostsFixture>, IAsyncLifetime
{
    internal const string BaseUrl = "https://home.example.com";
    private const string Resource = $"{BaseUrl}/mcp";
    private const string Callback = "https://assistant.example/callback";
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";

    private readonly string _clientId = $"client-{Guid.NewGuid():N}";

    public Task InitializeAsync() => RegisterAsync(_clientId);

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task An_approved_client_gets_a_code_and_exchanges_it_for_tokens()
    {
        var (tenantId, userId) = await SeedMemberAsync();

        var asked = await GetAsync(Authorize());
        asked.StatusCode.Should().Be(HttpStatusCode.Redirect);
        asked.Headers.Location!.AbsoluteUri.Should().StartWith($"{BaseUrl}/connect?request=");
        asked.Headers.CacheControl!.NoStore.Should().BeTrue();
        var requestId = Query(asked.Headers.Location)["request"];

        var pending = await ConsentAsync(c => c.GetPendingAsync(requestId));
        pending!.ClientId.Should().Be(_clientId);
        pending.ClientName.Should().Be("Test assistant");
        pending.RedirectUri.Should().Be(Callback);
        pending.WriteRequested.Should().BeTrue();

        var answer = await ConsentAsync(c => c.ApproveAsync(requestId, tenantId, userId, allowWrite: true, sessionId: userId));
        var back = await GetAsync(answer.ContinueUrl!);
        back.StatusCode.Should().Be(HttpStatusCode.Redirect);
        back.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(Callback);
        var returned = Query(back.Headers.Location);
        returned["state"].Should().Be("opaque state&=");
        returned["iss"].Should().Be($"{BaseUrl}/");

        var tokens = await ExchangeAsync(returned["code"]);
        tokens.Status.Should().Be(HttpStatusCode.OK);
        tokens["token_type"].Should().Be("Bearer");
        tokens.Json.GetProperty("expires_in").GetInt32().Should().BeInRange(3590, 3600);
        tokens["scope"].Split(' ').Should().BeEquivalentTo("mcp:read", "mcp:write", "offline_access");

        await using var db = fixture.CreateDbContext();
        var connection = await db.OAuthConnections.SingleAsync(c => c.UserId == userId);
        connection.TenantId.Should().Be(tenantId);
        connection.Status.Should().Be(Statuses.Valid);
        var stored = await db.Set<OAuthToken>().Where(t => t.Authorization!.Id == connection.Id).ToListAsync();
        stored.Should().HaveCount(3);
        stored.Should().NotContain(
            t => t.ReferenceId == tokens["access_token"] || t.ReferenceId == tokens["refresh_token"],
            "only a hash of what the client holds is kept");
        Lifetime(stored, TokenTypeIdentifiers.Private.AuthorizationCode).Should().Be(TimeSpan.FromMinutes(5));
        Lifetime(stored, TokenTypeIdentifiers.AccessToken).Should().Be(TimeSpan.FromHours(1));
        Lifetime(stored, TokenTypeIdentifiers.RefreshToken).Should().Be(TimeSpan.FromDays(90));
    }

    [Fact]
    public async Task A_refresh_replaces_both_tokens()
    {
        var first = await ConnectAsync(await SeedMemberAsync());

        var second = await RefreshAsync(first["refresh_token"]);

        second.Status.Should().Be(HttpStatusCode.OK);
        second["access_token"].Should().NotBe(first["access_token"]);
        second["refresh_token"].Should().NotBe(first["refresh_token"]);
        (await RefreshAsync(second["refresh_token"])).Status.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("code_challenge", null)]
    [InlineData("code_challenge_method", "plain")]
    [InlineData("code_challenge_method", null)]
    [InlineData("response_type", "token")]
    [InlineData("response_mode", "fragment")]
    [InlineData("scope", "openid")]
    [InlineData("scope", "mcp:admin")]
    [InlineData("resource", "https://elsewhere.example/mcp")]
    [InlineData("client_id", "nobody")]
    [InlineData("client_id", "\0")]
    [InlineData("redirect_uri", "https://attacker.example/callback")]
    public async Task A_faulty_request_is_refused_here_without_sending_the_browser_anywhere(string name, string? value)
    {
        var response = await GetAsync(Authorize((name, value)));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.Location.Should().BeNull();
    }

    [Theory]
    [InlineData("wrong-verifier-wrong-verifier-wrong-verifier-wrong")]
    [InlineData(null)]
    public async Task A_code_needs_the_verifier_it_was_asked_for_with(string? verifier)
    {
        var code = await CodeAsync(await SeedMemberAsync());

        var refused = await ExchangeAsync(code, ("code_verifier", verifier));

        refused.Status.Should().Be(HttpStatusCode.BadRequest);
        refused["error"].Should().Be(verifier is null ? "invalid_request" : "invalid_grant");
    }

    [Fact]
    public async Task A_code_is_tied_to_its_client_and_return_address()
    {
        var other = $"client-{Guid.NewGuid():N}";
        await RegisterAsync(other);
        var code = await CodeAsync(await SeedMemberAsync());

        (await ExchangeAsync(code, ("client_id", other)))["error"].Should().Be("invalid_grant");
        (await ExchangeAsync(code, ("redirect_uri", "https://attacker.example/")))["error"].Should().Be("invalid_grant");
        (await ExchangeAsync(code, ("resource", "https://elsewhere.example/mcp")))["error"].Should().Be("invalid_target");
    }

    [Theory]
    [InlineData("/oauth/token")]
    [InlineData("/oauth/revoke")]
    public async Task A_null_character_in_the_client_credentials_is_refused(string endpoint)
    {
        // ASP.NET refuses one in the form itself, but not in the header
        using var client = Client();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("\0:x")));

        var response = await client.PostAsync(endpoint, new FormUrlEncodedContent(
            [KeyValuePair.Create("grant_type", "refresh_token"), KeyValuePair.Create("refresh_token", "x"), KeyValuePair.Create("token", "x")]));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("null character");
    }

    [Fact]
    public async Task Using_a_code_twice_ends_the_connection()
    {
        var member = await SeedMemberAsync();
        var code = await CodeAsync(member);
        var tokens = await ExchangeAsync(code);
        tokens.Status.Should().Be(HttpStatusCode.OK);

        (await ExchangeAsync(code))["error"].Should().Be("invalid_grant");

        (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked);
        (await RefreshAsync(tokens["refresh_token"]))["error"].Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Using_a_replaced_refresh_token_ends_the_connection()
    {
        var member = await SeedMemberAsync();
        var first = await ConnectAsync(member);
        var second = await RefreshAsync(first["refresh_token"]);

        (await RefreshAsync(first["refresh_token"]))["error"].Should().Be("invalid_grant");

        (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked);
        (await RefreshAsync(second["refresh_token"]))["error"].Should().Be("invalid_grant");
    }

    [Fact]
    public async Task A_refresh_token_used_several_times_at_once_works_at_most_once()
    {
        // Several rounds, because which step each request loses the race at varies
        for (var round = 0; round < 10; round++)
        {
            var member = await SeedMemberAsync();
            var tokens = await ConnectAsync(member);

            var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => RefreshAsync(tokens["refresh_token"])));

            results.Count(r => r.Status == HttpStatusCode.OK).Should().BeLessThanOrEqualTo(1);
            // The one that wins can still be cut off, when another is recognised as reuse and ends
            // the connection while the new tokens are being written. OpenIddict answers that with
            // a 500, which leaves the client where a refusal would: connecting again.
            results.Count(r => r.Status == HttpStatusCode.InternalServerError).Should().BeLessThanOrEqualTo(1);

            // Whoever won, the connection is over: one of the others may be the client it was stolen from
            (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked);
            foreach (var won in results.Where(r => r.Status == HttpStatusCode.OK))
            {
                (await RefreshAsync(won["refresh_token"]))["error"].Should().Be("invalid_grant");
            }
        }
    }

    [Fact]
    public async Task An_access_token_does_not_open_the_api()
    {
        var tokens = await ConnectAsync(await SeedMemberAsync());
        using var client = Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens["access_token"]);

        (await client.GetAsync("/api/v1/products")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(Role.Editor, "mcp:read mcp:write", true, true)]
    [InlineData(Role.Editor, "mcp:read mcp:write", false, false)]
    [InlineData(Role.Editor, "mcp:read", true, false)]
    [InlineData(Role.Editor, "mcp:write", true, true)]
    [InlineData(Role.Editor, null, true, true)]
    [InlineData(Role.Viewer, "mcp:read mcp:write", true, false)]
    public async Task Changes_need_the_client_to_ask_the_member_to_allow_and_the_role_to_permit(
        Role role, string? asked, bool allowed, bool write)
    {
        var member = await SeedMemberAsync(role);

        var tokens = await ExchangeAsync(await CodeAsync(member, allowed, ("scope", asked)));

        tokens["scope"].Split(' ').Should().BeEquivalentTo(
            write ? ["mcp:read", "mcp:write", "offline_access"] : new[] { "mcp:read", "offline_access" });
    }

    [Fact]
    public async Task A_refusal_is_told_to_the_client()
    {
        var requestId = Query((await GetAsync(Authorize())).Headers.Location!)["request"];

        var answer = await ConsentAsync(c => c.DenyAsync(requestId));
        var back = await GetAsync(answer.ContinueUrl!);

        back.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(Callback);
        Query(back.Headers.Location)["error"].Should().Be("access_denied");
        Query(back.Headers.Location)["state"].Should().Be("opaque state&=");
        (await ConsentAsync(c => c.GetPendingAsync(requestId))).Should().BeNull();
    }

    [Fact]
    public async Task A_request_is_answered_once()
    {
        var member = await SeedMemberAsync();
        var requestId = Query((await GetAsync(Authorize())).Headers.Location!)["request"];

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            ConsentAsync(c => c.ApproveAsync(requestId, member.TenantId, member.UserId, true, member.UserId))));

        answers.Count(a => a.Result == OAuthAnswerResult.Answered).Should().Be(1);
        answers.Count(a => a.Result == OAuthAnswerResult.NotFound).Should().Be(3);
    }

    [Fact]
    public async Task An_approval_is_good_once_and_only_for_the_request_it_was_given_to()
    {
        var member = await SeedMemberAsync();
        var used = await ApproveAsync(member);
        await GetAsync(used);
        (await GetAsync(used)).Headers.Location!.AbsolutePath.Should().Be("/connect", "it is used up, so ask again");

        var moved = (await ApproveAsync(member)).Replace("code_challenge=", "code_challenge=A");
        (await GetAsync(moved)).Headers.Location!.AbsolutePath.Should().Be("/connect");
        (await GetAsync(Authorize(("approval", "made-up")))).Headers.Location!.AbsolutePath.Should().Be("/connect");
    }

    [Fact]
    public async Task A_client_that_will_not_wait_for_the_member_is_told_so()
    {
        var response = await GetAsync(Authorize(("prompt", "none")));

        Query(response.Headers.Location!)["error"].Should().Be("interaction_required");
    }

    [Fact]
    public async Task A_request_has_to_name_its_return_address()
    {
        var response = await GetAsync(Authorize(("redirect_uri", null)));

        // The client registered a single address, so that is where it is told
        response.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(Callback);
        Query(response.Headers.Location)["error"].Should().Be("invalid_request");
    }

    [Fact]
    public async Task An_oversized_request_is_not_saved()
    {
        var response = await GetAsync(Authorize(("state", new string('s', 6001))));

        response.Headers.Location!.GetLeftPart(UriPartial.Path).Should().Be(Callback);
        Query(response.Headers.Location)["error"].Should().Be("invalid_request");
    }

    [Fact]
    public async Task A_member_whose_session_ended_after_approving_is_not_connected()
    {
        var member = await SeedMemberAsync();
        var approved = await ApproveAsync(member);
        await EndSessionAsync(member.UserId);

        Query((await GetAsync(approved)).Headers.Location!)["error"].Should().Be("access_denied");
        (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked);
    }

    [Fact]
    public async Task An_approval_outlasts_a_refresh_of_its_session_but_not_its_expiry()
    {
        var member = await SeedMemberAsync();
        var refreshed = await ApproveAsync(member);
        var expired = await ApproveAsync(member);
        await EndSessionAsync(member.UserId);
        await using var db = fixture.CreateDbContext();
        var next = Session(member, member.UserId);
        db.RefreshTokens.Add(next);
        await db.SaveChangesAsync();

        Query((await GetAsync(refreshed)).Headers.Location!).Should().ContainKey("code");

        next.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
        await db.SaveChangesAsync();
        Query((await GetAsync(expired)).Headers.Location!)["error"].Should().Be("access_denied");
    }

    [Fact]
    public async Task An_approval_from_a_session_that_ended_does_not_count()
    {
        var member = await SeedMemberAsync();
        var other = await SeedMemberAsync();
        var requestId = Query((await GetAsync(Authorize())).Headers.Location!)["request"];
        await EndSessionAsync(member.UserId);
        Task<OAuthAnswer> Approve(Guid sessionId) =>
            ConsentAsync(c => c.ApproveAsync(requestId, member.TenantId, member.UserId, true, sessionId));

        (await Approve(member.UserId)).Result.Should().Be(OAuthAnswerResult.NotAllowed);
        (await Approve(other.UserId)).Result.Should().Be(OAuthAnswerResult.NotAllowed, "that session is another member's");

        // Still waiting, for the member to sign in again, even within the same second
        var again = Guid.NewGuid();
        await using (var db = fixture.CreateDbContext())
        {
            db.RefreshTokens.Add(Session(member, again));
            await db.SaveChangesAsync();
        }
        Query((await GetAsync((await Approve(again)).ContinueUrl!)).Headers.Location!).Should().ContainKey("code");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_client_can_be_set_to_start_with_read_only(bool readOnlyByDefault)
    {
        var clientId = $"client-{Guid.NewGuid():N}";
        await RegisterAsync(clientId, readOnlyByDefault: readOnlyByDefault);
        var requestId = Query((await GetAsync(Authorize(("client_id", clientId)))).Headers.Location!)["request"];

        (await ConsentAsync(c => c.GetPendingAsync(requestId)))!.ReadOnlyByDefault.Should().Be(readOnlyByDefault);
    }

    [Theory]
    [InlineData(Role.Viewer, false)]
    [InlineData(Role.Editor, true)]
    public async Task The_page_learns_the_household_and_whether_the_member_may_allow_changes(Role role, bool mayWrite)
    {
        var (tenantId, userId) = await SeedMemberAsync(role);

        (await ConsentAsync(c => c.GetMemberAsync(tenantId, userId))).Should().Be(new OAuthMember("Household", mayWrite, true));
        (await ConsentAsync(c => c.GetMemberAsync(Guid.NewGuid(), userId))).Should().BeNull();
    }

    [Theory]
    [InlineData(SubscriptionTier.Organize, OAuthAnswerResult.PlanNotIncluded)]
    [InlineData(SubscriptionTier.Home, OAuthAnswerResult.Answered)]
    public async Task Connecting_needs_a_plan_that_includes_assistants_where_households_have_plans(
        SubscriptionTier tier, OAuthAnswerResult expected)
    {
        var (tenantId, userId) = await SeedMemberAsync();
        var requestId = Query((await GetAsync(Authorize())).Headers.Location!)["request"];
        await using var db = fixture.CreateDbContext();
        await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.SubscriptionTier, tier));
        using var oneTime = new MemoryOneTimeStore();
        var cloud = new OAuthConsentService(
            db, oneTime, new MultiTenancyOptions { IsMultiTenantEnabled = true }, TimeProvider.System);

        (await cloud.ApproveAsync(requestId, tenantId, userId, true, userId)).Result.Should().Be(expected);
        (await cloud.GetPendingAsync(requestId) is null).Should().Be(expected == OAuthAnswerResult.Answered);
    }

    [Theory]
    [InlineData("deactivated")]
    [InlineData("leaving")]
    [InlineData("demoted")]
    [InlineData("household closing")]
    public async Task Tokens_stop_when_the_member_no_longer_has_the_access(string how)
    {
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);
        await using (var db = fixture.CreateDbContext())
        {
            var user = await db.Users.Include(u => u.UserRoles).SingleAsync(u => u.Id == member.UserId);
            var tenant = await db.Tenants.SingleAsync(t => t.Id == member.TenantId);
            switch (how)
            {
                case "deactivated": user.IsActive = false; break;
                case "leaving": user.DeletionRequestedAt = DateTime.UtcNow; break;
                case "demoted": user.UserRoles.Single().Role = Role.Viewer; break;
                case "household closing": tenant.DeletionRequestedAt = DateTime.UtcNow; break;
            }
            await db.SaveChangesAsync();
        }

        (await RefreshAsync(tokens["refresh_token"]))["error"].Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Ending_a_members_sessions_ends_their_connections_and_nobody_elses()
    {
        var member = await SeedMemberAsync();
        var bystander = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);
        var kept = await ConnectAsync(bystander);

        await using (var db = fixture.CreateDbContext())
        {
            await OAuthConnections.SweepAllForUserAsync(db, member.UserId, default);
        }

        (await RefreshAsync(tokens["refresh_token"]))["error"].Should().Be("invalid_grant");
        (await RefreshAsync(kept["refresh_token"])).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_connection_that_ends_meanwhile_does_not_stop_the_rest_from_being_saved()
    {
        var member = await SeedMemberAsync();
        await ConnectAsync(member);
        await using var db = fixture.CreateDbContext();
        var user = await db.Users.SingleAsync(u => u.Id == member.UserId);
        user.PasswordHash = "changed";
        await OAuthConnections.RevokeAllForUserAsync(db, member.UserId, default);

        await using (var client = fixture.CreateDbContext())
        {
            await OAuthConnections.RevokeAsync(
                client, await client.OAuthConnections.Where(c => c.UserId == member.UserId).Select(c => c.Id).SingleAsync(), default);
        }
        await OAuthConnections.SaveAsync(db, default);

        await using var after = fixture.CreateDbContext();
        (await after.Users.SingleAsync(u => u.Id == member.UserId)).PasswordHash.Should().Be("changed");
        (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked);
    }

    [Fact]
    public async Task Revoking_the_refresh_token_disconnects_the_client()
    {
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);

        (await PostAsync("/oauth/revoke", ("token", tokens["refresh_token"]), ("client_id", _clientId)))
            .Status.Should().Be(HttpStatusCode.OK);

        (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked);
    }

    [Fact]
    public async Task Revoking_an_access_token_leaves_the_connection()
    {
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);

        (await PostAsync("/oauth/revoke", ("token", tokens["access_token"]), ("client_id", _clientId)))
            .Status.Should().Be(HttpStatusCode.OK);

        (await StatusAsync(member.UserId)).Should().Be(Statuses.Valid);
        (await RefreshAsync(tokens["refresh_token"])).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_client_with_a_secret_has_to_show_it()
    {
        var clientId = $"client-{Guid.NewGuid():N}";
        await RegisterAsync(clientId, secret: "s3cret");
        var member = await SeedMemberAsync();
        var code = await CodeAsync(member, changes: ("client_id", clientId));

        (await ExchangeAsync(code, ("client_id", clientId))).Status.Should().NotBe(HttpStatusCode.OK);
        (await ExchangeAsync(code, ("client_id", clientId), ("client_secret", "wrong"))).Status.Should().NotBe(HttpStatusCode.OK);
        (await ExchangeAsync(code, ("client_id", clientId), ("client_secret", "s3cret"))).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_client_cannot_use_or_revoke_another_clients_token()
    {
        var other = $"client-{Guid.NewGuid():N}";
        await RegisterAsync(other);
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);

        await PostAsync("/oauth/revoke", ("token", tokens["refresh_token"]), ("client_id", other));
        (await PostAsync("/oauth/token", ("grant_type", "refresh_token"), ("client_id", other),
            ("refresh_token", tokens["refresh_token"])))["error"].Should().Be("invalid_grant");

        (await StatusAsync(member.UserId)).Should().Be(Statuses.Valid);
        (await RefreshAsync(tokens["refresh_token"])).Status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_metadata_describes_the_configured_address_whatever_host_is_asked()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Host = "attacker.example";

        var metadata = JsonDocument.Parse(
            await client.GetStringAsync("/.well-known/oauth-authorization-server")).RootElement;

        metadata.GetProperty("issuer").GetString().Should().Be($"{BaseUrl}/");
        metadata.GetProperty("authorization_endpoint").GetString().Should().Be($"{BaseUrl}/oauth/authorize");
        metadata.GetProperty("token_endpoint").GetString().Should().Be($"{BaseUrl}/oauth/token");
        metadata.GetProperty("revocation_endpoint").GetString().Should().Be($"{BaseUrl}/oauth/revoke");
        metadata.GetProperty("authorization_response_iss_parameter_supported").GetBoolean().Should().BeTrue();
        metadata.GetProperty("client_id_metadata_document_supported").GetBoolean().Should().BeTrue();
        Strings(metadata, "code_challenge_methods_supported").Should().Equal("S256");
        Strings(metadata, "response_types_supported").Should().Equal("code");
        Strings(metadata, "response_modes_supported").Should().Equal("query");
        Strings(metadata, "grant_types_supported").Should().BeEquivalentTo("authorization_code", "refresh_token");
        Strings(metadata, "scopes_supported").Should().BeEquivalentTo("mcp:read", "mcp:write", "offline_access");
        Strings(metadata, "token_endpoint_auth_methods_supported")
            .Should().BeEquivalentTo("none", "client_secret_post", "client_secret_basic");
        metadata.EnumerateObject().Select(p => p.Name).Should().NotContain(
            ["jwks_uri", "id_token_signing_alg_values_supported", "subject_types_supported", "claims_supported"]);
        metadata.GetRawText().Should().NotContain("attacker");
    }

    [Fact]
    public async Task Cleanup_removes_what_has_expired_and_keeps_replaced_refresh_tokens()
    {
        var member = await SeedMemberAsync();
        var first = await ConnectAsync(member);
        await RefreshAsync(first["refresh_token"]);
        var ended = await SeedMemberAsync();
        await ConnectAsync(ended);
        await using var db = fixture.CreateDbContext();
        await OAuthConnections.SweepAllForUserAsync(db, ended.UserId, default);

        await OAuthConnections.RemoveExpiredAsync(db, DateTime.UtcNow, default);
        (await StatusAsync(ended.UserId)).Should().Be(Statuses.Revoked, "a day has not passed");

        await OAuthConnections.RemoveExpiredAsync(db, DateTime.UtcNow.AddDays(2), default);
        (await db.OAuthConnections.AnyAsync(c => c.UserId == ended.UserId)).Should().BeFalse();
        (await db.Set<OAuthToken>().Where(t => t.Authorization!.UserId == member.UserId).Select(t => t.Type).ToListAsync())
            .Should().Equal(TokenTypeIdentifiers.RefreshToken, TokenTypeIdentifiers.RefreshToken);
        (await RefreshAsync(first["refresh_token"]))["error"].Should().Be("invalid_grant");
        (await StatusAsync(member.UserId)).Should().Be(Statuses.Revoked, "the replaced token is still recognised");

        await OAuthConnections.RemoveExpiredAsync(db, DateTime.UtcNow.AddDays(92), default);
        (await db.OAuthConnections.AnyAsync(c => c.UserId == member.UserId)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_a_member_or_a_household_takes_its_connections(bool household)
    {
        var member = await SeedMemberAsync();
        await ConnectAsync(member);
        await using var db = fixture.CreateDbContext();

        await (household
            ? db.Tenants.Where(t => t.Id == member.TenantId).ExecuteDeleteAsync()
            : db.Users.Where(u => u.Id == member.UserId).ExecuteDeleteAsync());

        (await db.OAuthConnections.AnyAsync(c => c.UserId == member.UserId)).Should().BeFalse();
        (await db.Set<OAuthToken>().AnyAsync(t => t.Subject == member.UserId.ToString())).Should().BeFalse();
    }

    private static TimeSpan Lifetime(IEnumerable<OAuthToken> tokens, string type)
    {
        var token = tokens.Single(t => t.Type == type);
        return TimeSpan.FromSeconds(Math.Round((token.ExpirationDate!.Value - token.CreationDate!.Value).TotalSeconds));
    }

    private static IEnumerable<string?> Strings(JsonElement json, string name) =>
        json.GetProperty(name).EnumerateArray().Select(v => v.GetString());

    private static Dictionary<string, string> Query(Uri uri) =>
        QueryHelpers.ParseQuery(uri.Query).ToDictionary(p => p.Key, p => p.Value.ToString());

    /// <summary>A sound request, with any parameter changed, or left out when null.</summary>
    private string Authorize(params (string Name, string? Value)[] changes)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = _clientId,
            ["redirect_uri"] = Callback,
            ["scope"] = "mcp:read mcp:write",
            ["state"] = "opaque state&=",
            ["resource"] = Resource,
            ["code_challenge"] = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(Verifier))),
            ["code_challenge_method"] = "S256"
        };
        foreach (var (name, value) in changes)
        {
            parameters[name] = value;
        }
        return QueryHelpers.AddQueryString("/oauth/authorize", parameters.Where(p => p.Value is not null));
    }

    private async Task<string> ApproveAsync(
        (Guid TenantId, Guid UserId) member, bool allowWrite = true, params (string, string?)[] changes)
    {
        var requestId = Query((await GetAsync(Authorize(changes))).Headers.Location!)["request"];
        var answer = await ConsentAsync(c => c.ApproveAsync(requestId, member.TenantId, member.UserId, allowWrite, member.UserId));
        answer.Result.Should().Be(OAuthAnswerResult.Answered);
        return answer.ContinueUrl!;
    }

    private async Task<string> CodeAsync(
        (Guid TenantId, Guid UserId) member, bool allowWrite = true, params (string, string?)[] changes) =>
        Query((await GetAsync(await ApproveAsync(member, allowWrite, changes))).Headers.Location!)["code"];

    private async Task<Answer> ConnectAsync((Guid TenantId, Guid UserId) member)
    {
        var tokens = await ExchangeAsync(await CodeAsync(member));
        tokens.Status.Should().Be(HttpStatusCode.OK);
        return tokens;
    }

    private Task<Answer> ExchangeAsync(string code, params (string Name, string? Value)[] changes)
    {
        var form = new Dictionary<string, string?>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = _clientId,
            ["redirect_uri"] = Callback,
            ["code_verifier"] = Verifier,
            ["resource"] = Resource
        };
        foreach (var (name, value) in changes)
        {
            form[name] = value;
        }
        return PostAsync("/oauth/token", form.Where(p => p.Value is not null).Select(p => (p.Key, p.Value!)).ToArray());
    }

    private Task<Answer> RefreshAsync(string refreshToken) =>
        PostAsync("/oauth/token", ("grant_type", "refresh_token"), ("client_id", _clientId), ("refresh_token", refreshToken));

    private async Task<Answer> PostAsync(string path, params (string Name, string Value)[] form)
    {
        using var client = Client();
        var response = await client.PostAsync(
            path, new FormUrlEncodedContent(form.Select(p => KeyValuePair.Create(p.Name, p.Value))));
        var body = await response.Content.ReadAsStringAsync();
        return new Answer(response.StatusCode, JsonDocument.Parse(body.Length > 0 ? body : "{}").RootElement);
    }

    private async Task<HttpResponseMessage> GetAsync(string pathAndQuery)
    {
        using var client = Client();
        return await client.GetAsync(pathAndQuery);
    }

    private async Task<T> ConsentAsync<T>(Func<IOAuthConsentService, Task<T>> call)
    {
        await using var scope = fixture.NextHost().Services.CreateAsyncScope();
        return await call(scope.ServiceProvider.GetRequiredService<IOAuthConsentService>());
    }

    private async Task<string?> StatusAsync(Guid userId)
    {
        await using var db = fixture.CreateDbContext();
        return await db.OAuthConnections.Where(c => c.UserId == userId).Select(c => c.Status).SingleAsync();
    }

    private HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = new Uri(fixture.NextHost().Urls.Single()),
        DefaultRequestHeaders = { { OAuthHostsFixture.CallerHeader, _caller } }
    };

    private async Task RegisterAsync(string clientId, string? secret = null, bool readOnlyByDefault = false)
    {
        await using var scope = fixture.NextHost().Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IOpenIddictApplicationManager>().CreateAsync(
            new OpenIddictApplicationDescriptor
            {
                ClientId = clientId,
                ClientSecret = secret,
                ClientType = secret is null ? ClientTypes.Public : ClientTypes.Confidential,
                DisplayName = "Test assistant",
                RedirectUris = { new Uri(Callback) },
                Permissions =
                {
                    Permissions.Endpoints.Authorization, Permissions.Endpoints.Token, Permissions.Endpoints.Revocation,
                    Permissions.GrantTypes.AuthorizationCode, Permissions.GrantTypes.RefreshToken,
                    Permissions.ResponseTypes.Code
                },
                Settings = { [OAuthConsentService.ReadOnlyByDefaultSetting] = readOnlyByDefault ? "true" : "false" }
            });
    }

    private async Task<(Guid TenantId, Guid UserId)> SeedMemberAsync(Role role = Role.Editor)
    {
        var (tenantId, userId) = (Guid.NewGuid(), Guid.NewGuid());
        await using var db = fixture.CreateDbContext();
        db.Tenants.Add(new Tenant { Id = tenantId, Name = "Household" });
        db.Users.Add(new User
        {
            Id = userId,
            TenantId = tenantId,
            Username = $"member-{userId:N}",
            Email = $"member-{userId:N}@example.com",
            FirstName = "Pat",
            LastName = "Member",
            PasswordHash = "unused",
            IsActive = true
        });
        await db.SaveChangesAsync();
        db.UserRoles.Add(new UserRole { Id = Guid.NewGuid(), TenantId = tenantId, UserId = userId, Role = role });
        db.RefreshTokens.Add(Session((tenantId, userId), userId));
        await db.SaveChangesAsync();
        return (tenantId, userId);
    }

    /// <summary>A signed-in session. The one a member is seeded with has their own id, to keep the tests short.</summary>
    private static RefreshToken Session((Guid TenantId, Guid UserId) member, Guid sessionId)
    {
        var session = RefreshToken.StartFamily(
            member.UserId, member.TenantId, $"hash-{Guid.NewGuid():N}", DateTime.UtcNow.AddDays(7), DateTime.UtcNow,
            deviceInfo: null, ipAddress: null, rememberMe: false);
        session.FamilyId = sessionId;
        return session;
    }

    private async Task EndSessionAsync(Guid sessionId)
    {
        await using var db = fixture.CreateDbContext();
        await db.RefreshTokens.IgnoreQueryFilters().Where(t => t.FamilyId == sessionId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.IsRevoked, true));
    }

    private sealed record Answer(HttpStatusCode Status, JsonElement Json)
    {
        public string this[string name] => Json.TryGetProperty(name, out var value)
            ? value.GetString()!
            : throw new InvalidOperationException($"No {name} in {(int)Status} {Json}");
    }
}

/// <summary>
/// A database and two copies of the host, sharing what the cloud's instances share: the database,
/// the Data Protection keys and the one-time store.
/// </summary>
public sealed class OAuthHostsFixture : IAsyncLifetime
{
    private readonly PostgresContainerFixture _postgres = new();
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly MemoryOneTimeStore _oneTime = new();
    private readonly List<WebApplication> _hosts = [];
    private int _turn;

    /// <summary>Names the address a request comes from, so that one test's fetches don't use up another's.</summary>
    public const string CallerHeader = "X-Test-Caller";

    /// <summary>Settings only this host knows: serve many households with plans, and run ahead of the time.</summary>
    public const string CloudSetting = "Test:Cloud", HoursAheadSetting = "Test:HoursAhead";

    /// <summary>What the internet answers when the hosts read a client's metadata document.</summary>
    public StubSites Sites { get; } = new();

    public async Task InitializeAsync()
    {
        await _postgres.InitializeAsync();
        _hosts.Add(await StartAsync());
        _hosts.Add(await StartAsync());
    }

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.DisposeAsync();
        }
        _oneTime.Dispose();
        await _postgres.DisposeAsync();
    }

    public HomeManagementDbContext CreateDbContext() => _postgres.CreateDbContext();

    /// <summary>The hosts take turns, so the steps of a sign-in land on different ones.</summary>
    public WebApplication NextHost() => _hosts[(Interlocked.Increment(ref _turn) & int.MaxValue) % _hosts.Count];

    /// <summary>Another copy of the host, with settings of its own.</summary>
    public Task<WebApplication> StartWithAsync(Dictionary<string, string?> settings) => StartAsync(settings);

    private async Task<WebApplication> StartAsync(Dictionary<string, string?>? settings = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders().AddConsole().SetMinimumLevel(LogLevel.Error);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureManagement:mcp_server_enabled"] = "true",
            ["BaseUrl"] = OAuthServerTests.BaseUrl
        }).AddInMemoryCollection(settings ?? []);
        builder.Services.AddDbContext<HomeManagementDbContext>(options =>
            options.UseNpgsql(_postgres.ConnectionString, npgsql => npgsql.EnableRetryOnFailure()));
        builder.Services.AddSingleton<IOneTimeStore>(_oneTime);
        builder.Services.AddSingleton<IDataProtectionProvider>(_keys);
        builder.Services.AddSingleton<IMultiTenancyOptions>(
            new MultiTenancyOptions { IsMultiTenantEnabled = builder.Configuration.GetValue<bool>(CloudSetting) });
        builder.Services.AddSingleton<TimeProvider>(
            new AheadTimeProvider(TimeSpan.FromHours(builder.Configuration.GetValue<double>(HoursAheadSetting))));
        builder.Services.AddOAuthServer(builder.Configuration, NullLogger.Instance);
        builder.Services.AddHttpClient("famick-oauth-client-metadata").ConfigurePrimaryHttpMessageHandler(() => Sites.Handler());
        // The assistant endpoint
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ITenantProvider, ClaimsTenantProvider>();
        builder.Services.AddScoped<IMcpAccessPolicy, McpAccessPolicy>();
        builder.Services.AddScoped<IMcpAccessTokenService, McpAccessTokenService>();
        builder.Services.AddScoped<ITodoItemService, TodoItemService>();
        builder.Services.AddFeatureFlags(builder.Configuration);
        builder.Services.AddMcp(builder.Configuration);
        builder.Services.AddMcpServer().WithTools<ProbeTools>();
        // The schemes the self-hosted app signs members in with
        builder.Services.AddHaIngressUserResolution(builder.Configuration);
        builder.Services.AddScoped<IHouseholdDeviceService>(_ => throw new InvalidOperationException("Not a device's credential"));
        builder.Services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = HaIngressAuthenticationDefaults.MultiplexPolicyScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            })
            .AddJwtBearer(options =>
            {
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    IssuerSigningKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32))
                };
                options.ForwardDefaultSelector = context =>
                    McpEndpointAuthenticationExtensions.SelectScheme(context)
                    ?? HouseholdDeviceAuthenticationExtensions.SelectScheme(context);
            })
            .AddHouseholdDevice()
            .AddMcpAuthentication()
            .AddHaIngress()
            .AddHaIngressOrFallbackPolicyScheme(
                JwtBearerDefaults.AuthenticationScheme, selectFirst: McpEndpointAuthenticationExtensions.SelectScheme);
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Connection.RemoteIpAddress = IPAddress.TryParse(context.Request.Headers[CallerHeader], out var caller) ? caller : null;
            return next(context);
        });
        app.UseAuthentication();
        app.UseHouseholdDeviceGate();
        app.UseMcpGate();
        app.UseAuthorization();
        app.MapGet("/api/v1/products", () => "products").RequireAuthorization();
        app.MapMcpEndpoint();
        app.MapFallback(() => Results.Text("<html></html>", "text/html"));
        await app.StartAsync();
        return app;
    }
}

/// <summary>The household and member a request's claims name, as the web hosts read them.</summary>
internal sealed class ClaimsTenantProvider(IHttpContextAccessor accessor) : ITenantProvider
{
    public Guid? TenantId => Claim("tenant_id");
    public Guid? UserId => Claim("sub");
    private Guid? Claim(string type) =>
        Guid.TryParse(accessor.HttpContext?.User.FindFirst(type)?.Value, out var id) ? id : null;
    public void SetTenantId(Guid tenantId) { }
    public void SetUserId(Guid userId) { }
    public void ClearTenantId() { }
    public void ClearUserId() { }
}

internal sealed class AheadTimeProvider(TimeSpan ahead) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + ahead;
}

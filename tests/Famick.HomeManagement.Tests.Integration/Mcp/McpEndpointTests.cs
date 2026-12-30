using System.Net;
using System.Reflection;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Mcp;
using Famick.HomeManagement.TestSupport.Containers;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;

namespace Famick.HomeManagement.Tests.Integration.Mcp;

/// <summary>
/// Who gets through to the MCP endpoint, and what they reach once there.
/// </summary>
[Collection(McpCollection.Name)]
public class McpEndpointTests
{
    private readonly PostgresContainerFixture _fixture;
    private readonly McpSeed _seed;

    public McpEndpointTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
        _seed = new McpSeed(fixture);
    }

    [Fact]
    public async Task A_token_reads_its_own_households_lists_and_no_others()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var ours = await _seed.HouseholdAsync("Ours");
        await _seed.HouseholdAsync("Theirs");
        var token = await _seed.TokenAsync(ours);

        var message = await McpTestHost.MessageAsync(await host.CallAsync(token.Token));

        var lists = message.GetProperty("result").GetProperty("structuredContent").GetProperty("shoppingLists");
        lists.GetArrayLength().Should().Be(1);
        lists[0].GetProperty("name").GetString().Should().Be("Ours");
        lists[0].GetProperty("store").GetString().Should().Be("Corner Store");
    }

    [Fact]
    public async Task An_assistant_can_initialize_and_find_the_tools()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        var initialized = await McpTestHost.MessageAsync(await McpTestHost.SendAsync(host.Client(token.Token), "initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "test", version = "1" }
        }));

        initialized.GetProperty("result").GetProperty("serverInfo").GetProperty("name").GetString().Should().Be("famick");
        (await host.ToolNamesAsync(token.Token)).Should().Contain("get_shopping_lists");
    }

    [Fact]
    public async Task Without_a_token_it_asks_for_one()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);

        var response = await host.CallAsync(bearer: null);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer");
    }

    [Fact]
    public async Task An_app_sign_in_works_on_the_api_and_not_here()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var signIn = McpTestHost.AppSignIn(await _seed.HouseholdAsync(role: Role.Admin));

        (await host.Client(signIn).GetAsync("/api/v1/members")).StatusCode.Should().Be(HttpStatusCode.OK);
        var response = await host.CallAsync(signIn);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ToString().Should().Contain("invalid_token");
    }

    [Fact]
    public async Task A_token_works_here_and_not_on_the_api()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.Client(token.Token).GetAsync("/api/v1/members")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Home_assistants_identity_headers_do_not_sign_in_here()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var client = host.Client();
        client.DefaultRequestHeaders.Add("X-Remote-User-Id", "ha-user");

        (await client.GetAsync("/api/v1/members")).StatusCode.Should().Be(HttpStatusCode.OK, "the headers are trusted elsewhere");
        (await McpTestHost.SendAsync(client, "tools/list")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("expired")]
    [InlineData("member deactivated")]
    [InlineData("member leaving")]
    [InlineData("member gone")]
    [InlineData("password change pending", HttpStatusCode.Forbidden)]
    [InlineData("terms pending", HttpStatusCode.Forbidden)]
    [InlineData("no role")]
    [InlineData("household inactive")]
    [InlineData("household being deleted")]
    public async Task Access_ends_on_the_next_call(string reason, HttpStatusCode answer = HttpStatusCode.Unauthorized)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.OK);

        await _seed.ChangeAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.Id == member.UserId);
            var household = await db.Tenants.SingleAsync(t => t.Id == member.TenantId);
            var stored = await db.McpAccessTokens.SingleAsync(t => t.Id == token.Details.Id);
            switch (reason)
            {
                case "revoked": stored.RevokedAt = DateTime.UtcNow; break;
                case "expired": stored.ExpiresAt = DateTime.UtcNow.AddSeconds(-1); break;
                case "member deactivated": user.IsActive = false; break;
                case "member leaving": user.DeletionRequestedAt = DateTime.UtcNow; break;
                case "member gone": db.Users.Remove(user); break;
                case "password change pending": user.MustChangePassword = true; break;
                case "terms pending": user.TermsVersion = "2025-01-01"; break;
                case "no role": db.UserRoles.RemoveRange(db.UserRoles.Where(r => r.UserId == user.Id)); break;
                case "household inactive": household.IsActive = false; break;
                case "household being deleted": household.DeletionRequestedAt = DateTime.UtcNow; break;
                default: throw new ArgumentOutOfRangeException(nameof(reason));
            }
        });

        var refused = await host.CallAsync(token.Token);
        refused.StatusCode.Should().Be(answer);
        if (answer == HttpStatusCode.Forbidden)
        {
            // Signing in again wouldn't help, so the assistant is told what will
            (await refused.Content.ReadAsStringAsync()).Should().Contain("Sign in to Famick first");
        }
    }

    [Fact]
    public async Task Using_a_token_is_not_taken_for_the_member_coming_back()
    {
        // The app calls off a pending deletion when the member signs in and makes a request
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);

        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.OK);

        host.Deletions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("DELETE")]
    public async Task Only_post_is_answered(string method)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        var response = await host.Client(token.Token).SendAsync(new HttpRequestMessage(new HttpMethod(method), "/mcp"));

        response.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        response.Content.Headers.Allow.Should().Equal("POST");
        (await host.Client().GetAsync("/some/page")).StatusCode.Should().Be(HttpStatusCode.OK, "the page fallback is there to fall into");
    }

    [Theory]
    [InlineData(GatePlacement.Missing, true)]
    [InlineData(GatePlacement.BeforeAuthentication, true)]
    [InlineData(GatePlacement.AfterAuthentication, false)]
    internal async Task A_host_wired_wrong_answers_no_one(GatePlacement gate, bool selectScheme)
    {
        await using var host = await McpTestHost.StartAsync(_fixture, gate: gate, selectScheme: selectScheme);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_tool_that_changes_things_needs_both_the_grant_and_the_role()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var reads = await _seed.TokenAsync(member);
        var writes = await _seed.TokenAsync(member, allowWrite: true);

        (await host.ToolNamesAsync(reads.Token)).Should().NotContain("probe_write");
        (await WroteAsync(host, reads.Token)).Should().BeFalse("the token was only granted reading");
        (await host.ToolNamesAsync(writes.Token)).Should().Contain("probe_write");
        (await WroteAsync(host, writes.Token)).Should().BeTrue();

        // Demoted, then given the role back
        await SetRoleAsync(member, Role.Viewer);
        (await host.ToolNamesAsync(writes.Token)).Should().NotContain("probe_write").And.Contain("get_shopping_lists");
        (await WroteAsync(host, writes.Token)).Should().BeFalse("a Viewer can't make changes");
        await SetRoleAsync(member, Role.Editor);
        (await WroteAsync(host, writes.Token)).Should().BeTrue();
    }

    [Theory]
    [InlineData(SubscriptionTier.Home, null, null, true)]
    [InlineData(SubscriptionTier.Home, null, 10, true)]
    [InlineData(SubscriptionTier.Free, 10, null, true)]
    [InlineData(SubscriptionTier.Organize, 10, null, true)]
    [InlineData(SubscriptionTier.Organize, null, null, false)]
    [InlineData(SubscriptionTier.Free, null, null, false)]
    [InlineData(SubscriptionTier.Free, -1, null, false)]
    [InlineData(SubscriptionTier.Home, null, -1, false)]
    public async Task In_the_cloud_it_takes_a_current_home_plan(
        SubscriptionTier tier, int? trialEndsInDays, int? expiresInDays, bool allowed)
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(async db =>
        {
            var household = await db.Tenants.SingleAsync(t => t.Id == member.TenantId);
            household.SubscriptionTier = tier;
            household.TrialEndsAt = trialEndsInDays is { } t ? DateTime.UtcNow.AddDays(t) : null;
            household.SubscriptionExpiresAt = expiresInDays is { } e ? DateTime.UtcNow.AddDays(e) : null;
        });

        var response = await host.CallAsync(token.Token);

        response.StatusCode.Should().Be(allowed ? HttpStatusCode.OK : HttpStatusCode.Forbidden);
        if (!allowed)
        {
            (await response.Content.ReadAsStringAsync()).Should().Contain("Home plan");
        }
    }

    [Fact]
    public async Task Self_hosted_needs_no_plan()
    {
        await using var host = await McpTestHost.StartAsync(_fixture, cloud: false);
        var member = await _seed.HouseholdAsync();
        var token = await _seed.TokenAsync(member);
        await _seed.ChangeAsync(async db =>
            (await db.Tenants.SingleAsync(t => t.Id == member.TenantId)).SubscriptionTier = SubscriptionTier.Free);

        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_request_scoped_to_another_household_goes_no_further()
    {
        await using var host = await McpTestHost.StartAsync(_fixture, tenant: Guid.NewGuid());
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task With_the_flag_off_there_is_nothing_here()
    {
        await using var host = await McpTestHost.StartAsync(_fixture, enabled: false);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync());

        (await host.CallAsync(token.Token)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await host.Client().GetAsync("/mcp")).StatusCode.Should().Be(HttpStatusCode.NotFound, "not the web app's page");
    }

    [Fact]
    public async Task Each_token_has_its_own_rate_limit()
    {
        await using var host = await McpTestHost.StartAsync(_fixture, requestsPerMinute: 2);
        var member = await _seed.HouseholdAsync();
        var busy = await _seed.TokenAsync(member);
        var other = await _seed.TokenAsync(member);

        (await host.CallAsync(busy.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await host.CallAsync(busy.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
        var limited = await host.CallAsync(busy.Token);

        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        limited.Headers.RetryAfter!.Delta.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
        (await host.CallAsync(other.Token)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_call_is_logged_without_what_was_said()
    {
        await using var host = await McpTestHost.StartAsync(_fixture);
        var token = await _seed.TokenAsync(await _seed.HouseholdAsync("Secret list"), allowWrite: true);

        await host.CallAsync(token.Token, "probe_write", new { text = "private words" });
        await host.CallAsync(token.Token);
        await host.CallAsync(token.Token, "made\nup");

        host.Logs.Lines.Should().Contain(l => l.StartsWith($"MCP tool probe_write called with credential {token.Details.Id}: ok"));
        host.Logs.Lines.Should().Contain(l => l.StartsWith("MCP tool get_shopping_lists"));
        host.Logs.Lines.Should().NotContain(l => l.Contains("made\nup") || l.Contains("private words") || l.Contains("Secret list") || l.Contains(token.Token));
    }

    [Fact]
    public void Every_tool_says_whether_it_reads_or_writes()
    {
        var tools = typeof(McpPolicies).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance))
            .Select(m => (Method: m, Tool: m.GetCustomAttribute<McpServerToolAttribute>()))
            .Where(m => m.Tool is not null)
            .ToList();

        tools.Should().NotBeEmpty();
        tools.Should().AllSatisfy(t => t.Method.GetCustomAttribute<AuthorizeAttribute>()!.Policy
            .Should().Be(t.Tool!.ReadOnly ? McpPolicies.Read : McpPolicies.Write, t.Tool.Name));
    }

    private Task SetRoleAsync(Member member, Role role) => _seed.ChangeAsync(async db =>
        (await db.UserRoles.SingleAsync(r => r.UserId == member.UserId)).Role = role);

    private static async Task<bool> WroteAsync(McpTestHost host, string token)
    {
        var body = await (await host.CallAsync(token, "probe_write", new { text = "abc" })).Content.ReadAsStringAsync();
        return body.Contains("wrote 3");
    }
}

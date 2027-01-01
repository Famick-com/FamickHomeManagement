using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Famick.HomeManagement.Core.DTOs.Mcp;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Domain.Enums;
using Famick.HomeManagement.Infrastructure.Configuration;
using Famick.HomeManagement.Infrastructure.OAuth;
using Famick.HomeManagement.Infrastructure.Services;
using Famick.HomeManagement.Mcp;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Server;
using Moq;
using Xunit;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Famick.HomeManagement.Shared.Tests.Integration.OAuth;

/// <summary>
/// The assistant endpoint, reached by signing in: from finding out where to, to a tool call.
/// </summary>
public partial class OAuthServerTests
{
    private const string MetadataAddress = $"{BaseUrl}/.well-known/oauth-protected-resource/mcp";

    [Fact]
    public async Task An_assistant_finds_out_where_to_sign_in_and_then_calls_a_tool()
    {
        var refused = await McpAsync(null, "tools/list");
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        refused.Headers.WwwAuthenticate.Single().ToString().Should().Be($"Bearer resource_metadata=\"{MetadataAddress}\"");

        var resource = await JsonAsync(new Uri(MetadataAddress).PathAndQuery);
        resource.GetProperty("resource").GetString().Should().Be(Resource);
        var server = await JsonAsync("/.well-known/oauth-authorization-server");
        Strings(resource, "authorization_servers").Should().Equal(server.GetProperty("issuer").GetString());
        Strings(resource, "scopes_supported").Should().Equal("mcp:read", "mcp:write");
        Strings(resource, "bearer_methods_supported").Should().Equal("header");

        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);

        var connection = await ConnectionAsync(member);
        (await WhoAmIAsync(tokens["access_token"])).Should().Be($"{member.TenantId} {member.UserId} {connection.Id}");
        (await ToolNamesAsync(tokens["access_token"])).Should().Contain("probe_write");
    }

    [Fact]
    public async Task The_shorter_metadata_address_says_the_same()
    {
        var shorter = await JsonAsync("/.well-known/oauth-protected-resource");

        shorter.GetRawText().Should().Be((await JsonAsync("/.well-known/oauth-protected-resource/mcp")).GetRawText());
    }

    [Fact]
    public async Task A_renewed_token_is_the_same_credential()
    {
        var member = await SeedMemberAsync();
        var first = await ConnectAsync(member);
        var before = await WhoAmIAsync(first["access_token"]);

        var second = await RefreshAsync(first["refresh_token"]);

        (await WhoAmIAsync(second["access_token"])).Should().Be(before, "the rate limit counts by it");
    }

    [Theory]
    [InlineData("read only")]
    [InlineData("viewer")]
    public async Task Tools_that_make_changes_need_both_the_grant_and_the_role(string without)
    {
        var member = await SeedMemberAsync(without == "viewer" ? Role.Viewer : Role.Editor);
        var tokens = await ExchangeAsync(await CodeAsync(member, allowWrite: without != "read only"));

        (await ToolNamesAsync(tokens["access_token"])).Should().Contain("probe_whoami").And.NotContain("probe_write");
    }

    [Fact]
    public async Task A_change_needs_write_access_and_is_kept_with_the_connection()
    {
        var reader = await SeedMemberAsync();
        var readOnly = await ExchangeAsync(await CodeAsync(reader, allowWrite: false));
        var writer = await SeedMemberAsync();
        var tokens = await ConnectAsync(writer);

        await AddTodoAsync(readOnly["access_token"], "Not granted");
        await AddTodoAsync(tokens["access_token"], "Granted");
        await using var db = fixture.CreateDbContext();
        await db.UserRoles.Where(r => r.UserId == writer.UserId).ExecuteUpdateAsync(r => r.SetProperty(x => x.Role, Role.Viewer));
        await AddTodoAsync(tokens["access_token"], "No longer an Editor");

        (await db.TodoItems.IgnoreQueryFilters().Where(t => t.TenantId == reader.TenantId || t.TenantId == writer.TenantId)
            .Select(t => t.Description).ToListAsync()).Should().Equal("Granted");
        var change = await db.McpChanges.IgnoreQueryFilters().SingleAsync(c => c.UserId == reader.UserId || c.UserId == writer.UserId);
        var connection = (await ConnectionAsync(writer)).Id;
        (change.Tool, change.CredentialId).Should().Be(("add_todo", connection));
        (await Tokens(db, writer).ListOwnAsync()).Should().ContainSingle(t => t.AllowWrite && t.WriteBlockedByRole);

        // The member and an admin of the household can look back at it, until the connection ends
        var housemate = (writer.TenantId, Guid.NewGuid());
        (await Tokens(db, writer).ListChangesAsync(connection, anyMember: false)).Should().ContainSingle(c => c.RecordName == "Granted");
        (await Tokens(db, housemate).ListChangesAsync(connection, anyMember: true)).Should().ContainSingle();
        (await Tokens(db, housemate).ListChangesAsync(connection, anyMember: false)).Should().BeNull();
        (await Tokens(db, reader).ListChangesAsync(connection, anyMember: true)).Should().BeNull();
        await Tokens(db, writer).RevokeAsync(connection, anyMember: false);
        (await Tokens(db, writer).ListChangesAsync(connection, anyMember: false)).Should().BeNull();

        Task AddTodoAsync(string accessToken, string title) =>
            McpAsync(accessToken, "tools/call", parameters: new { name = "add_todo", arguments = new { title } });
    }

    [Fact]
    public async Task A_token_opens_the_endpoint_and_nothing_else()
    {
        var tokens = await ConnectAsync(await SeedMemberAsync());

        (await McpAsync(tokens["access_token"], "tools/list")).StatusCode.Should().Be(HttpStatusCode.OK);
        using var client = Client();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens["access_token"]);
        (await client.GetAsync("/api/v1/products")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("refresh token")]
    [InlineData("code")]
    [InlineData("changed token")]
    [InlineData("nonsense")]
    public async Task Anything_but_an_access_token_is_refused(string kind)
    {
        var member = await SeedMemberAsync();
        var bearer = kind == "code" ? await CodeAsync(member) : (await ConnectAsync(member))[
            kind == "refresh token" ? "refresh_token" : "access_token"];
        bearer = kind switch
        {
            "changed token" => (bearer[0] == 'A' ? 'B' : 'A') + bearer[1..],
            "nonsense" => "nonsense",
            _ => bearer
        };

        var response = await McpAsync(bearer, "tools/list");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Single().ToString()
            .Should().Be($"Bearer error=\"invalid_token\", resource_metadata=\"{MetadataAddress}\"");
    }

    [Theory]
    [InlineData("disconnected by the member")]
    [InlineData("disconnected by the assistant")]
    [InlineData("only the connection ended")]
    [InlineData("every session ended")]
    [InlineData("member deactivated")]
    public async Task The_next_call_is_refused_once_a_connection_ends(string how)
    {
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);
        (await McpAsync(tokens["access_token"], "tools/list")).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var db = fixture.CreateDbContext();
        switch (how)
        {
            case "disconnected by the member":
                (await Tokens(db, member).RevokeAsync((await ConnectionAsync(member)).Id, anyMember: false)).Should().BeTrue();
                break;
            case "disconnected by the assistant":
                await PostAsync("/oauth/revoke", ("token", tokens["refresh_token"]), ("client_id", _clientId));
                break;
            case "only the connection ended":
                await db.OAuthConnections.Where(c => c.UserId == member.UserId)
                    .ExecuteUpdateAsync(c => c.SetProperty(x => x.Status, Statuses.Revoked));
                break;
            case "every session ended":
                // What a changed password and logging out everywhere do
                await OAuthConnections.RevokeAllForUserAsync(db, member.UserId, default);
                await db.SaveChangesAsync();
                break;
            case "member deactivated":
                await db.Users.Where(u => u.Id == member.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false));
                break;
        }

        (await McpAsync(tokens["access_token"], "tools/list")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_member_with_something_to_do_first_is_not_sent_to_sign_in_again()
    {
        // The connection can still renew, so a 401 would have the assistant renew and ask for ever
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);
        await using var db = fixture.CreateDbContext();
        await db.Users.Where(u => u.Id == member.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.MustChangePassword, true));

        var refused = await McpAsync(tokens["access_token"], "tools/list");

        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        refused.Headers.WwwAuthenticate.Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_stops_working_when_it_expires()
    {
        var tokens = await ConnectAsync(await SeedMemberAsync());
        await using var sooner = await fixture.StartWithAsync(new() { [OAuthHostsFixture.HoursAheadSetting] = "0.9" });
        await using var later = await fixture.StartWithAsync(new() { [OAuthHostsFixture.HoursAheadSetting] = "1.1" });

        (await McpAsync(tokens["access_token"], "tools/list", sooner)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await McpAsync(tokens["access_token"], "tools/list", later)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_token_for_another_address_is_refused()
    {
        var tokens = await ConnectAsync(await SeedMemberAsync());
        await using var elsewhere = await fixture.StartWithAsync(new() { ["BaseUrl"] = "https://elsewhere.example.com" });

        (await McpAsync(tokens["access_token"], "tools/list", elsewhere)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task In_the_cloud_a_lapsed_plan_is_refused_on_the_next_call()
    {
        var member = await SeedMemberAsync();
        await SetTierAsync(member, SubscriptionTier.Home);
        var tokens = await ConnectAsync(member);
        await using var cloud = await fixture.StartWithAsync(new() { [OAuthHostsFixture.CloudSetting] = "true" });
        (await McpAsync(tokens["access_token"], "tools/list", cloud)).StatusCode.Should().Be(HttpStatusCode.OK);

        await SetTierAsync(member, SubscriptionTier.Free);

        (await McpAsync(tokens["access_token"], "tools/list", cloud)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("FeatureManagement:mcp_server_enabled", "false", HttpStatusCode.NotFound)]
    [InlineData("BaseUrl", "http://localhost", HttpStatusCode.Unauthorized)]
    public async Task Without_the_sign_in_server_nothing_points_to_it(string setting, string value, HttpStatusCode mcp)
    {
        await using var host = await fixture.StartWithAsync(new() { [setting] = value });
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(host.Urls.Single()) };

        (await client.GetAsync("/.well-known/oauth-protected-resource/mcp")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await client.GetAsync("/.well-known/oauth-protected-resource")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var refused = await McpAsync(null, "tools/list", host);
        refused.StatusCode.Should().Be(mcp);
        refused.Headers.WwwAuthenticate.ToString().Should().NotContain("resource_metadata");
    }

    [Fact]
    public async Task Connections_are_listed_with_the_tokens_and_revoked_the_same_way()
    {
        var member = await SeedMemberAsync();
        var other = await SeedMemberAsync();
        await ExchangeAsync(await CodeAsync(member, allowWrite: false));
        await using var db = fixture.CreateDbContext();
        var created = (await Tokens(db, member).CreateAsync(new() { Name = "Script" }, sessionIssuedAt: null)).Created!;
        var connection = await ConnectionAsync(member);

        var listed = await Tokens(db, member).ListOwnAsync();

        listed.Select(t => (t.Id, t.IsConnection)).Should().Equal((created.Details.Id, false), (connection.Id, true));
        listed[1].Name.Should().Be("Test assistant");
        listed[1].UserName.Should().Be("Pat Member");
        listed[1].AllowWrite.Should().BeFalse();
        listed[1].DisplayPrefix.Should().BeEmpty();
        listed[1].LastUsedAt.Should().BeNull();
        listed[1].ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddDays(90), TimeSpan.FromMinutes(1));
        (await Tokens(db, member).ListHouseholdAsync()).Should().HaveCount(2);

        // Another household sees and ends neither
        (await Tokens(db, other).ListHouseholdAsync()).Should().BeEmpty();
        (await Tokens(db, other).RevokeAsync(connection.Id, anyMember: true)).Should().BeFalse();

        // Nor does another member of this one, unless they are an admin
        var housemate = (member.TenantId, Guid.NewGuid());
        (await Tokens(db, housemate).ListOwnAsync()).Should().BeEmpty();
        (await Tokens(db, housemate).RevokeAsync(connection.Id, anyMember: false)).Should().BeFalse();
        (await Tokens(db, housemate).RevokeAsync(connection.Id, anyMember: true)).Should().BeTrue();

        (await Tokens(db, member).ListOwnAsync()).Select(t => t.Id).Should().Equal(created.Details.Id);
        (await Tokens(db, member).RevokeAsync(connection.Id, anyMember: false)).Should().BeFalse("it has ended already");
    }

    [Fact]
    public async Task A_connection_with_nothing_left_to_use_is_not_listed()
    {
        var member = await SeedMemberAsync();
        await ConnectAsync(member);
        await using var db = fixture.CreateDbContext();
        await db.Set<OAuthToken>().Where(t => t.Subject == member.UserId.ToString())
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.ExpirationDate, DateTime.UtcNow.AddMinutes(-1)));

        (await Tokens(db, member).ListOwnAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Last_use_is_recorded_every_few_minutes_and_does_not_get_in_the_way_of_a_renewal()
    {
        var member = await SeedMemberAsync();
        var tokens = await ConnectAsync(member);
        var before = await ConnectionAsync(member);

        await McpAsync(tokens["access_token"], "tools/list");
        var used = await ConnectionAsync(member);
        await McpAsync(tokens["access_token"], "tools/list");

        used.LastUsedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
        (used.UpdatedAt, used.ConcurrencyToken).Should().Be((before.UpdatedAt, before.ConcurrencyToken));
        (await ConnectionAsync(member)).LastUsedAt.Should().Be(used.LastUsedAt);
        await using var later = await fixture.StartWithAsync(new() { [OAuthHostsFixture.HoursAheadSetting] = "0.1" });
        await McpAsync(tokens["access_token"], "tools/list", later);
        (await ConnectionAsync(member)).LastUsedAt.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(6), TimeSpan.FromMinutes(1));
        (await RefreshAsync(tokens["refresh_token"])).Status.Should().Be(HttpStatusCode.OK);
    }

    private McpAccessTokenService Tokens(
        Infrastructure.Data.HomeManagementDbContext db, (Guid TenantId, Guid UserId) member) => new(
        db,
        Mock.Of<ITenantProvider>(t => t.TenantId == member.TenantId && t.UserId == member.UserId),
        new McpAccessPolicy(db, new MultiTenancyOptions { IsMultiTenantEnabled = false }, new ConfigurationBuilder().Build()),
        NullLogger<McpAccessTokenService>.Instance);

    private async Task<OAuthConnection> ConnectionAsync((Guid TenantId, Guid UserId) member)
    {
        await using var db = fixture.CreateDbContext();
        return await db.OAuthConnections.AsNoTracking().SingleAsync(c => c.UserId == member.UserId);
    }

    private async Task SetTierAsync((Guid TenantId, Guid UserId) member, SubscriptionTier tier)
    {
        await using var db = fixture.CreateDbContext();
        await db.Tenants.Where(t => t.Id == member.TenantId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.SubscriptionTier, tier));
    }

    private async Task<JsonElement> JsonAsync(string path)
    {
        var response = await GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }

    private async Task<string?> WhoAmIAsync(string accessToken) =>
        (await MessageAsync(await McpAsync(accessToken, "tools/call", parameters: new { name = "probe_whoami", arguments = new { } })))
        .GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString();

    private async Task<List<string?>> ToolNamesAsync(string accessToken) =>
        (await MessageAsync(await McpAsync(accessToken, "tools/list")))
        .GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();

    private async Task<HttpResponseMessage> McpAsync(
        string? accessToken, string method, WebApplication? host = null, object? parameters = null)
    {
        using var client = new HttpClient(new HttpClientHandler { UseProxy = false });
        client.BaseAddress = new Uri((host ?? fixture.NextHost()).Urls.Single());
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        client.DefaultRequestHeaders.Accept.ParseAdd("text/event-stream");
        client.DefaultRequestHeaders.Authorization = accessToken is null ? null : new("Bearer", accessToken);
        var body = JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = parameters ?? new { } });
        return await client.PostAsync("/mcp", new StringContent(body, Encoding.UTF8, "application/json"));
    }

    /// <summary>The JSON-RPC message in a response, which may come as an event stream.</summary>
    private static async Task<JsonElement> MessageAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        var data = body.Split('\n').LastOrDefault(l => l.StartsWith("data:", StringComparison.Ordinal))?[5..] ?? body;
        return JsonDocument.Parse(data).RootElement;
    }
}

[McpServerToolType]
public class ProbeTools
{
    [McpServerTool(Name = "probe_whoami")]
    [Authorize(Policy = McpPolicies.Read)]
    public static string WhoAmI(ClaimsPrincipal user) =>
        $"{user.FindFirstValue("tenant_id")} {user.FindFirstValue("sub")} {user.FindFirstValue("mcp_credential_id")}";

    [McpServerTool(Name = "probe_write")]
    [Authorize(Policy = McpPolicies.Write)]
    public static string Write() => "wrote";
}

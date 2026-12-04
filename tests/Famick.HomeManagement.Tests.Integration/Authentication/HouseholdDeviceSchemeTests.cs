using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Web.Shared;
using Famick.HomeManagement.Web.Shared.Authentication;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Moq;

namespace Famick.HomeManagement.Tests.Integration.Authentication;

/// <summary>
/// A household device credential through the authentication pipeline both hosts use: the JWT
/// bearer scheme hands it to the device scheme, and the gate keeps the device to endpoints marked
/// for it.
/// </summary>
public class HouseholdDeviceSchemeTests
{
    private const string Credential = "fhd_issued-credential";
    private static readonly AuthenticatedHouseholdDevice Device = new(Guid.NewGuid(), Guid.NewGuid(), "Den TV");

    private readonly Mock<IHouseholdDeviceService> _devices = new();

    public HouseholdDeviceSchemeTests()
    {
        _devices.Setup(d => d.AuthenticateAsync(Credential, It.IsAny<CancellationToken>())).ReturnsAsync(Device);
    }

    [Fact]
    public async Task A_device_signs_in_to_its_household_on_an_endpoint_marked_for_devices()
    {
        using var host = await StartAsync();

        var response = await Client(host, Credential).GetAsync("/for-devices");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().Be($"{Device.TenantId} Den TV");
    }

    [Fact]
    public async Task A_device_can_make_the_editor_writes_it_is_allowed()
    {
        using var host = await StartAsync();

        var response = await Client(host, Credential).PostAsync("/for-devices/write", null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_editor_role_does_not_carry_a_device_past_the_gate()
    {
        using var host = await StartAsync();

        var response = await Client(host, Credential).PostAsync("/members/write", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("/members")]
    [InlineData("/anonymous")]
    public async Task A_device_is_refused_everywhere_else(string path)
    {
        using var host = await StartAsync();

        var response = await Client(host, Credential).GetAsync(path);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_revoked_credential_is_unauthenticated()
    {
        using var host = await StartAsync();

        var response = await Client(host, "fhd_revoked").GetAsync("/for-devices");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Other_bearer_tokens_stay_with_the_jwt_scheme()
    {
        using var host = await StartAsync();

        var response = await Client(host, "eyJhbGciOiJIUzI1NiJ9.e30.not-signed").GetAsync("/members");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _devices.Verify(d => d.AuthenticateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Without_a_credential_nothing_changes()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        (await client.GetAsync("/for-devices")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/anonymous")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static HttpClient Client(IHost host, string bearer)
    {
        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return client;
    }

    private async Task<IHost> StartAsync() =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(_devices.Object);
                    services.AddRouting();
                    services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
                        .AddJwtBearer(options =>
                        {
                            options.MapInboundClaims = false;
                            options.TokenValidationParameters = new TokenValidationParameters
                            {
                                ValidateIssuer = false,
                                ValidateAudience = false,
                                IssuerSigningKey = new SymmetricSecurityKey(RandomNumberGenerator.GetBytes(32))
                            };
                            options.ForwardDefaultSelector = HouseholdDeviceAuthenticationExtensions.SelectScheme;
                        })
                        .AddHouseholdDevice();
                    services.AddAuthorization(AuthorizationPolicies.Configure);
                })
                .Configure(app =>
                {
                    app.UseRouting();
                    app.UseAuthentication();
                    app.UseHouseholdDeviceGate();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/for-devices", (ClaimsPrincipal user) =>
                                $"{user.FindFirst("tenant_id")!.Value} {user.Identity!.Name}")
                            .RequireAuthorization()
                            .WithMetadata(new AllowHouseholdDeviceAttribute());
                        endpoints.MapPost("/for-devices/write", () => "ok")
                            .RequireAuthorization("RequireEditor")
                            .WithMetadata(new AllowHouseholdDeviceAttribute());
                        endpoints.MapGet("/members", () => "ok").RequireAuthorization();
                        endpoints.MapPost("/members/write", () => "ok").RequireAuthorization("RequireEditor");
                        endpoints.MapGet("/anonymous", () => "ok").AllowAnonymous();
                    });
                }))
            .StartAsync();
}

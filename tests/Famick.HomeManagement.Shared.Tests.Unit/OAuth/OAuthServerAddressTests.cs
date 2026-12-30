using Famick.HomeManagement.Core.Interfaces;
using Famick.HomeManagement.Web.Shared.OAuth;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Famick.HomeManagement.Shared.Tests.Unit.OAuth;

public class OAuthServerAddressTests
{
    [Theory]
    [InlineData("https://app.famick.com")]
    [InlineData("https://app.famick.com/")]
    public void A_public_https_address_is_the_issuer(string baseUrl)
    {
        var address = OAuthServerAddress.From(baseUrl, out var problem);

        problem.Should().BeNull();
        address!.Issuer.AbsoluteUri.Should().Be("https://app.famick.com/");
        address.Resource.Should().Be("https://app.famick.com/mcp");
    }

    [Fact]
    public void A_port_is_kept()
        => OAuthServerAddress.From("https://home.example.com:8443", out _)!.Resource
            .Should().Be("https://home.example.com:8443/mcp");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("home.example.com")]
    [InlineData("http://home.example.com")]
    [InlineData("https://home.example.com/famick")]
    [InlineData("https://home.example.com/?a=b")]
    [InlineData("https://user@home.example.com")]
    [InlineData("https://localhost:5001")]
    [InlineData("https://homeserver")]
    [InlineData("https://homeassistant.local")]
    [InlineData("https://homeassistant.local./")]
    [InlineData("https://homeserver.")]
    [InlineData("https://famick.home.arpa")]
    [InlineData("https://192.168.1.10")]
    [InlineData("https://192.168.1.10.")]
    [InlineData("https://[fd00::1]")]
    [InlineData("https://a\u200d.example")]
    [InlineData("https://b\u00fccher\u3002local")]
    public void An_address_assistants_cannot_reach_is_refused_with_the_reason(string? baseUrl)
    {
        OAuthServerAddress.From(baseUrl, out var problem).Should().BeNull();
        problem.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(null, "https://home.example.com", false)]
    [InlineData("false", "https://home.example.com", false)]
    [InlineData("true", "http://192.168.1.10", false)]
    [InlineData("true", "https://home.example.com", true)]
    public void The_server_is_added_only_with_the_flag_and_a_public_address(string? flag, string baseUrl, bool added)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureManagement:mcp_server_enabled"] = flag,
            ["BaseUrl"] = baseUrl
        }).Build();
        var services = new ServiceCollection();

        services.AddOAuthServer(configuration, NullLogger.Instance);

        services.Any(s => s.ServiceType == typeof(IOAuthConsentService)).Should().Be(added);
        if (!added)
        {
            services.Should().BeEmpty();
        }
    }

    [Fact]
    public void An_international_name_is_given_in_ascii()
    {
        var address = OAuthServerAddress.From("https://b\u00fccher.example", out _)!;

        address.Issuer.AbsoluteUri.Should().Be("https://xn--bcher-kva.example/");
        address.Resource.Should().Be("https://xn--bcher-kva.example/mcp");
    }
}

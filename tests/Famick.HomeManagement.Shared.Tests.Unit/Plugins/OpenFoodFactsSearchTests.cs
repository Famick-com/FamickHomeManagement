using System.Net;
using System.Text;
using Famick.HomeManagement.Core.Platform;
using Famick.HomeManagement.Infrastructure.Plugins.OpenFoodFacts;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Famick.HomeManagement.Shared.Tests.Unit.Plugins;

/// <summary>
/// Name searches go to Open Food Facts' Search-a-licious service; the legacy /cgi/search.pl
/// answers 503 past a few requests a minute (#312).
/// </summary>
public class OpenFoodFactsSearchTests
{
    // Two hits trimmed from a real response for "cheerios" (2026-12-18).
    private const string CheeriosHits = """
        {
          "count": 432,
          "page": 1,
          "page_size": 2,
          "hits": [
            {
              "code": "0016000487727",
              "product_name": "Cheerios",
              "product_name_en": "Cheerios",
              "brands": ["xx:General Mills"],
              "categories_tags": ["en:breakfast-cereals"],
              "image_front_url": "https://images.openfoodfacts.org/images/products/001/600/048/7727/front_en.jpg",
              "image_front_small_url": "https://images.openfoodfacts.org/images/products/001/600/048/7727/front_en.200.jpg",
              "ingredients_text_en": "Whole grain oats, corn starch, sugar, salt",
              "serving_size": "1 cup (39 g)",
              "serving_quantity": 39.0,
              "nutriscore_grade": "b",
              "nova_group": 4,
              "nutriments": { "energy-kcal_100g": 359, "proteins_100g": 12.8 },
              "_score": 21.4
            },
            {
              "code": "0016000275645",
              "product_name": "Cheerios",
              "brands": ["xx:cheerios", "xx:General Mills"]
            },
            {
              "code": "00164313",
              "product_name": "Cheerios",
              "brands": "General Mills"
            },
            {
              "code": "00166560",
              "product_name": "Cheerios",
              "brands": ["xx:General Mills", 42, { "odd": true }]
            },
            {
              "code": "00166561",
              "product_name": "Cheerios",
              "brands": 7
            }
          ]
        }
        """;

    private readonly List<Uri> _requests = [];

    [Fact]
    public async Task A_name_search_asks_search_a_licious()
    {
        var plugin = await PluginAnswering(HttpStatusCode.OK, CheeriosHits);

        await plugin.LookupAsync("honey nut cheerios", maxResults: 10);

        var request = _requests.Should().ContainSingle().Subject;
        request.Host.Should().Be("search.openfoodfacts.org");
        request.AbsolutePath.Should().Be("/search");
        request.Query.Should().Contain("q=honey%20nut%20cheerios").And.Contain("page_size=10")
            .And.Contain("fields=").And.Contain("langs=en");
    }

    [Fact]
    public async Task Hits_come_back_as_lookup_results()
    {
        var plugin = await PluginAnswering(HttpStatusCode.OK, CheeriosHits);

        var results = await plugin.LookupAsync("cheerios");

        results.Should().HaveCount(5, "an odd brands value is skipped, not a failed response");
        var first = results[0];
        first.Name.Should().Be("Cheerios");
        first.BrandName.Should().Be("General Mills", "the language prefix on brand tags is dropped");
        first.ThumbnailUrl!.ImageUrl.Should().EndWith("front_en.200.jpg");
        first.ImageUrl!.ImageUrl.Should().EndWith("front_en.jpg");
        first.Barcodes.Should().ContainSingle();
        first.Nutrition!.Calories.Should().Be(359);
        first.ServingSizeDescription.Should().Be("1 cup (39 g)");
        first.Ingredients.Should().Be("Whole grain oats, corn starch, sugar, salt");
        first.AdditionalData!["nova_group"].Should().Be(4);

        results[1].BrandName.Should().Be("Cheerios, General Mills", "a brand tag is made readable");
        results[2].BrandName.Should().Be("General Mills", "a plain string is read as one brand");
        results[3].BrandName.Should().Be("General Mills");
        results[4].BrandName.Should().BeNull();
    }

    [Theory]
    [InlineData("cheerios \"honey nut", "cheerios \\\"honey nut")]
    [InlineData("peanut butter:", "peanut butter\\:")]
    [InlineData("oreo [double", "oreo \\[double")]
    [InlineData("salt AND pepper", "salt and pepper")]
    [InlineData("half-and-half", "half\\-and\\-half")]
    [InlineData("milk > 5", "milk \\> 5")]
    [InlineData("milk <2", "milk \\<2")]
    [InlineData("milk\tAND eggs", "milk and eggs")]
    public async Task Query_syntax_is_searched_as_plain_text(string typed, string sent)
    {
        var plugin = await PluginAnswering(HttpStatusCode.OK, CheeriosHits);

        await plugin.LookupAsync(typed);

        var query = System.Web.HttpUtility.ParseQueryString(_requests.Single().Query);
        query["q"].Should().Be(sent);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public async Task A_blank_search_sends_no_request(string typed)
    {
        var plugin = await PluginAnswering(HttpStatusCode.OK, CheeriosHits);

        var results = await plugin.LookupAsync(typed);

        results.Should().BeEmpty();
        _requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, "<html>busy</html>")]
    [InlineData(HttpStatusCode.OK, "<html>not json</html>")]
    public async Task A_failed_search_finds_nothing_rather_than_failing_the_lookup(HttpStatusCode status, string body)
    {
        var plugin = await PluginAnswering(status, body);

        var results = await plugin.LookupAsync("cheerios");

        results.Should().BeEmpty();
    }

    private async Task<OpenFoodFactsPlugin> PluginAnswering(HttpStatusCode status, string body)
    {
        var handler = new StubHandler(request =>
        {
            _requests.Add(request.RequestUri!);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        });
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler));

        var plugin = new OpenFoodFactsPlugin(
            factory.Object,
            Mock.Of<IServiceScopeFactory>(),
            new PlatformInfo(ServerPlatform.Cloud),
            NullLogger<OpenFoodFactsPlugin>.Instance);
        await plugin.InitAsync(null);
        return plugin;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }
}

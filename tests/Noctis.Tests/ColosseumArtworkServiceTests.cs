using System.Net;
using System.Text;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

public class ColosseumArtworkServiceTests
{
    private const string SampleHtml = """
    <html><body>
      <img src="//images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/fd673d8e/ColosseumLogoAnimation.gif?format=1500w" alt="Colosseum" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/33c1e1ca/Drake+-+Take+Care.gif" data-image-dimensions="550x550" alt="Drake - Take Care" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/576ce6ac/J-+Cole+-+2014+Forest+Hills+Drive.gif" data-image-dimensions="500x500" alt="J- Cole - 2014 Forest Hills Drive" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/580fb64b/Metro+Boomin+-+HEROES+AND+VILLAINS.gif" data-image-dimensions="550x550" alt="Metro Boomin - HEROES AND VILLAINS" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/02b9f12d/Killers+-+Direct+Hits.gif" data-image-dimensions="550x550" alt="Killers - Direct Hits" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/3110389c/Kendrick+Lamar+-+DAMN.gif" data-image-dimensions="550x550" alt="Kendrick Lamar - DAMN" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/605d4d55/The+Weeknd+-+Starboy.gif" data-image-dimensions="550x550" alt="The Weeknd - Starboy" />
      <img data-src="https://images.squarespace-cdn.com/content/v1/6104fb05ec045f064b9ea05c/42a31968/Travis+Scott+-+Birds+in+the+Trap+Sing+KcNight.gif" data-image-dimensions="550x550" alt="Travis Scott - Birds in the Trap Sing KcNight" />
    </body></html>
    """;

    [Fact]
    public void ParseCatalogHtml_ReadsAlbumsAndSkipsLogo()
    {
        var entries = ColosseumArtworkService.ParseCatalogHtml(SampleHtml);
        Assert.Equal(7, entries.Count);
        Assert.DoesNotContain(entries, e => e.GifUrl.Contains("ColosseumLogo", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(entries, e => e.Artist == "J. Cole" && e.Title == "2014 Forest Hills Drive" && e.Width == 500);
        Assert.Contains(entries, e => e.Artist == "The Killers" && e.Title == "Direct Hits");
        Assert.Contains(entries, e => e.Artist == "Travis Scott" && e.Title == "Birds in the Trap Sing McKnight");
    }

    [Theory]
    [InlineData("Take Care", "Drake", false, true)]
    [InlineData("Take Care (Deluxe)", "Drake", false, true)]
    [InlineData("2014 Forest Hills Drive", "J. Cole", false, true)]
    [InlineData("HEROES & VILLAINS", "Metro Boomin", false, true)]
    [InlineData("Direct Hits", "The Killers", false, true)]
    [InlineData("DAMN.", "Kendrick Lamar", false, true)]
    [InlineData("Starboy", "The Weeknd", false, true)]
    [InlineData("Birds in the Trap Sing McKnight", "Travis Scott", false, true)]
    [InlineData("After Hours", "The Weeknd", false, false)]
    [InlineData("Starboy The Weeknd", "", true, true)]
    [InlineData("colosseum", "", true, true)]
    public async Task FindMatchingAlbumsAsync_MatchesNormalizedTitlesAndArtists(
        string albumQuery, string artistQuery, bool typed, bool expectedHit)
    {
        var http = new HttpClient(new StubHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SampleHtml, Encoding.UTF8, "text/html") }));
        var svc = new ColosseumArtworkService(http);

        var matches = await svc.FindMatchingAlbumsAsync(albumQuery, artistQuery, typed);
        Assert.Equal(expectedHit, matches.Count > 0);
    }

    [Theory]
    [InlineData("https://images.squarespace-cdn.com/content/v1/abc/Starboy.gif", true)]
    [InlineData("https://evil.example/Starboy.gif", false)]
    [InlineData("https://images.squarespace-cdn.com/content/v1/abc/Starboy.jpg", false)]
    public void IsAllowedMediaUrl_ValidatesHostAndGif(string url, bool expected)
    {
        Assert.Equal(expected, ColosseumArtworkService.IsAllowedMediaUrl(url));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }
}

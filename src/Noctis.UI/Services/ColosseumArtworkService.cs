using System.Net;
using System.Text.RegularExpressions;

namespace Noctis.Services;

/// <summary>
/// Fetches bespoke animated GIF album covers from https://colosseum.co/animated-album-covers
/// with a bounded in-memory cache so browsing or searching does not re-fetch the page repeatedly.
/// </summary>
public sealed partial class ColosseumArtworkService
{
    public const string PageUrl = "https://colosseum.co/animated-album-covers";
    private const string HtmlUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/124.0.0.0 Safari/537.36";

    private static readonly TimeSpan CatalogTtl = TimeSpan.FromHours(12);

    private static readonly Regex ImgTagRegex = new(
        @"<img\b(?<attrs>[^>]*)>",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Singleline);

    private static readonly Regex AltAttrRegex = new(
        @"\balt\s*=\s*""(?<v>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DataSrcAttrRegex = new(
        @"\bdata-src\s*=\s*""(?<v>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex SrcAttrRegex = new(
        @"\bsrc\s*=\s*""(?<v>[^""]*)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex DimensionsAttrRegex = new(
        @"\bdata-image-dimensions\s*=\s*""(?<w>\d+)x(?<h>\d+)""",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IReadOnlyList<ColosseumCoverEntry>? _cached;
    private DateTime _cachedAtUtc;

    public ColosseumArtworkService(HttpClient http)
    {
        _http = http;
    }

    internal sealed record ColosseumCoverEntry(
        long Id,
        string Artist,
        string Title,
        string GifUrl,
        int Width,
        int Height);

    public static bool IsAllowedMediaUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return false;
        return (uri.Host.Equals("squarespace-cdn.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".squarespace-cdn.com", StringComparison.OrdinalIgnoreCase))
               && uri.AbsolutePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IReadOnlyList<(ITunesArtworkService.AnimatedArtworkAlbum Album, double Score)>> FindMatchingAlbumsAsync(
        string album,
        string artist,
        bool typed,
        CancellationToken ct = default)
    {
        var entries = await GetCatalogAsync(ct).ConfigureAwait(false);
        if (entries.Count == 0)
            return Array.Empty<(ITunesArtworkService.AnimatedArtworkAlbum, double)>();

        var matches = new List<(ITunesArtworkService.AnimatedArtworkAlbum Album, double Score)>();
        foreach (var entry in entries)
        {
            var score = ScoreMatch(entry, album, artist, typed);
            if (score <= 0)
                continue;

            var dim = Math.Max(entry.Width, entry.Height);
            var label = dim > 0 ? $"{dim}p GIF" : "GIF";
            var variant = new ITunesArtworkService.AnimatedArtworkVariant(
                label, entry.GifUrl, entry.Width, entry.Height, "gif", 0, IsHls: false);

            var resultAlbum = new ITunesArtworkService.AnimatedArtworkAlbum(
                entry.Id,
                entry.Title,
                entry.Artist,
                PageUrl,
                entry.GifUrl,
                entry.GifUrl,
                new[] { variant },
                variant,
                HasSquare: true,
                HasTall: false)
            {
                SourceLabel = "Colosseum",
            };

            matches.Add((resultAlbum, score));
        }

        return matches
            .OrderByDescending(m => m.Score)
            .ToList();
    }

    internal async Task<IReadOnlyList<ColosseumCoverEntry>> GetCatalogAsync(CancellationToken ct = default)
    {
        if (_cached is { Count: > 0 } cached && DateTime.UtcNow - _cachedAtUtc < CatalogTtl)
            return cached;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cached is { Count: > 0 } again && DateTime.UtcNow - _cachedAtUtc < CatalogTtl)
                return again;

            using var req = new HttpRequestMessage(HttpMethod.Get, PageUrl);
            req.Headers.UserAgent.ParseAdd(HtmlUserAgent);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"colosseum returned HTTP {(int)resp.StatusCode}");
                return _cached ?? Array.Empty<ColosseumCoverEntry>();
            }

            var html = await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct).ConfigureAwait(false);
            var parsed = ParseCatalogHtml(html);
            if (parsed.Count > 0)
            {
                _cached = parsed;
                _cachedAtUtc = DateTime.UtcNow;
                DebugLog.Write(ITunesArtworkService.LogSource, $"colosseum: loaded {parsed.Count} animated cover(s)");
            }
            return parsed;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"colosseum fetch failed: {ex.Message}");
            return _cached ?? Array.Empty<ColosseumCoverEntry>();
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static IReadOnlyList<ColosseumCoverEntry> ParseCatalogHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return Array.Empty<ColosseumCoverEntry>();

        var list = new List<ColosseumCoverEntry>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long nextId = -1_000_000;

        foreach (Match img in ImgTagRegex.Matches(html))
        {
            var attrs = img.Groups["attrs"].Value;
            var rawUrl = MatchGroup(DataSrcAttrRegex, attrs) ?? MatchGroup(SrcAttrRegex, attrs);
            if (string.IsNullOrWhiteSpace(rawUrl))
                continue;

            var url = WebUtility.HtmlDecode(rawUrl.Trim());
            if (url.StartsWith("//", StringComparison.Ordinal))
                url = "https:" + url;

            if (!IsAllowedMediaUrl(url) || url.Contains("ColosseumLogo", StringComparison.OrdinalIgnoreCase))
                continue;

            var alt = WebUtility.HtmlDecode(MatchGroup(AltAttrRegex, attrs) ?? string.Empty).Trim();
            if (alt.Equals("Colosseum", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!seenUrls.Add(url))
                continue;

            var (artist, title) = ParseArtistAndTitle(alt, url);
            if (artist.Length == 0 || title.Length == 0)
                continue;

            int width = 0, height = 0;
            var dimMatch = DimensionsAttrRegex.Match(attrs);
            if (dimMatch.Success)
            {
                int.TryParse(dimMatch.Groups["w"].Value, out width);
                int.TryParse(dimMatch.Groups["h"].Value, out height);
            }

            list.Add(new ColosseumCoverEntry(nextId--, artist, title, url, width, height));
        }

        return list;
    }

    private static (string Artist, string Title) ParseArtistAndTitle(string alt, string url)
    {
        if (TrySplitArtistAlbum(alt, out var artist, out var title))
            return (NormalizeDisplayArtist(artist), NormalizeDisplayTitle(title));

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var fileName = Uri.UnescapeDataString(Path.GetFileNameWithoutExtension(uri.AbsolutePath)).Replace('+', ' ').Trim();
            if (TrySplitArtistAlbum(fileName, out artist, out title))
                return (NormalizeDisplayArtist(artist), NormalizeDisplayTitle(title));
        }

        return (string.Empty, string.Empty);
    }

    private static bool TrySplitArtistAlbum(string? text, out string artist, out string title)
    {
        artist = string.Empty;
        title = string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        var sep = text.IndexOf(" - ", StringComparison.Ordinal);
        if (sep <= 0 || sep + 3 >= text.Length)
            return false;

        artist = text[..sep].Trim();
        title = text[(sep + 3)..].Trim();
        return artist.Length > 0 && title.Length > 0;
    }

    private static string NormalizeDisplayArtist(string artist)
    {
        if (artist.Equals("J- Cole", StringComparison.OrdinalIgnoreCase))
            return "J. Cole";
        if (artist.Equals("Killers", StringComparison.OrdinalIgnoreCase))
            return "The Killers";
        return artist;
    }

    private static string NormalizeDisplayTitle(string title)
        => title.Replace("KcNight", "McKnight", StringComparison.OrdinalIgnoreCase);

    internal static double ScoreMatch(ColosseumCoverEntry entry, string queryAlbum, string queryArtist, bool typed)
    {
        var qAlbum = FoldForCompare(queryAlbum);
        var qArtist = FoldForCompare(queryArtist);
        if (qAlbum.Length == 0 && qArtist.Length == 0)
            return 0;

        var eAlbum = FoldForCompare(entry.Title);
        var eArtist = FoldForCompare(entry.Artist);
        var eArtistNoThe = StripLeadingThe(eArtist);
        var qArtistNoThe = StripLeadingThe(qArtist);

        if (typed)
        {
            if (qAlbum == "colosseum")
                return 80;

            var exactTitle = eAlbum == qAlbum || AnimatedArtworkMatcher.TitleSimilarity(eAlbum, qAlbum) >= 0.88;
            var exactArtist = eArtist == qAlbum || eArtistNoThe == StripLeadingThe(qAlbum);
            var containsTitle = qAlbum.Length >= 4 && ($" {qAlbum} ".Contains($" {eAlbum} ", StringComparison.Ordinal) ||
                                                     AnimatedArtworkMatcher.TitleSimilarity(eAlbum, qAlbum) >= 0.72);
            var containsArtist = ($" {qAlbum} ".Contains($" {eArtist} ", StringComparison.Ordinal) ||
                                  (eArtistNoThe.Length >= 4 && $" {qAlbum} ".Contains($" {eArtistNoThe} ", StringComparison.Ordinal)));

            if (exactTitle && containsArtist)
                return 160;
            if (exactTitle)
                return 135;
            if (containsTitle && containsArtist)
                return 145;
            if (exactArtist)
                return 110;
            return 0;
        }

        if (qAlbum.Length == 0 || qArtist.Length == 0)
            return 0;

        var titleSim = AnimatedArtworkMatcher.TitleSimilarity(eAlbum, qAlbum);
        var artistMatch = eArtist == qArtist || eArtistNoThe == qArtistNoThe
                          || AnimatedArtworkMatcher.ArtistSimilarity(eArtistNoThe, qArtistNoThe) >= AnimatedArtworkMatcher.SameArtist;
        if (!artistMatch)
            return 0;

        if (eAlbum == qAlbum)
            return 140;
        if (titleSim >= AnimatedArtworkMatcher.SameTitle)
            return 125;
        return 0;
    }

    private static string FoldForCompare(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var folded = value.Replace("kcnight", "mcknight", StringComparison.OrdinalIgnoreCase);
        return AnimatedArtworkMatcher.BaseTitle(folded);
    }

    private static string StripLeadingThe(string text)
        => text.StartsWith("the ", StringComparison.Ordinal) ? text[4..].Trim() : text;

    private static string? MatchGroup(Regex regex, string input)
    {
        var m = regex.Match(input);
        return m.Success ? m.Groups["v"].Value : null;
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Noctis.Services;

/// <summary>
/// GitHub #277: the artist's releases as Deezer lists them, for the artist page's "Not in
/// Library" tab. Same shape as <see cref="SimilarArtistsService"/>: Deezer's keyless public API,
/// the account picked by exact folded name and most fans (or the one the user pinned with
/// Search Artist Info), then <c>/artist/{id}/albums</c>, at most <see cref="MaxPages"/> pages of
/// <see cref="PageSize"/>. The list is cached per artist under <c>artist_info/</c> for 30 days
/// (3 days for a miss); the small covers are downloaded only for the tiles the tab shows, into
/// <c>artwork/discography/</c>, which is kept under <see cref="MaxCoverFiles"/> files. Nothing
/// runs until the tab is opened. Never throws (but for cancellation): a network failure with no
/// list cached is <see cref="ArtistDiscography.Failed"/>.
/// </summary>
public sealed class ArtistDiscographyService
{
    private const string DeezerSearchUrl = "https://api.deezer.com/search/artist";
    private const string DeezerArtistUrl = "https://api.deezer.com/artist/";
    private const string ItunesSearchUrl = "https://itunes.apple.com/search";
    private const string ItunesLookupUrl = "https://itunes.apple.com/lookup";
    internal const int PageSize = 100;
    internal const int MaxPages = 3;
    internal const int MaxReleases = PageSize * MaxPages;
    private const long MaxCoverBytes = 2 * 1024 * 1024;
    /// <summary>About 20 KB each at 250 px: the folder stays near 30 MB at most.</summary>
    internal const int MaxCoverFiles = 1500;
    private const int CoversAtOnce = 3;
    private static readonly TimeSpan HitTtl = TimeSpan.FromDays(30);
    private static readonly TimeSpan MissTtl = TimeSpan.FromDays(3);
    private const int RequestPacingMs = 120;

    private readonly HttpClient _http;
    private readonly string _cacheDir;
    private readonly string _coverDir;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _coverGate = new(CoversAtOnce, CoversAtOnce);
    private int _coversWritten;

    public ArtistDiscographyService(HttpClient http, IPersistenceService persistence)
    {
        _http = http;
        _cacheDir = Path.Combine(persistence.DataDirectory, "artist_info");
        _coverDir = Path.Combine(persistence.DataDirectory, "artwork", "discography");
    }

    /// <summary>Bumped when the way the account is picked or the list is read changes, so lists
    /// cached by older logic are fetched again.</summary>
    internal const int PickerVersion = 2;

    /// <summary>True for a name the tab is offered for: not empty, not a stand-in for "no artist"
    /// or "many artists" (Deezer would answer with a stranger's catalogue).</summary>
    public static bool IsLookupName(string? artistName)
    {
        var name = artistName?.Trim() ?? string.Empty;
        if (name.Length == 0) return false;
        return !(name.Equals("Unknown Artist", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("Various Artists", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("Various", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("VA", StringComparison.OrdinalIgnoreCase)
                 || name.Equals("Unknown", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The artist's releases, Deezer's order. <paramref name="pinnedDeezerId"/> is the
    /// account the user picked with Search Artist Info: asked for directly, and a list cached for
    /// another account is fetched again.</summary>
    public async Task<ArtistDiscography> GetAsync(Guid artistId, string artistName, long? pinnedDeezerId = null, CancellationToken ct = default)
    {
        if (!IsLookupName(artistName)) return new ArtistDiscography(Array.Empty<DiscographyRelease>(), false);

        var path = CachePath(artistId);
        var cached = ReadCache(path);
        var sameAccount = cached != null && cached.PinnedDeezerId == pinnedDeezerId;
        if (cached != null && sameAccount && !IsStale(cached))
            return new ArtistDiscography(cached.Releases, false);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var releases = await FetchAsync(artistName, pinnedDeezerId, ct).ConfigureAwait(false);
            WriteCache(path, new ArtistDiscographyCache
            {
                Releases = releases, FetchedAtUtc = DateTime.UtcNow, Picker = PickerVersion, PinnedDeezerId = pinnedDeezerId,
            });
            return new ArtistDiscography(releases, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.Discography", ex.Message);
            // Offline: a stale list for the same account beats nothing; another account's never.
            return sameAccount
                ? new ArtistDiscography(cached!.Releases, false)
                : new ArtistDiscography(Array.Empty<DiscographyRelease>(), true);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal string CachePath(Guid artistId) => Path.Combine(_cacheDir, $"{artistId}.discography.json");

    private static bool IsStale(ArtistDiscographyCache c)
        => c.Picker != PickerVersion
           || DateTime.UtcNow - c.FetchedAtUtc > (c.Releases.Count > 0 ? HitTtl : MissTtl);

    private static ArtistDiscographyCache? ReadCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return JsonSerializer.Deserialize<ArtistDiscographyCache>(File.ReadAllText(path));
        }
        catch { return null; }
    }

    private static void WriteCache(string path, ArtistDiscographyCache entry)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry));
            File.Move(tmp, path, overwrite: true);
        }
        catch { }
    }

    /// <summary>Deezer first (pinned or searched), falling back to Apple's iTunes Search/Lookup
    /// API when Deezer returns an empty discography or errors out. Throws only when no usable
    /// answer could be obtained from either source.</summary>
    private async Task<List<DiscographyRelease>> FetchAsync(string artistName, long? pinnedDeezerId, CancellationToken ct)
    {
        Exception? deezerError = null;
        try
        {
            var deezerReleases = await FetchFromDeezerAsync(artistName, pinnedDeezerId, ct).ConfigureAwait(false);
            if (deezerReleases.Count > 0)
                return deezerReleases;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            deezerError = ex;
        }

        try
        {
            var itunesReleases = await FetchFromItunesAsync(artistName, ct).ConfigureAwait(false);
            if (itunesReleases.Count > 0)
                return itunesReleases;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch when (deezerError != null)
        {
            throw deezerError;
        }

        if (deezerError != null)
            throw deezerError;

        return new List<DiscographyRelease>();
    }

    private async Task<List<DiscographyRelease>> FetchFromDeezerAsync(string artistName, long? pinnedDeezerId, CancellationToken ct)
    {
        long deezerId;
        if (pinnedDeezerId is > 0)
        {
            deezerId = pinnedDeezerId.Value;
        }
        else
        {
            var searchJson = await GetTextAsync(
                $"{DeezerSearchUrl}?q={Uri.EscapeDataString(artistName.Trim())}&limit=10", ct).ConfigureAwait(false);
            using (var doc = JsonDocument.Parse(searchJson))
            {
                ThrowIfDeezerError(doc.RootElement);
                deezerId = SimilarArtistsService.PickBestMatch(doc.RootElement, artistName);
            }
            if (deezerId <= 0) return new List<DiscographyRelease>();
            await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
        }

        var releases = new List<DiscographyRelease>();
        for (var page = 0; page < MaxPages; page++)
        {
            if (page > 0) await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
            // The next page's address is built here, never taken from the answer's "next".
            var json = await GetTextAsync($"{DeezerArtistUrl}{deezerId}/albums?limit={PageSize}&index={page * PageSize}", ct).ConfigureAwait(false);
            bool more;
            using (var doc = JsonDocument.Parse(json))
            {
                ThrowIfDeezerError(doc.RootElement);
                var parsed = ParseAlbums(doc.RootElement);
                releases.AddRange(parsed);
                more = parsed.Count > 0 && doc.RootElement.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String;
            }
            if (!more || releases.Count >= MaxReleases) break;
        }
        return releases.Count > MaxReleases ? releases.GetRange(0, MaxReleases) : releases;
    }

    private async Task<List<DiscographyRelease>> FetchFromItunesAsync(string artistName, CancellationToken ct)
    {
        var searchJson = await GetTextAsync(
            $"{ItunesSearchUrl}?term={Uri.EscapeDataString(artistName.Trim())}&media=music&entity=musicArtist&limit=10&country=us", ct).ConfigureAwait(false);
        long itunesArtistId;
        using (var doc = JsonDocument.Parse(searchJson))
            itunesArtistId = ParseItunesArtistId(doc.RootElement, artistName);
        if (itunesArtistId <= 0) return new List<DiscographyRelease>();

        await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
        var lookupJson = await GetTextAsync(
            $"{ItunesLookupUrl}?id={itunesArtistId}&entity=album&limit=200&sort=recent&country=us", ct).ConfigureAwait(false);
        using var lookupDoc = JsonDocument.Parse(lookupJson);
        return ParseItunesAlbums(lookupDoc.RootElement, artistName);
    }

    private async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        HttpSafety.EnsureSuccess(resp);
        return await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct).ConfigureAwait(false);
    }

    /// <summary>Deezer answers a quota or server problem with 200 and an "error" object.</summary>
    internal static void ThrowIfDeezerError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("error", out var error))
            throw new HttpRequestException("Deezer error: " + (error.TryGetProperty("message", out var m) ? m.GetString() : "unknown"));
    }

    // ── Covers ──

    /// <summary>Where a release's cover is kept (whether or not it is there yet).</summary>
    internal string CoverPath(DiscographyRelease release) => Path.Combine(_coverDir, $"{release.DeezerId}.jpg");

    /// <summary>The cover already on disk, or null.</summary>
    public string? CachedCover(DiscographyRelease release)
    {
        if (release.DeezerId <= 0) return null;
        var path = CoverPath(release);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The release's small cover on disk, downloaded when missing (a few at a time,
    /// bounded size, checked to be a picture); null without one. Never throws but for
    /// cancellation.</summary>
    public async Task<string?> GetCoverAsync(DiscographyRelease release, CancellationToken ct = default)
    {
        if (CachedCover(release) is { } cached) return cached;
        if (!IsCoverUrl(release.CoverUrl)) return null;
        await _coverGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (CachedCover(release) is { } again) return again;
            using var resp = await _http.GetAsync(release.CoverUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await HttpSafety.ReadBytesBoundedAsync(resp.Content, MaxCoverBytes, ct).ConfigureAwait(false);
            if (bytes.Length == 0 || !HttpSafety.LooksLikeImage(bytes)) return null;
            Directory.CreateDirectory(_coverDir);
            var path = CoverPath(release);
            var tmp = path + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            if (Interlocked.Increment(ref _coversWritten) % 50 == 1) PruneCovers(_coverDir, MaxCoverFiles, keep: path);
            return path;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.DiscographyCover", ex.Message);
            return null;
        }
        finally
        {
            _coverGate.Release();
        }
    }

    /// <summary>Deezer or Apple/iTunes picture servers, over https.</summary>
    internal static bool IsCoverUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && (uri.Host.Equals("dzcdn.net", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".dzcdn.net", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("mzstatic.com", StringComparison.OrdinalIgnoreCase)
               || uri.Host.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase));

    /// <summary>Keeps the folder at <paramref name="max"/> files: the ones written longest ago go
    /// first (never <paramref name="keep"/>). Returns how many were deleted.</summary>
    internal static int PruneCovers(string dir, int max, string? keep = null)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            var files = new DirectoryInfo(dir).GetFiles("*.jpg");
            if (files.Length <= max) return 0;
            var deleted = 0;
            foreach (var f in files.OrderBy(f => f.LastWriteTimeUtc).Take(files.Length - max))
            {
                if (keep != null && string.Equals(f.FullName, Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;
                try { f.Delete(); deleted++; } catch { }
            }
            return deleted;
        }
        catch { return 0; }
    }

    // ── Parser (pure, internal for tests) ──

    /// <summary>One page of <c>/artist/{id}/albums</c>: id, title, kind, date, small cover.
    /// Entries without an id or a title are skipped.</summary>
    internal static List<DiscographyRelease> ParseAlbums(JsonElement root)
    {
        var list = new List<DiscographyRelease>();
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var id = item.TryGetProperty("id", out var idNode) && idNode.ValueKind == JsonValueKind.Number && idNode.TryGetInt64(out var v) ? v : 0;
            var title = ReadString(item, "title").Trim();
            if (id <= 0 || title.Length == 0) continue;
            var kind = ReadString(item, "record_type").Trim().ToLowerInvariant();
            var date = ReadString(item, "release_date").Trim();
            // "0000-00-00" (unknown) and anything not starting with a year is no date.
            if (date.Length < 4 || !int.TryParse(date.AsSpan(0, 4), out var year) || year < 1000) date = string.Empty;
            var cover = ReadString(item, "cover_medium");
            if (cover.Contains("/cover//", StringComparison.Ordinal)) cover = string.Empty; // no picture
            list.Add(new DiscographyRelease
            {
                DeezerId = id,
                Title = title,
                Kind = kind is "album" or "single" or "ep" or "compile" ? kind : "album",
                ReleaseDate = date,
                CoverUrl = cover,
                Explicit = item.TryGetProperty("explicit_lyrics", out var e) && e.ValueKind == JsonValueKind.True,
            });
        }
        return list;
    }

    internal static long ParseItunesArtistId(JsonElement root, string artistName)
    {
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return 0;
        var wanted = FoldArtist(artistName);
        if (wanted.Length == 0) return 0;

        long fallbackId = 0;
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(ReadString(item, "wrapperType"), "artist", StringComparison.OrdinalIgnoreCase)) continue;
            var id = item.TryGetProperty("artistId", out var idNode) && idNode.ValueKind == JsonValueKind.Number && idNode.TryGetInt64(out var v) ? v : 0;
            if (id <= 0) continue;
            var name = FoldArtist(ReadString(item, "artistName"));
            if (string.Equals(name, wanted, StringComparison.Ordinal))
                return id;
            if (fallbackId == 0 && (name.Replace("the ", "", StringComparison.Ordinal).Trim() == wanted.Replace("the ", "", StringComparison.Ordinal).Trim()))
                fallbackId = id;
        }
        return fallbackId;
    }

    internal static List<DiscographyRelease> ParseItunesAlbums(JsonElement root, string artistName)
    {
        var list = new List<DiscographyRelease>();
        if (!root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return list;

        var wanted = FoldArtist(artistName);
        foreach (var item in results.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(ReadString(item, "wrapperType"), "collection", StringComparison.OrdinalIgnoreCase)) continue;
            var id = item.TryGetProperty("collectionId", out var idNode) && idNode.ValueKind == JsonValueKind.Number && idNode.TryGetInt64(out var v) ? v : 0;
            var title = ReadString(item, "collectionName").Trim();
            var credit = ReadString(item, "artistName").Trim();
            if (id <= 0 || title.Length == 0 || !IsMatchingReleaseArtist(credit, wanted)) continue;

            var trackCount = item.TryGetProperty("trackCount", out var tcNode) && tcNode.ValueKind == JsonValueKind.Number && tcNode.TryGetInt32(out var tc) ? tc : 0;
            var collType = ReadString(item, "collectionType");
            string kind;
            if (title.EndsWith(" - EP", StringComparison.OrdinalIgnoreCase))
            {
                kind = "ep";
                title = title[..^5].TrimEnd();
            }
            else if (title.EndsWith(" - Single", StringComparison.OrdinalIgnoreCase))
            {
                kind = "single";
                title = title[..^9].TrimEnd();
            }
            else if (collType.Contains("Compilation", StringComparison.OrdinalIgnoreCase))
            {
                kind = "compile";
            }
            else if (trackCount is > 0 and <= 3)
            {
                kind = "single";
            }
            else
            {
                kind = "album";
            }

            var rawDate = ReadString(item, "releaseDate").Trim();
            var date = rawDate.Length >= 10 && int.TryParse(rawDate.AsSpan(0, 4), out var y) && y >= 1000
                ? rawDate[..10]
                : string.Empty;
            var cover = ReadString(item, "artworkUrl100").Trim();
            if (cover.Length > 0)
                cover = System.Text.RegularExpressions.Regex.Replace(cover, @"\d+x\d+bb\.(jpg|png|jpeg)$", "250x250bb.$1",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var isExplicit = string.Equals(ReadString(item, "collectionExplicitness"), "explicit", StringComparison.OrdinalIgnoreCase);

            list.Add(new DiscographyRelease
            {
                DeezerId = id,
                Title = title,
                Kind = kind,
                ReleaseDate = date,
                CoverUrl = cover,
                Explicit = isExplicit,
            });
        }
        // Put explicit releases first on ties so DiscographyMatcher keeps the explicit edition badge.
        return list.OrderByDescending(r => r.Explicit).ToList();
    }

    private static string FoldArtist(string value)
        => DeezerArtistPhotos.FoldDiacritics(value).Trim().ToLowerInvariant();

    private static bool IsMatchingReleaseArtist(string credit, string wantedFolded)
    {
        if (wantedFolded.Length == 0) return false;
        var folded = FoldArtist(credit);
        if (folded == wantedFolded) return true;
        var parts = folded.Split(new[] { " & ", ", ", " x ", " feat. ", " ft. ", " + ", " / " },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;
        return parts[0] == wantedFolded || (parts.Length <= 2 && parts.Contains(wantedFolded, StringComparer.Ordinal));
    }

    private static string ReadString(JsonElement item, string property)
        => item.TryGetProperty(property, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString() ?? string.Empty : string.Empty;
}

/// <summary>The artist's releases on Deezer; <see cref="Failed"/> when they could not be loaded
/// (offline, nothing cached).</summary>
public sealed record ArtistDiscography(IReadOnlyList<DiscographyRelease> Releases, bool Failed);

/// <summary>One release on Deezer (cached; round-trips through System.Text.Json).</summary>
public sealed class DiscographyRelease
{
    public long DeezerId { get; set; }
    public string Title { get; set; } = "";
    /// <summary>Deezer's record_type: "album", "single", "ep" or "compile".</summary>
    public string Kind { get; set; } = "album";
    /// <summary>"yyyy-MM-dd" (sometimes shorter), or empty when unknown.</summary>
    public string ReleaseDate { get; set; } = "";
    /// <summary>The 250 px cover on Deezer's picture servers, or empty.</summary>
    public string CoverUrl { get; set; } = "";
    public bool Explicit { get; set; }

    /// <summary>The year of <see cref="ReleaseDate"/>, 0 when unknown.</summary>
    public int Year => ReleaseDate.Length >= 4 && int.TryParse(ReleaseDate.AsSpan(0, 4), out var y) ? y : 0;

    /// <summary>Singles and EPs go in their own group.</summary>
    public bool IsSingleOrEp => Kind is "single" or "ep";
}

public sealed class ArtistDiscographyCache
{
    public List<DiscographyRelease> Releases { get; set; } = new();
    public DateTime FetchedAtUtc { get; set; }
    /// <summary>Logic that chose the account and read the list (absent in older files = 0 = stale).</summary>
    public int Picker { get; set; }
    /// <summary>The Deezer account the user picked when this list was fetched; null when it came
    /// from the name search.</summary>
    public long? PinnedDeezerId { get; set; }
}

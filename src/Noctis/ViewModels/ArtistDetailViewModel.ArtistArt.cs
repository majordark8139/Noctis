using System.ComponentModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// The artist page's options of Settings › Artwork (Discord 12-15):
/// <list type="bullet">
/// <item><b>Artist Logos</b> (Halil, Duckyvictus): the lettering in place of the name from the
/// main source, else the fallback (Apple Music, fanart.tv, TheAudioDB), and the wide header
/// image from the keyed services where Apple Music has none. Apple Music and no fallback by
/// default.</item>
/// <item><b>Artist Picture</b> (Duckyvictus): the picture across the header instead of the
/// circle, only where there is no wide image and only when it is big enough not to blur.</item>
/// <item><b>Artist Page Colour</b> (Duckyvictus): the page takes on a little of the picture's
/// colour, as Apple Music's does, never so much that the theme's text stops reading.</item>
/// </list>
/// Only the page on screen asks anything.
/// </summary>
public partial class ArtistDetailViewModel
{
    /// <summary>The shared fanart.tv / TheAudioDB lookup; tests swap it out.</summary>
    internal Func<ArtistArtService?> ArtistArtServiceProvider { get; set; } = () => MetadataHelper.ArtistArt;

    /// <summary>The logo may be drawn in another ink where its own does not read (Apple Music's
    /// and flat single-colour fanart.tv ones). TheAudioDB's terms ask for logos "as is".</summary>
    private bool _artistLogoMayRecolour = true;

    /// <summary>True for user-picked custom logos and multi-colour / outlined fanart.tv logos:
    /// draw them exactly as-is and never flatten them into a single-colour silhouette.</summary>
    private bool _artistLogoKeepOriginal;

    /// <summary>Where the logo and the third-party wide image came from ("From fanart.tv"), for
    /// their tooltip; null for Apple Music's own.</summary>
    [ObservableProperty] private string? _heroArtCredit;

    private string? _logoCredit, _wideCredit;

    private void UpdateHeroArtCredit()
    {
        var names = new[] { _logoCredit, _wideCredit }.Where(n => n != null).Distinct().ToList();
        HeroArtCredit = names.Count == 0 ? null : Loc.T("ArtistDetail.ArtFrom", string.Join(", ", names));
    }

    private static string ServiceName(ArtistArtProvider provider) => provider == ArtistArtProvider.Fanart ? "fanart.tv" : "TheAudioDB";

    private static ArtistArtProvider? ProviderOf(string source) => source switch
    {
        ArtistArtSources.Fanart => ArtistArtProvider.Fanart,
        ArtistArtSources.TheAudioDb => ArtistArtProvider.TheAudioDb,
        _ => null,
    };

    /// <summary>The sources asked for this page, in order (Settings; Apple Music without settings).</summary>
    internal IReadOnlyList<string> ArtistArtOrder()
        => ArtistArtSources.Order(_settings?.ArtistLogoSource ?? ArtistArtSources.DefaultMain,
            _settings?.ArtistLogoFallback ?? ArtistArtSources.DefaultFallback);

    // ── The logo ──

    /// <summary>Whether the user has pinned a custom logo file for this artist.</summary>
    [ObservableProperty] private bool _hasCustomArtistLogo;

    /// <summary>Adaptive logo height ceiling: wide wordmarks stay sleek (64px) while square or tall
    /// emblems (e.g. Joji, J. Cole) grow up to 128px so they carry matching visual weight.</summary>
    [ObservableProperty] private double _artistLogoMaxHeight = 64;

    /// <summary>
    /// Shows the logo: a user-picked custom logo first (never overwritten by online sources),
    /// else Apple Music's cached one at once when it is the first source, else each source in
    /// order once <paramref name="after"/> (the video lookup, which records Apple's page) is done;
    /// the first that has one wins. Apple Music's needs the artist matched: the header lookup does
    /// that when no video lookup ran. No page is read again for it.
    /// </summary>
    private void StartArtistLogo(Task after)
    {
        _artistLogoCts?.Cancel();
        _artistLogoCts = null;
        var service = ArtistArtServiceProvider();
        if (ArtistName.Length > 0 && service?.CustomLogo(ArtistName) is { } customPath)
        {
            HasCustomArtistLogo = true;
            var customCts = new CancellationTokenSource();
            _artistLogoCts = customCts;
            ArtistLogoTask = ShowCustomLogoAsync(customPath, customCts.Token);
            return;
        }
        HasCustomArtistLogo = false;
        // Only the sources that can be asked here (no Apple fetcher or art service: nothing).
        var fetcher = ArtistVideoFetcherProvider();
        var order = ArtistArtOrder().Where(s => s == ArtistArtSources.Apple ? fetcher != null : service != null).ToList();
        if (ArtistName.Length == 0 || order.Count == 0)
        {
            ShowLogo(null);
            ArtistLogoTask = Task.CompletedTask;
            return;
        }
        var cts = new CancellationTokenSource();
        _artistLogoCts = cts;
        if (order[0] == ArtistArtSources.Apple && fetcher!.CachedLogo(Artist.Id) is { } cached)
        {
            ShowLogo(new ShownLogo(cached.Path, cached.Color, true, null, MaxHeight: LogoMaxHeight(cached.Path)));
            ArtistLogoTask = Task.CompletedTask;
            return;
        }
        ArtistLogoTask = FetchArtistLogoAsync(order, after, cts.Token);
    }

    private async Task ShowCustomLogoAsync(string path, CancellationToken ct)
    {
        try
        {
            var (trimmed, ink, maxHeight) = await Task.Run(() => (TrimLogoFileInPlace(path), LogoInk(path), LogoMaxHeight(path)), ct);
            if (ct.IsCancellationRequested) return;
            ShowLogo(new ShownLogo(path, ink, false, null, Invalidate: trimmed, MaxHeight: maxHeight, KeepOriginal: true), invalidate: trimmed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Loading custom artist logo failed: {ex.Message}");
        }
    }

    /// <summary>Saves a user-picked image file as this artist's permanent custom logo.</summary>
    public async Task ChangeLogoAsync(byte[] imageData)
    {
        if (imageData.Length == 0 || ArtistName.Length == 0) return;
        if (ArtistArtServiceProvider() is not { } service) return;
        var pngBytes = await Task.Run(() => ToPngBytes(imageData));
        if (pngBytes == null) return;
        var path = await service.SetCustomLogoAsync(ArtistName, pngBytes);
        if (string.IsNullOrEmpty(path)) return;
        _artistLogoCts?.Cancel();
        _artistLogoCts = null;
        var (ink, maxHeight) = await Task.Run(() => (LogoInk(path), LogoMaxHeight(path)));
        HasCustomArtistLogo = true;
        ShowLogo(new ShownLogo(path, ink, false, null, MaxHeight: maxHeight, KeepOriginal: true), invalidate: true);
    }

    /// <summary>Removes the user-picked custom logo and lets the automatic sources take over again.</summary>
    public void RemoveCustomLogo()
    {
        if (ArtistArtServiceProvider() is not { } service || ArtistName.Length == 0) return;
        service.RemoveCustomLogo(ArtistName);
        HasCustomArtistLogo = false;
        if (!string.IsNullOrEmpty(ArtistLogoPath)) ArtworkCache.Invalidate(ArtistLogoPath);
        ArtistLogoPath = null;
        StartArtistLogo(HasArtistVideo ? Task.CompletedTask : ArtistVideoTask);
    }

    /// <summary>Validates an image file, trims empty transparent margins, and saves as PNG.</summary>
    internal static byte[]? ToPngBytes(byte[] data)
    {
        if (data.Length == 0) return null;
        try
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(data);
            if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0) return null;
            using var trimmed = TrimTransparentBitmap(bitmap);
            if (trimmed == null && ArtistLogoService.IsPng(data)) return data;
            var target = trimmed ?? bitmap;
            using var encoded = target.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Preparing custom artist logo failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Trims transparent padding around a downloaded logo PNG (fanart.tv pads to 800×310);
    /// returns null when already tight or invalid so the original bytes stay untouched.</summary>
    internal static byte[]? TrimTransparentMargins(byte[] data)
    {
        if (data.Length == 0) return null;
        try
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(data);
            if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0) return null;
            using var trimmed = TrimTransparentBitmap(bitmap);
            if (trimmed == null) return null;
            using var encoded = trimmed.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
            return encoded?.ToArray();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Trimming artist logo failed: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Trims transparent margins from an already-cached logo PNG on disk. Returns true if replaced.</summary>
    internal static bool TrimLogoFileInPlace(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var original = File.ReadAllBytes(path);
            if (TrimTransparentMargins(original) is not { } trimmed || trimmed.Length == 0) return false;
            var tmp = path + ".trim.tmp";
            File.WriteAllBytes(tmp, trimmed);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Returns a tightly cropped copy excluding transparent border pixels (alpha &lt; 16),
    /// or null when already tight or fully transparent.</summary>
    private static SkiaSharp.SKBitmap? TrimTransparentBitmap(SkiaSharp.SKBitmap bitmap)
    {
        var w = bitmap.Width;
        var h = bitmap.Height;
        if (w <= 1 || h <= 1) return null;

        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha < 16) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        }
        if (maxX < minX || maxY < minY) return null;
        if (minX == 0 && minY == 0 && maxX == w - 1 && maxY == h - 1) return null;

        var cropW = maxX - minX + 1;
        var cropH = maxY - minY + 1;
        var info = new SkiaSharp.SKImageInfo(cropW, cropH, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
        var cropped = new SkiaSharp.SKBitmap(info);
        using (var canvas = new SkiaSharp.SKCanvas(cropped))
        {
            canvas.Clear(SkiaSharp.SKColors.Transparent);
            canvas.DrawBitmap(bitmap,
                new SkiaSharp.SKRect(minX, minY, maxX + 1, maxY + 1),
                new SkiaSharp.SKRect(0, 0, cropW, cropH));
        }
        return cropped;
    }

    /// <summary>A logo on screen: the file, its ink ("rrggbb"), whether it may be drawn in
    /// another ink, the service it came from (null for Apple Music), whether the cache entry
    /// should be dropped first (e.g. replaced or trimmed in place), its height cap, and whether
    /// its original colours/outline must never be flattened into a single-colour silhouette.</summary>
    private sealed record ShownLogo(string Path, string? Color, bool MayRecolour, string? Credit,
        bool Invalidate = false, double MaxHeight = 64, bool KeepOriginal = false);

    private void ShowLogo(ShownLogo? logo, bool invalidate = false)
    {
        if (invalidate)
        {
            if (!string.IsNullOrEmpty(ArtistLogoPath)) ArtworkCache.Invalidate(ArtistLogoPath);
            if (!string.IsNullOrEmpty(logo?.Path)) ArtworkCache.Invalidate(logo.Path);
            ArtistLogoPath = null;
        }
        _artistLogoMayRecolour = logo?.MayRecolour ?? true;
        _artistLogoKeepOriginal = logo?.KeepOriginal ?? false;
        _logoCredit = logo?.Credit;
        ArtistLogoMaxHeight = logo?.MaxHeight ?? 64;
        ArtistLogoColor = logo?.Color;
        ArtistLogoPath = logo?.Path;
        OnPropertyChanged(nameof(HasArtistLogo));
        OnPropertyChanged(nameof(ArtistLogoTint));
        UpdateHeroArtCredit();
    }

    internal static double LogoMaxHeight(int width, int height)
    {
        if (width <= 0 || height <= 0) return 64;
        var aspect = (double)width / height;
        if (aspect >= 2.8) return 64;
        if (aspect <= 1.2) return 128;
        return Math.Round(64 + (2.8 - aspect) / (2.8 - 1.2) * 64);
    }

    internal static double LogoMaxHeight(string path) =>
        PixelSize(path) is { } px ? LogoMaxHeight(px.Width, px.Height) : 64;

    private async Task FetchArtistLogoAsync(IReadOnlyList<string> order, Task after, CancellationToken ct)
    {
        try
        {
            try { await after; } catch { /* the video's own handling */ }
            foreach (var source in order)
            {
                if (ct.IsCancellationRequested) return;
                var logo = source == ArtistArtSources.Apple
                    ? await AppleLogoAsync(ct)
                    : ProviderOf(source) is { } provider ? await ThirdPartyLogoAsync(provider, ct) : null;
                if (ct.IsCancellationRequested) return;
                if (logo != null)
                {
                    ShowLogo(logo, invalidate: logo.Invalidate);
                    return;
                }
            }
            ShowLogo(null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist logo: artist page: {ex.Message}");
        }
    }

    private async Task<ShownLogo?> AppleLogoAsync(CancellationToken ct)
    {
        if (ArtistVideoFetcherProvider() is not { } fetcher) return null;
        if (!fetcher.IsMatched(Artist.Id))
        {
            // Not matched by a video lookup: the header lookup (started with the page) matches
            // the artist and reads the page.
            await Task.Yield();
            try { await AppleHeaderTask; } catch { /* its own handling */ }
            if (ct.IsCancellationRequested || !fetcher.IsMatched(Artist.Id)) return null;
        }
        var id = Artist.Id;
        var logo = await Task.Run(() => fetcher.FetchLogoAsync(id, ct), ct);
        if (logo == null) return null;
        var maxHeight = await Task.Run(() => LogoMaxHeight(logo.Path), ct);
        return new ShownLogo(logo.Path, logo.Color, true, null, MaxHeight: maxHeight);
    }

    private async Task<ShownLogo?> ThirdPartyLogoAsync(ArtistArtProvider provider, CancellationToken ct)
    {
        var art = await ThirdPartyArtAsync(provider, ct);
        if (art?.LogoPath is not { } path) return null;
        var (trimmed, analysis, maxHeight) = await Task.Run(() => (TrimLogoFileInPlace(path), AnalyzeLogo(path), LogoMaxHeight(path)), ct);
        return new ShownLogo(path, analysis.Ink, provider != ArtistArtProvider.TheAudioDb, ServiceName(provider),
            Invalidate: trimmed, MaxHeight: maxHeight, KeepOriginal: analysis.KeepOriginal);
    }

    /// <summary>The service's art for this artist: the cache, else a lookup (by the MusicBrainz id
    /// the user picked, the songs' tags, or cached artist info, else by name). Off the UI thread.</summary>
    private async Task<ArtistArt?> ThirdPartyArtAsync(ArtistArtProvider provider, CancellationToken ct)
    {
        if (ArtistArtServiceProvider() is not { } service) return null;
        var name = ArtistName;
        var artistId = Artist.Id;
        var info = _info;
        var songs = _allSongs.ToList();
        return await Task.Run(async () =>
        {
            string? mbid = null;
            if (!service.IsAnswered(provider, name) && service.IsEnabled(provider))
                mbid = info?.GetPinnedMusicBrainzId(artistId)
                    ?? ArtistTagIds.MusicBrainzArtistId(songs, name)
                    ?? (info?.TryGetCached(artistId) is { MusicBrainzId.Length: > 0 } cachedInfo
                        && ArtistLogoService.NameKey(cachedInfo.Name) == ArtistLogoService.NameKey(name)
                        ? cachedInfo.MusicBrainzId : null);
            return await service.GetAsync(provider, name, mbid, ct);
        }, ct);
    }

    /// <summary>A logo's ink: the mean colour of its pixels at least a quarter opaque, weighted
    /// by their opacity, as "rrggbb"; null when it cannot be read or has no ink.</summary>
    internal static string? LogoInk(string path) => AnalyzeLogo(path).Ink;

    /// <summary>Reads a logo's mean ink colour and whether it is multi-colour or two-tone/outlined
    /// (e.g. black lettering with a white outline or coloured accents) so auto-tint never flattens
    /// it into a solid white/black silhouette.</summary>
    internal static (string? Ink, bool KeepOriginal) AnalyzeLogo(string path)
    {
        try
        {
            using var bitmap = SkiaSharp.SKBitmap.Decode(path);
            if (bitmap == null || bitmap.Width == 0 || bitmap.Height == 0) return (null, false);
            double r = 0, g = 0, b = 0, w = 0;
            int total = 0, bright = 0, dark = 0, colored = 0;
            var step = Math.Max(1, (int)Math.Sqrt((double)bitmap.Width * bitmap.Height / 40000));
            for (var y = 0; y < bitmap.Height; y += step)
                for (var x = 0; x < bitmap.Width; x += step)
                {
                    var c = bitmap.GetPixel(x, y);
                    if (c.Alpha < 64) continue;
                    total++;
                    var lum = 0.2126 * c.Red + 0.7152 * c.Green + 0.0722 * c.Blue;
                    if (lum >= 200) bright++;
                    else if (lum <= 60) dark++;
                    var maxC = Math.Max(c.Red, Math.Max(c.Green, c.Blue));
                    var minC = Math.Min(c.Red, Math.Min(c.Green, c.Blue));
                    if (maxC - minC >= 40) colored++;
                    var a = c.Alpha / 255.0;
                    r += c.Red * a; g += c.Green * a; b += c.Blue * a; w += a;
                }
            if (w <= 0 || total == 0) return (null, false);
            var ink = $"{(int)Math.Round(r / w):x2}{(int)Math.Round(g / w):x2}{(int)Math.Round(b / w):x2}";
            var keepOriginal = (double)colored / total >= 0.02
                || ((double)bright / total >= 0.05 && (double)dark / total >= 0.05);
            return (ink, keepOriginal);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Reading a logo's colour failed: {ex.GetType().Name}");
            return (null, false);
        }
    }

    // ── The wide image from another service, and the picture across the header ──

    /// <summary>The wide image from fanart.tv / TheAudioDB (a source in Settings), shown where
    /// Apple Music has none and the picture is not one the user picked.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeroBandPath), nameof(HasHeroBand), nameof(HeroBandAspect), nameof(IsHeroBandPicture))]
    private string? _externalWidePath;

    private double _externalWideAspect = 16.0 / 9;

    /// <summary>The fetch of the other services' wide image, for tests.</summary>
    internal Task ArtistArtTask { get; private set; } = Task.CompletedTask;

    private CancellationTokenSource? _externalWideCts;

    internal void StartExternalWide()
    {
        _externalWideCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _externalWideCts = cts;
        ArtistArtTask = LoadExternalWideAsync(cts.Token);
    }

    private async Task LoadExternalWideAsync(CancellationToken ct)
    {
        try
        {
            try { await AppleHeaderTask; } catch { /* its own handling */ }
            if (ct.IsCancellationRequested) return;
            string? path = null;
            string? credit = null;
            double aspect = 16.0 / 9;
            if (!HasHeroWide && _images?.IsPicked(Artist.Id) != true)
            {
                foreach (var source in ArtistArtOrder())
                {
                    if (ProviderOf(source) is not { } provider) continue;
                    var art = await ThirdPartyArtAsync(provider, ct);
                    if (ct.IsCancellationRequested) return;
                    if (art?.WidePath is not { } wide) continue;
                    var size = await Task.Run(() => PixelSize(wide), ct);
                    if (size is not { } s || s.Width <= 0 || s.Height <= 0) continue;
                    (path, credit, aspect) = (wide, ServiceName(provider), (double)s.Width / s.Height);
                    break;
                }
            }
            if (ct.IsCancellationRequested) return;
            _externalWideAspect = aspect;
            _wideCredit = path == null ? null : credit;
            ExternalWidePath = path;
            UpdateHeroArtCredit();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Artist wide image: {ex.Message}");
        }
    }

    /// <summary>An image's size from its header (no full decode); null when it cannot be read.</summary>
    internal static (int Width, int Height)? PixelSize(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            using var codec = SkiaSharp.SKCodec.Create(path);
            return codec == null ? null : (codec.Info.Width, codec.Info.Height);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The picture's size in pixels (read off the UI thread when it changes).</summary>
    private (int Width, int Height)? _picturePixels;
    private int _picturePixelsGeneration;

    partial void OnImagePathChanged(string? oldValue, string? newValue)
    {
        var generation = ++_picturePixelsGeneration;
        // No picture: HasImage says so. The bounce that reloads the same file keeps the size read
        // last until the new one is read, so a full-width picture does not blink to the circle.
        if (string.IsNullOrEmpty(newValue)) return;
        PicturePixelsTask = ReadPicturePixelsAsync(newValue, generation);
    }

    /// <summary>The read of the picture's size, for tests.</summary>
    internal Task PicturePixelsTask { get; private set; } = Task.CompletedTask;

    private async Task ReadPicturePixelsAsync(string path, int generation)
    {
        var size = await Task.Run(() => PixelSize(path));
        if (generation != _picturePixelsGeneration) return;
        _picturePixels = size;
        RaiseHeroBand();
    }

    /// <summary>The band's width in device pixels (the view sets it with its size and scale): a
    /// picture is spread across it only up to <see cref="FullWidthMaxUpscale"/>.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HeroBandPath), nameof(HasHeroBand), nameof(HeroBandAspect), nameof(IsHeroBandPicture))]
    private double _heroBandDeviceWidth;

    /// <summary>The least width a picture needs to cover the header (Deezer's 1000 px ones keep the circle).</summary>
    internal const int FullWidthMinPixels = 1200;
    /// <summary>How far a picture may be enlarged to cover the band: Apple's 1800 px pictures
    /// cover a 1400 px band at 200 % (2800 device pixels), past that it would blur.</summary>
    internal const double FullWidthMaxUpscale = 1.6;

    /// <summary>A picture <paramref name="width"/>×<paramref name="height"/> is sharp enough
    /// across a band <paramref name="bandDeviceWidth"/> device pixels wide (0: not known yet).</summary>
    internal static bool PictureCoversBand(int width, int height, double bandDeviceWidth)
        => width >= FullWidthMinPixels && height >= FullWidthMinPixels / 2
           && (bandDeviceWidth <= 0 || width * FullWidthMaxUpscale >= bandDeviceWidth);

    /// <summary>Settings › Artwork › Artist Picture is Full Width, there is no wide image, and the
    /// picture is big enough: it covers the header instead of the circle.</summary>
    public bool ShowsPictureFullWidth
        => ArtistPictureStyles.Normalize(_settings?.ArtistPictureStyle) == ArtistPictureStyles.FullWidth
           && !HasHeroWide && string.IsNullOrEmpty(ExternalWidePath) && HasImage
           && _picturePixels is { } px && PictureCoversBand(px.Width, px.Height, HeroBandDeviceWidth);

    /// <summary>What covers the header: Apple's wide image, else the other services', else the
    /// picture (Full Width); null shows the circle.</summary>
    public string? HeroBandPath
        => HasHeroWide ? HeroWidePath
           : !string.IsNullOrEmpty(ExternalWidePath) ? ExternalWidePath
           : ShowsPictureFullWidth ? ImagePath
           : null;

    public bool HasHeroBand => !string.IsNullOrEmpty(HeroBandPath);

    /// <summary>The band image is the artist's picture (cropped nearer its top than a wide image).</summary>
    public bool IsHeroBandPicture => !HasHeroWide && string.IsNullOrEmpty(ExternalWidePath) && ShowsPictureFullWidth;

    /// <summary>The band image's width over height.</summary>
    public double HeroBandAspect
        => HasHeroWide ? HeroWideAspect
           : !string.IsNullOrEmpty(ExternalWidePath) ? _externalWideAspect
           : _picturePixels is { Height: > 0 } px ? (double)px.Width / px.Height : 1;

    private void RaiseHeroBand()
    {
        OnPropertyChanged(nameof(ShowsPictureFullWidth));
        OnPropertyChanged(nameof(HeroBandPath));
        OnPropertyChanged(nameof(HasHeroBand));
        OnPropertyChanged(nameof(HeroBandAspect));
        OnPropertyChanged(nameof(IsHeroBandPicture));
    }

    partial void OnHeroWidePathChanged(string? value)
    {
        RaiseHeroBand();
        // Apple's own wide image came or went: the other services' is only for where it has none.
        if (!string.IsNullOrEmpty(value)) { _wideCredit = null; ExternalWidePath = null; UpdateHeroArtCredit(); }
        ReadWideEdge();
    }

    partial void OnHeroWideAspectChanged(double value) => OnPropertyChanged(nameof(HeroBandAspect));

    // ── The page's colour ──

    /// <summary>The colour of the picture's edge (else the newest cover's), as the hero's wash takes it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PageTintEdge))]
    private Color? _heroEdgeColor;

    /// <summary>Settings › Artwork › Artist Page Colour is on and the picture's colour is known:
    /// the colour the view tints the page toward (ArtistPageTint).</summary>
    public bool IsPageTinted => _settings?.ArtistPageTintEnabled == true;

    public Color? PageTintEdge => _settings?.ArtistPageTintEnabled != true ? null
        : string.IsNullOrEmpty(WideBandPath) ? HeroEdgeColor
        : _wideEdge is { } wide && wide.Path == WideBandPath ? wide.Color ?? HeroEdgeColor : null;

    /// <summary>The wide image across the header, Apple's or another service's. It is not the round
    /// picture: SZA's page went green (her picture's meadow) under a blue header, so the page takes
    /// the wide image's own colour, and none until that is read.</summary>
    private string? WideBandPath => HasHeroWide ? HeroWidePath : ExternalWidePath;
    private (string Path, Color? Color)? _wideEdge;

    private void ReadWideEdge()
    {
        OnPropertyChanged(nameof(PageTintEdge));
        if (WideBandPath is not { Length: > 0 } path || _wideEdge?.Path == path) return;
        _ = Task.Run(() =>
        {
            var color = DominantColorExtractor.ExtractEdgeBackgroundColorFromFile(path);
            Dispatcher.UIThread.Post(() =>
            {
                if (WideBandPath != path) return;
                _wideEdge = (path, color);
                OnPropertyChanged(nameof(PageTintEdge));
            });
        });
    }

    partial void OnExternalWidePathChanged(string? value) => ReadWideEdge();

    /// <summary>How much of the picture's colour a dark page takes at most: nearly all of it, as
    /// Apple Music's does (owner 12-17, design A; 45, "tinted a bit", until then). The contrast
    /// rule below still holds a bright colour back.</summary>
    internal const int PageTintMaxStrength = 90;

    /// <summary>The same on a see-through page (Liquid Glass, Smoke), whose wash has this alpha:
    /// more would close the glass.</summary>
    internal const int PageTintMaxStrengthGlass = 45;

    /// <summary>The same on a light page, where a deep colour shows far more: 45 percent of a dark
    /// red turned the whole Light theme mauve.</summary>
    internal const int PageTintMaxStrengthLight = 20;

    /// <summary>The theme text's least contrast on the tinted page (WCAG AAA): its dimmed lines,
    /// at half opacity, still read.</summary>
    internal const double PageTintMinTextContrast = 7.0;

    /// <summary>The same on a dark page, where the accent has to read too and Liquid Glass adds its
    /// own light: The Weeknd's pale picture made the page (97,96,98), the red "Read more" and the
    /// row dots at 1.4:1 on it (live 12-16). Deep colours stay at full strength.</summary>
    internal const double PageTintMinTextContrastDark = 11.0;

    /// <summary>
    /// The page colour for a picture colour <paramref name="edge"/> on a theme page
    /// <paramref name="themePage"/> with text <paramref name="themeText"/>: the picture's colour
    /// blended in at up to <see cref="PageTintMaxStrength"/> percent, less where the theme's text
    /// would read under <see cref="PageTintMinTextContrast"/> (a pale picture on a dark theme, a
    /// dark one on Light), down to the theme's own page. The text never changes colour.
    /// </summary>
    internal static Color ArtistPageTint(Color edge, Color themePage, Color themeText, bool glass = false)
    {
        var page = Color.FromRgb(themePage.R, themePage.G, themePage.B);
        var text = Color.FromRgb(themeText.R, themeText.G, themeText.B);
        // A theme whose own page does not reach the bar keeps its own (the tint must not make it worse).
        var bar = Math.Min(ThemeDerivation.IsDarkSurface(page) ? PageTintMinTextContrastDark : PageTintMinTextContrast, ThemeDerivation.ContrastRatio(text, page));
        for (var strength = PageTintMostStrength(page, glass); strength > 0; strength -= 5)
        {
            var tinted = AlbumTintPalette.PageColor(edge, page, strength);
            if (ThemeDerivation.ContrastRatio(text, tinted) >= bar) return tinted;
        }
        return page;
    }

    /// <summary>The most of the picture's colour a page of <paramref name="themePage"/> takes:
    /// <see cref="PageTintMaxStrengthLight"/> on a light page, else <see cref="PageTintMaxStrength"/>
    /// (<see cref="PageTintMaxStrengthGlass"/> on a see-through one).</summary>
    internal static int PageTintMostStrength(Color themePage, bool glass = false)
    {
        var page = Color.FromRgb(themePage.R, themePage.G, themePage.B);
        return ThemeDerivation.ContrastRatio(page, Colors.Black) > ThemeDerivation.ContrastRatio(page, Colors.White)
            ? PageTintMaxStrengthLight : glass ? PageTintMaxStrengthGlass : PageTintMaxStrength;
    }

    /// <summary>
    /// The wash laid over a see-through page (Liquid Glass, Smoke) so that it shows the tint
    /// <paramref name="tint"/> and still lets the glass through: a colour at the alpha of
    /// <see cref="PageTintMostStrength"/> chosen so that the theme's page colour
    /// <paramref name="themePage"/> under it comes out as <paramref name="tint"/>
    /// (page × (1 − a) + wash × a = tint). The tint is the page blended toward the picture by
    /// at most that strength, so the wash is the picture's colour or a blend of it with the page.
    /// </summary>
    internal static Color ArtistPageWash(Color tint, Color themePage)
    {
        var alpha = (byte)Math.Round(255 * PageTintMostStrength(themePage, glass: true) / 100.0);
        var a = alpha / 255.0;
        byte Channel(byte page, byte target) => (byte)Math.Clamp(Math.Round((target - page * (1 - a)) / a), 0, 255);
        return Color.FromArgb(alpha, Channel(themePage.R, tint.R), Channel(themePage.G, tint.G), Channel(themePage.B, tint.B));
    }

    // ── Settings followed while the page is open ──

    private PropertyChangedEventHandler? _artistArtSettingsHandler;

    private void WatchArtistArtSettings()
    {
        if (_settings == null) return;
        _artistArtSettingsHandler = (_, e) =>
        {
            switch (e.PropertyName)
            {
                case nameof(SettingsViewModel.ArtistLogoSource) or nameof(SettingsViewModel.ArtistLogoFallback):
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_isActive) return;
                        StartArtistLogo(HasArtistVideo ? Task.CompletedTask : ArtistVideoTask);
                        StartExternalWide();
                    });
                    break;
                case nameof(SettingsViewModel.ArtistPictureStyle):
                    Dispatcher.UIThread.Post(RaiseHeroBand);
                    break;
                case nameof(SettingsViewModel.ArtistPageTintEnabled):
                    Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(PageTintEdge)));
                    break;
            }
        };
        _settings.PropertyChanged += _artistArtSettingsHandler;
    }

    private void UnwatchArtistArtSettings()
    {
        if (_settings != null && _artistArtSettingsHandler != null)
            _settings.PropertyChanged -= _artistArtSettingsHandler;
        _artistArtSettingsHandler = null;
        _externalWideCts?.Cancel();
    }
}

using System.Collections.Concurrent;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using MusicPlayer.Database;
using MusicPlayer.ImageLoading;
using MusicPlayer.Models;
using MusicPlayer.Utilities;
using MusicPlayer.WinUI.Platform;
using Windows.Graphics.Imaging;
using Windows.Media.FaceAnalysis;
using Windows.Storage.Streams;
using WinRT;

namespace MusicPlayer.WinUI.Images;

/// <summary>
/// WinUI image adapter over the shared path resolver, disk cache, scheduler, and
/// single-flight primitives. Decoding is asynchronous; UI objects are created on
/// the dispatcher and no image work is performed by WM_SIZING.
/// </summary>
public sealed class WinUiImageLoadingService : IDisposable
{
    private sealed record MemoryEntry(BitmapImage Image, long Bytes, LinkedListNode<string> Node);
    private sealed record DecodedDimensions(int Width, int Height);
    private sealed record TrackArtworkPayload(byte[] Bytes, SourceKind Kind, string? SourceArtPath);

    private readonly object _memoryGate = new();
    private readonly object _albumMutationGate = new();
    private readonly object _artistMutationGate = new();
    private readonly Dictionary<string, MemoryEntry> _memory = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConditionalWeakTable<BitmapImage, DecodedDimensions> _decodedDimensions = new();
    private readonly LinkedList<string> _lru = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _negativeArtistCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _albumGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _artistGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly SingleFlightCoordinator<BitmapImage> _albumFlights = new();
    private readonly SingleFlightCoordinator<BitmapImage> _artistFlights = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ImageDiskCache _diskCache;
    private readonly DatabaseService _database;
    private readonly ImageLoadScheduler _scheduler = new();
    private readonly DispatcherQueue _dispatcher;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _artistCacheDirectory = WinUiAppPaths.ArtistImagesPath;
    private readonly string _fallbackPath = Path.Combine(AppContext.BaseDirectory, "Assets", "default_album.png");
    private long _memoryBytes;
    private bool _disposed;
    private const long MemoryBudgetBytes = 64L * 1024 * 1024;
    private const int TrackArtworkSchemaVersion = 6;
    private const string TrackArtworkCacheVersion = "per-track-v2";
    private static readonly string[] SidecarNames = { "cover.jpg", "folder.jpg", "front.jpg", "album.jpg", "cover.png", "folder.png", "front.png", "album.png" };

    public WinUiImageLoadingService(DatabaseService database, DispatcherQueue? dispatcher = null)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _dispatcher = dispatcher ?? DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Image loading must be initialized on the WinUI dispatcher.");
        WinUiAppPaths.EnsureDirectories();
        _diskCache = new ImageDiskCache(WinUiAppPaths.AlbumArtCachePath);
        ResetTrackArtworkCacheIfNeeded();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MusicPlayer/1.0 (compatible; artwork lookup)");
        Directory.CreateDirectory(_artistCacheDirectory);
        if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOARTISTWARMUP") != "1" && Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NOWARMUP") != "1")
            _ = UpgradeExistingArtistCacheAsync(_lifetime.Token);
    }

    public async Task<BitmapImage?> GetAlbumArtAsync(
        MusicTrack? track,
        string? filePath,
        ImageQuality quality,
        ImagePriority priority,
        CancellationToken cancellationToken = default,
        int decodePixelWidth = 0,
        bool useFallback = true,
        bool embeddedOnly = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        var sourcePath = embeddedOnly
            ? (!string.IsNullOrWhiteSpace(track?.FilePath) && File.Exists(track.FilePath) && IsAudioPath(track.FilePath)
                ? track.FilePath
                : null)
            : ResolveAlbumSourcePath(track, filePath);
        if (string.IsNullOrWhiteSpace(sourcePath))
            return useFallback ? await GetFallbackAsync(cancellationToken).ConfigureAwait(false) : null;

        string normalized = SourceIdentity.NormalizePath(sourcePath);
        string identity = GetFileIdentity(normalized);
        long generation = _albumGenerations.GetOrAdd(normalized, 0);
        string cacheKey = GetTrackCacheKey(normalized); // unique per normalized track.FilePath, never album/title/artist
        string memoryKey = $"album|{cacheKey}|{identity}|{(int)quality}|{decodePixelWidth}|{generation}|embeddedOnly:{embeddedOnly}";
        if (TryGetMemory(memoryKey, out var cached) && IsCurrentAlbumGeneration(normalized, generation)) return cached;

        string flightKey = $"{cacheKey}|{identity}|{(int)quality}|{decodePixelWidth}|{generation}|embeddedOnly:{embeddedOnly}";
        var image = await _albumFlights.RunOrJoinAsync(flightKey,
            token => LoadAlbumCoreAsync(track, sourcePath, normalized, identity, generation, memoryKey, quality, priority, token, decodePixelWidth, embeddedOnly),
            cancellationToken).ConfigureAwait(false);
        return image ?? (useFallback ? await GetFallbackAsync(cancellationToken).ConfigureAwait(false) : null);
    }

    public async Task IndexTrackArtworkAsync(MusicTrack track, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(track);
        cancellationToken.ThrowIfCancellationRequested();
        string? sourcePath = ResolveAlbumSourcePath(track, track.FilePath);
        if (string.IsNullOrWhiteSpace(sourcePath) || !IsAudioPath(sourcePath)) return;

        string normalized = SourceIdentity.NormalizePath(sourcePath);
        long generation = _albumGenerations.GetOrAdd(normalized, 0);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await EnsureTrackArtworkIndexedAsync(track, sourcePath, normalized, generation, ImagePriority.Background, linked.Token, embeddedOnly: false).ConfigureAwait(false);
    }

    private async Task<BitmapImage?> LoadAlbumCoreAsync(
        MusicTrack? track,
        string sourcePath,
        string normalized,
        string identity,
        long generation,
        string memoryKey,
        ImageQuality quality,
        ImagePriority priority,
        CancellationToken token,
        int decodePixelWidth,
        bool embeddedOnly)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        token = linked.Token;
        token.ThrowIfCancellationRequested();
        var artwork = await EnsureTrackArtworkIndexedAsync(track, sourcePath, normalized, generation, priority, token, embeddedOnly).ConfigureAwait(false);
        if (artwork is null) return null;
        token.ThrowIfCancellationRequested();
        int decodeSize = decodePixelWidth > 0 ? decodePixelWidth : PixelWidth(quality);
        int decodeHeight = decodePixelWidth == 0 && quality == ImageQuality.Thumbnail ? decodeSize : 0;
        var image = await DecodeAsync(artwork.Bytes, decodeSize, token, decodeHeight).ConfigureAwait(false);
        if (image is not null && IsCurrentAlbumGeneration(normalized, generation)) PutMemory(memoryKey, image);
        return image;
    }

    public async Task<BitmapImage?> GetArtistImageAsync(string artist, ImageQuality quality = ImageQuality.Medium, ImagePriority priority = ImagePriority.Visible, CancellationToken cancellationToken = default, int decodePixelWidth = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsInvalidArtist(artist)) return null;
        string key = NormalizeArtistKey(artist);
        long generation = _artistGenerations.GetOrAdd(key, 0);
        string memoryKey = $"artist|{key}|{(int)quality}|{decodePixelWidth}|{generation}";
        if (TryGetMemory(memoryKey, out var cached) && IsCurrentArtistGeneration(key, generation)) return cached;
        string? cachedPath = FindArtistCachePath(key);
        string flightKey = $"{key}|{(int)quality}|{decodePixelWidth}|{generation}";
        var image = await _artistFlights.RunOrJoinAsync(flightKey, async token =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            string? path = cachedPath;
            if (path is null && (!_negativeArtistCache.TryGetValue(key, out var until) || until <= DateTimeOffset.UtcNow))
                path = await FetchArtistImageAsync(artist, key, generation, linked.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                if (!linked.IsCancellationRequested)
                {
                    lock (_artistMutationGate)
                        if (IsCurrentArtistGeneration(key, generation)) _negativeArtistCache[key] = DateTimeOffset.UtcNow.AddHours(6);
                }
                return null;
            }
            var bytes = await _scheduler.ScheduleAsync(OperationType.DiskIo, priority,
                ct => File.ReadAllBytesAsync(path, ct), linked.Token).ConfigureAwait(false);
            int decodeSize = decodePixelWidth > 0 ? decodePixelWidth : PixelWidth(quality);
            var result = await DecodeAsync(bytes, decodeSize, linked.Token, decodeSize).ConfigureAwait(false);
            if (result is not null && IsCurrentArtistGeneration(key, generation)) PutMemory(memoryKey, result);
            return result;
        }, cancellationToken).ConfigureAwait(false);
        if (!IsCurrentArtistGeneration(key, generation)) image = null;
        // An artist search miss should leave the artist silhouette placeholder visible.
        // Album artwork is not a meaningful substitute for an artist portrait.
        return image;
    }

    public void InvalidateAlbumArt(MusicTrack? track, string? filePath = null)
    {
        string? source = ResolveAlbumSourcePath(track, filePath);
        if (string.IsNullOrWhiteSpace(source)) return;
        string normalized = SourceIdentity.NormalizePath(source);
        lock (_albumMutationGate)
        {
            _albumGenerations.AddOrUpdate(normalized, 1, static (_, current) => current + 1);
            RemoveMemoryPrefix("album|" + GetTrackCacheKey(normalized) + "|");
            try { _database.DeleteAlbumArtRecord(normalized); } catch { }
        }
    }

    public void InvalidateArtist(string artist)
    {
        string key = NormalizeArtistKey(artist);
        lock (_artistMutationGate)
        {
            _artistGenerations.AddOrUpdate(key, 1, static (_, current) => current + 1);
            RemoveMemoryPrefix("artist|" + key + "|");
            _negativeArtistCache.TryRemove(key, out _);
            try { var path = Path.Combine(_artistCacheDirectory, key + ".jpg"); if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    public void ClearMemoryCache()
    {
        lock (_memoryGate) { _memory.Clear(); _lru.Clear(); _memoryBytes = 0; }
    }

    private async Task<string?> FetchArtistImageAsync(string artist, string key, long generation, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        string? url = await _scheduler.ScheduleAsync(OperationType.NetworkFetch, ImagePriority.Background,
            ct => SearchArtistImageAsync(artist, ct), linked.Token).ConfigureAwait(false);
        if (url is null) return null;
        byte[] bytes = await _scheduler.ScheduleAsync(OperationType.NetworkFetch, ImagePriority.Background,
            async ct =>
            {
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength is > 12_000_000) throw new InvalidDataException("Artist image exceeded the size limit.");
                await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var output = new MemoryStream();
                byte[] buffer = new byte[64 * 1024];
                while (true)
                {
                    int read = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read == 0) break;
                    if (output.Length + read > 12_000_000) throw new InvalidDataException("Artist image exceeded the size limit.");
                    output.Write(buffer, 0, read);
                }
                return output.ToArray();
            }, linked.Token).ConfigureAwait(false);
        if (bytes.Length is < 100 or > 12_000_000) return null;
        if (!await IsDecodableImageAsync(bytes, linked.Token).ConfigureAwait(false)) return null;
        bytes = await _scheduler.ScheduleAsync(OperationType.ImageDecode, ImagePriority.Background,
            ct => CropArtistImageAsync(bytes, 512, ct), linked.Token).ConfigureAwait(false);
        if (bytes.Length < 100) return null;
        string target = Path.Combine(_artistCacheDirectory, key + ".jpg");
        string temp = Path.Combine(_artistCacheDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, linked.Token).ConfigureAwait(false);
            lock (_artistMutationGate)
            {
                if (!IsCurrentArtistGeneration(key, generation)) { TryDelete(temp); return null; }
                File.Move(temp, target, overwrite: true);
            }
            return target;
        }
        catch { TryDelete(temp); throw; }
    }

    private async Task UpgradeExistingArtistCacheAsync(CancellationToken token)
    {
        try
        {
            using var gate = new SemaphoreSlim(2, 2);
            var jobs = Directory.EnumerateFiles(_artistCacheDirectory, "*.jpg").Select(async file =>
            {
                await gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var info = new FileInfo(file);
                    if (info.Length < 2000 || info.Length > 12_000_000) return;
                    byte[] source = await File.ReadAllBytesAsync(file, token).ConfigureAwait(false);
                    if (await IsSquareImageAsync(source, token).ConfigureAwait(false)) return;
                    byte[] processed = await _scheduler.ScheduleAsync(OperationType.ImageDecode, ImagePriority.Background,
                        ct => CropArtistImageAsync(source, 512, ct), token).ConfigureAwait(false);
                    if (processed.Length < 1000) return;
                    string temp = file + ".upgtmp";
                    await File.WriteAllBytesAsync(temp, processed, token).ConfigureAwait(false);
                    File.Move(temp, file, overwrite: true);
                    RemoveMemoryPrefix("artist|" + Path.GetFileNameWithoutExtension(file) + "|");
                }
                catch (OperationCanceledException) { throw; }
                catch { }
                finally { gate.Release(); }
            });
            await Task.WhenAll(jobs).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private static async Task<bool> IsSquareImageAsync(byte[] data, CancellationToken token)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0))) { writer.WriteBytes(data); await writer.StoreAsync(); await writer.FlushAsync(); writer.DetachStream(); }
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            token.ThrowIfCancellationRequested();
            return Math.Abs((long)decoder.PixelWidth - decoder.PixelHeight) <= Math.Min(decoder.PixelWidth, decoder.PixelHeight) * .10;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private bool IsCurrentAlbumGeneration(string key, long generation) => _albumGenerations.GetOrAdd(key, 0) == generation;
    private bool IsCurrentArtistGeneration(string key, long generation) => _artistGenerations.GetOrAdd(key, 0) == generation;

    private static async Task<bool> IsDecodableImageAsync(byte[] bytes, CancellationToken token)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            token.ThrowIfCancellationRequested();
            return decoder.PixelWidth > 0 && decoder.PixelHeight > 0
                && decoder.PixelWidth <= 20_000 && decoder.PixelHeight <= 20_000
                && (long)decoder.PixelWidth * decoder.PixelHeight <= 100_000_000;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; }
    }

    private async Task<string?> SearchArtistImageAsync(string artist, CancellationToken token)
    {
        string clean = CleanArtistName(artist);
        foreach (string name in clean.Equals(artist, StringComparison.OrdinalIgnoreCase) ? new[] { clean } : new[] { clean, artist })
        {
            string? url = await TryAudioDbAsync(name, token).ConfigureAwait(false)
                ?? await TryITunesAsync(name, token).ConfigureAwait(false)
                ?? await TryDeezerAsync(name, token).ConfigureAwait(false)
                ?? await TryWikipediaAsync(name, token).ConfigureAwait(false);
            if (url is not null) return url;
        }
        return await TryWikipediaSearchAsync(clean, token).ConfigureAwait(false)
            ?? await TryDuckDuckGoAsync(clean, token).ConfigureAwait(false)
            ?? await TryWikidataAsync(clean, token).ConfigureAwait(false)
            ?? await TryDiscogsAsync(clean, token).ConfigureAwait(false)
            ?? await TryYouTubeAsync(clean, token).ConfigureAwait(false);
    }

    private async Task<string?> TryAudioDbAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://www.theaudiodb.com/api/v1/json/2/search.php?s={Uri.EscapeDataString(artist)}", ct).ConfigureAwait(false);
        if (doc?.RootElement.TryGetProperty("artists", out var artists) != true || artists.ValueKind != JsonValueKind.Array || artists.GetArrayLength() == 0) return null;
        foreach (string field in new[] { "strArtistThumb", "strArtistCutout", "strArtistFanart" })
            if (artists[0].TryGetProperty(field, out var value) && IsHttpUrl(value.GetString())) return value.GetString();
        return null;
    }

    private async Task<string?> TryITunesAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://itunes.apple.com/search?term={Uri.EscapeDataString(artist)}&entity=musicArtist&limit=1&country=US", ct).ConfigureAwait(false);
        if (doc?.RootElement.TryGetProperty("results", out var results) != true || results.GetArrayLength() == 0) return null;
        var item = results[0];
        if (item.TryGetProperty("artistArtworkUrl", out var artwork) && IsHttpUrl(artwork.GetString())) return artwork.GetString();
        if (item.TryGetProperty("artworkUrl100", out var art100) && IsHttpUrl(art100.GetString())) return Regex.Replace(art100.GetString()!, "100x100(bb)?", "600x600bb");
        return null;
    }

    private async Task<string?> TryDeezerAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://api.deezer.com/search/artist?q={Uri.EscapeDataString(artist)}&limit=3", ct).ConfigureAwait(false);
        if (doc?.RootElement.TryGetProperty("data", out var data) != true || data.GetArrayLength() == 0) return null;
        foreach (var item in data.EnumerateArray()) foreach (string field in new[] { "picture_xl", "picture_big", "picture_medium" })
            if (item.TryGetProperty(field, out var pic) && IsHttpUrl(pic.GetString()) && !pic.GetString()!.Contains("default", StringComparison.OrdinalIgnoreCase)) return pic.GetString();
        return null;
    }

    private async Task<string?> TryWikipediaAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://en.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(artist.Replace(' ', '_'))}", ct).ConfigureAwait(false);
        return doc?.RootElement.TryGetProperty("thumbnail", out var thumb) == true && thumb.TryGetProperty("source", out var src) && IsHttpUrl(src.GetString()) ? src.GetString() : null;
    }

    private async Task<string?> TryWikipediaSearchAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://en.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(artist + " musician")}&format=json&srlimit=1", ct).ConfigureAwait(false);
        if (doc?.RootElement.TryGetProperty("query", out var query) != true || !query.TryGetProperty("search", out var results) || results.GetArrayLength() == 0) return null;
        return await TryWikipediaAsync(results[0].GetProperty("title").GetString() ?? artist, ct).ConfigureAwait(false);
    }

    private async Task<string?> TryDuckDuckGoAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://api.duckduckgo.com/?q={Uri.EscapeDataString(artist)}&format=json&no_html=1&skip_disambig=1", ct).ConfigureAwait(false);
        if (doc?.RootElement.TryGetProperty("Image", out var image) != true) return null;
        string? url = image.GetString();
        return string.IsNullOrWhiteSpace(url) ? null : url.StartsWith('/') ? "https://duckduckgo.com" + url : url;
    }

    private async Task<string?> TryWikidataAsync(string artist, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"https://www.wikidata.org/w/api.php?action=wbsearchentities&search={Uri.EscapeDataString(artist)}&language=en&format=json&limit=1", ct).ConfigureAwait(false);
        if (doc?.RootElement.TryGetProperty("search", out var results) != true || results.GetArrayLength() == 0) return null;
        string? id = results[0].TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrEmpty(id)) return null;
        using var entityDoc = await GetJsonAsync($"https://www.wikidata.org/wiki/Special:EntityData/{id}.json", ct).ConfigureAwait(false);
        if (entityDoc?.RootElement.TryGetProperty("entities", out var entities) != true || !entities.TryGetProperty(id, out var entity) ||
            !entity.TryGetProperty("claims", out var claims) || !claims.TryGetProperty("P18", out var imageClaim) || imageClaim.GetArrayLength() == 0) return null;
        string? filename = imageClaim[0].GetProperty("mainsnak").GetProperty("datavalue").GetProperty("value").GetString();
        return string.IsNullOrWhiteSpace(filename) ? null : $"https://commons.wikimedia.org/wiki/Special:FilePath/{Uri.EscapeDataString(filename.Replace(' ', '_'))}?width=500";
    }

    private async Task<string?> TryDiscogsAsync(string artist, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.discogs.com/database/search?q={Uri.EscapeDataString(artist)}&type=artist&per_page=1");
        request.Headers.UserAgent.ParseAdd("MusicPlayer/1.0");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        return doc.RootElement.TryGetProperty("results", out var results) && results.GetArrayLength() > 0 && results[0].TryGetProperty("cover_image", out var cover) && IsHttpUrl(cover.GetString()) ? cover.GetString() : null;
    }

    private async Task<string?> TryYouTubeAsync(string artist, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://www.youtube.com/results?search_query={Uri.EscapeDataString(artist + " topic")}&sp=EgIQAg%253D%253D");
        request.Headers.UserAgent.ParseAdd("Mozilla/5.0");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;
        string html = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var match = Regex.Match(html, @"yt3\.ggpht\.com/([a-zA-Z0-9_-]+)=s(\d+)");
        return match.Success ? $"https://yt3.ggpht.com/{match.Groups[1].Value}=s600-c-k-c0x00ffffff-no-rj" : null;
    }

    private async Task<JsonDocument?> GetJsonAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    private static async Task<byte[]> CropArtistImageAsync(byte[] bytes, int targetSize, CancellationToken ct)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            uint width = decoder.PixelWidth, height = decoder.PixelHeight;
            if (width == 0 || height == 0) return bytes;
            ct.ThrowIfCancellationRequested();

            BitmapBounds? face = null;
            var faceDetector = await DetectorTask.Value.ConfigureAwait(false);
            if (faceDetector is not null)
            {
                using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Gray8, BitmapAlphaMode.Ignore);
                var faces = await faceDetector.DetectFacesAsync(bitmap).AsTask(ct);
                if (faces.Count > 0)
                {
                    double left = double.MaxValue, top = double.MaxValue, right = 0, bottom = 0;
                    foreach (var f in faces) { left = Math.Min(left, f.FaceBox.X); top = Math.Min(top, f.FaceBox.Y); right = Math.Max(right, f.FaceBox.X + f.FaceBox.Width); bottom = Math.Max(bottom, f.FaceBox.Y + f.FaceBox.Height); }
                    face = new BitmapBounds { X = (uint)left, Y = (uint)top, Width = (uint)Math.Max(1, right - left), Height = (uint)Math.Max(1, bottom - top) };
                }
            }

            uint side = Math.Min(width, height);
            double cropX = (width - side) / 2d, cropY = height > width ? (height - side) * .05 : 0;
            if (face is { } bounds)
            {
                cropX = Math.Clamp(bounds.X + bounds.Width / 2d - side / 2d, 0, width - side);
                cropY = Math.Clamp(bounds.Y + bounds.Height / 2d - side * .38, 0, height - side);
            }
            var transform = new BitmapTransform { Bounds = new BitmapBounds { X = (uint)cropX, Y = (uint)cropY, Width = side, Height = side }, ScaledWidth = (uint)targetSize, ScaledHeight = (uint)targetSize, InterpolationMode = BitmapInterpolationMode.Fant };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            ct.ThrowIfCancellationRequested();
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)targetSize, (uint)targetSize, 96, 96, pixels.DetachPixelData());
            await encoder.FlushAsync();
            output.Seek(0);
            using var reader = new DataReader(output.GetInputStreamAt(0));
            uint length = (uint)output.Size;
            await reader.LoadAsync(length);
            var result = new byte[length];
            reader.ReadBytes(result);
            return result;
        }
        catch (OperationCanceledException) { throw; }
        catch { return bytes; }
    }

    private static Task<FaceDetector?> CreateFaceDetectorAsync()
    {
        try { return FaceDetector.IsSupported ? FaceDetector.CreateAsync().AsTask() : Task.FromResult<FaceDetector?>(null); }
        catch { return Task.FromResult<FaceDetector?>(null); }
    }

    private static readonly Lazy<Task<FaceDetector?>> DetectorTask = new(CreateFaceDetectorAsync, LazyThreadSafetyMode.ExecutionAndPublication);

    private Task<BitmapImage?> DecodeAsync(byte[] bytes, int width, CancellationToken token, int height = 0)
    {
        var completion = new TaskCompletionSource<BitmapImage?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_dispatcher.TryEnqueue(() => _ = DecodeOnDispatcherAsync(bytes, width, height, token, completion)))
            completion.TrySetResult(null);
        return AwaitDecodeAsync(completion.Task, token);
    }

    private static async Task<BitmapImage?> AwaitDecodeAsync(Task<BitmapImage?> task, CancellationToken token)
    {
        try { return await task.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
    }

    private async Task DecodeOnDispatcherAsync(byte[] bytes, int width, int height, CancellationToken token, TaskCompletionSource<BitmapImage?> completion)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                await writer.FlushAsync();
                writer.DetachStream();
            }
            stream.Seek(0);
            var image = new BitmapImage { DecodePixelWidth = width };
            if (height > 0) image.DecodePixelHeight = height;
            await image.SetSourceAsync(stream);
            token.ThrowIfCancellationRequested();
            // WinUI BitmapSource metadata is apartment-affine. Capture dimensions
            // on the dispatcher so worker-side cache bookkeeping never touches COM.
            _decodedDimensions.Add(image, new DecodedDimensions(image.PixelWidth, image.PixelHeight));
            completion.TrySetResult(image);
        }
        catch (OperationCanceledException) { completion.TrySetResult(null); }
        catch { completion.TrySetResult(null); }
    }

    private async Task<BitmapImage?> GetFallbackAsync(CancellationToken token)
    {
        if (TryGetMemory("fallback|album", out var cached)) return cached;
        try
        {
            if (File.Exists(_fallbackPath))
            {
                var image = await DecodeAsync(await File.ReadAllBytesAsync(_fallbackPath, token).ConfigureAwait(false), 128, token).ConfigureAwait(false);
                if (image is not null) PutMemory("fallback|album", image);
                return image;
            }
        }
        catch { }
        return null;
    }

    private async Task<TrackArtworkPayload?> EnsureTrackArtworkIndexedAsync(
        MusicTrack? track,
        string sourcePath,
        string normalized,
        long generation,
        ImagePriority priority,
        CancellationToken token,
        bool embeddedOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(sourcePath)) return null;

        var record = ValidateAlbumRecordAgainstSource(normalized, sourcePath);
        if (record is { HasArtwork: false } && !embeddedOnly)
        {
            string? existingArtworkPath = track?.AlbumArtPath;
            if (string.IsNullOrWhiteSpace(existingArtworkPath)
                || !IsImagePath(existingArtworkPath)
                || !File.Exists(existingArtworkPath))
                return null;

            var existingArtworkBytes = await _scheduler.ScheduleAsync(OperationType.DiskIo, priority,
                ct => File.ReadAllBytesAsync(existingArtworkPath, ct), token).ConfigureAwait(false);
            return existingArtworkBytes.Length > 0
                ? new TrackArtworkPayload(existingArtworkBytes, SourceKind.External, existingArtworkPath)
                : null;
        }

        string trackCacheKey = GetTrackCacheKey(normalized);
        if (record is { HasArtwork: true }
            && (!embeddedOnly || record.SourceKind == (int)SourceKind.Embedded)
            && _diskCache.TryGetValidCachedFile(trackCacheKey, ImageQuality.Full, out string? cachedPath)
            && cachedPath is not null)
        {
            var cachedBytes = await _scheduler.ScheduleAsync(OperationType.DiskIo, priority,
                ct => File.ReadAllBytesAsync(cachedPath, ct), token).ConfigureAwait(false);
            if (cachedBytes.Length > 0)
                return new TrackArtworkPayload(cachedBytes, (SourceKind)record.SourceKind, record.SourceArtPath);
        }

        var extracted = await _scheduler.ScheduleAsync(OperationType.TagLibExtraction, priority,
            ct => Task.Run(() => ExtractTrackArtwork(track, sourcePath, ct, embeddedOnly), ct), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (extracted is null || extracted.Bytes.Length == 0)
        {
            if (!embeddedOnly) // embedded-only checks must not poison sidecar/external artwork caches
            {
                lock (_albumMutationGate)
                {
                    if (IsCurrentAlbumGeneration(normalized, generation))
                        StoreNegativeAlbumRecord(track, normalized, sourcePath);
                }
            }
            return null;
        }

        string contentHash = SourceIdentity.ComputeSha256(extracted.Bytes);
        string? fullPath = await _scheduler.ScheduleAsync(OperationType.DiskIo, priority,
            ct => _diskCache.SaveAtomicAsync(
                trackCacheKey,
                ImageQuality.Full,
                extracted.Bytes,
                IsPng(extracted.Bytes),
                $"{DateTime.UtcNow.Ticks}|{extracted.Bytes.Length}|{extracted.Kind}",
                ct), token).ConfigureAwait(false);

        lock (_albumMutationGate)
        {
            if (!IsCurrentAlbumGeneration(normalized, generation)) return null;
            SaveAlbumRecord(track, normalized, sourcePath, contentHash, fullPath, extracted.Kind, extracted.SourceArtPath);
        }

        return extracted;
    }

    private void StoreNegativeAlbumRecord(MusicTrack? track, string normalized, string sourcePath)
    {
        try
        {
            if (!File.Exists(sourcePath)) return;
            var info = new FileInfo(sourcePath);
            _database.UpsertAlbumArtRecord(new AlbumArtRecord
            {
                NormalizedTrackPath = normalized,
                TrackId = track?.Id ?? 0,
                FileSizeBytes = info.Length,
                LastModifiedUtcTicks = info.LastWriteTimeUtc.Ticks,
                HasArtwork = false,
                SchemaVersion = TrackArtworkSchemaVersion,
                LastVerifiedUtcTicks = DateTime.UtcNow.Ticks
            });
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Could not persist negative artwork lookup for '{normalized}': {ex}");
        }
    }

    private void SaveAlbumRecord(
        MusicTrack? track,
        string normalized,
        string sourcePath,
        string contentHash,
        string? fullPath,
        SourceKind sourceKind,
        string? sourceArtPath)
    {
        try
        {
            if (!File.Exists(sourcePath)) return;
            var info = new FileInfo(sourcePath);
            var record = _database.GetAlbumArtRecord(normalized)
                ?? new AlbumArtRecord { NormalizedTrackPath = normalized, TrackId = track?.Id ?? 0 };
            record.TrackId = track?.Id ?? record.TrackId;
            record.FileSizeBytes = info.Length;
            record.LastModifiedUtcTicks = info.LastWriteTimeUtc.Ticks;
            record.ContentHash = contentHash;
            record.SourceKind = (int)sourceKind;
            record.SourceArtPath = sourceArtPath;
            record.FullPath = fullPath;
            record.HasArtwork = true;
            record.SchemaVersion = TrackArtworkSchemaVersion;
            record.LastVerifiedUtcTicks = DateTime.UtcNow.Ticks;
            _database.UpsertAlbumArtRecord(record);
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Could not persist artwork record for '{normalized}': {ex}");
        }
    }

    private AlbumArtRecord? ValidateAlbumRecordAgainstSource(string normalized, string sourcePath)
    {
        var record = _database.GetAlbumArtRecord(normalized);
        if (record is null) return null;
        if (!File.Exists(sourcePath)
            || record.SchemaVersion != TrackArtworkSchemaVersion)
        {
            _database.DeleteAlbumArtRecord(normalized);
            return null;
        }

        var info = new FileInfo(sourcePath);
        if (record.FileSizeBytes != info.Length || record.LastModifiedUtcTicks != info.LastWriteTimeUtc.Ticks)
        {
            _database.DeleteAlbumArtRecord(normalized);
            return null;
        }
        return record;
    }

    private static string? ResolveAlbumSourcePath(MusicTrack? track, string? path)
    {
        if (!string.IsNullOrWhiteSpace(track?.FilePath) && File.Exists(track.FilePath) && IsAudioPath(track.FilePath))
            return track.FilePath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && IsAudioPath(path))
            return path;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && IsImagePath(path))
            return path;
        if (!string.IsNullOrWhiteSpace(track?.AlbumArtPath) && File.Exists(track.AlbumArtPath) && IsImagePath(track.AlbumArtPath))
            return track.AlbumArtPath;
        return path ?? track?.FilePath ?? track?.AlbumArtPath;
    }

    private TrackArtworkPayload? ExtractTrackArtwork(MusicTrack? track, string sourcePath, CancellationToken token, bool embeddedOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (!File.Exists(sourcePath)) return null;
        if (IsImagePath(sourcePath))
        {
            var imageBytes = File.ReadAllBytes(sourcePath);
            return imageBytes.Length > 0 ? new TrackArtworkPayload(imageBytes, SourceKind.External, sourcePath) : null;
        }
        if (!IsAudioPath(sourcePath)) return null;

        try
        {
            using var tagFile = TagLib.File.Create(sourcePath);
            TagLib.IPicture? best = null;
            foreach (var picture in tagFile.Tag.Pictures)
            {
                token.ThrowIfCancellationRequested();
                if (picture.Data.Data is not { Length: > 0 } || !IsImageMime(picture.MimeType)) continue;
                if (picture.Type == TagLib.PictureType.FrontCover)
                {
                    best = picture;
                    break;
                }
                best ??= picture;
            }
            if (best?.Data.Data is { Length: > 0 } embeddedBytes)
                return new TrackArtworkPayload(embeddedBytes, SourceKind.Embedded, sourcePath);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Could not read embedded artwork from '{sourcePath}': {ex.Message}");
        }

        if (embeddedOnly) return null; // no embedded picture: never inherit folder/shared/external artwork

        string? directory = Path.GetDirectoryName(sourcePath);
        if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory))
        {
            foreach (string sidecarName in SidecarNames)
            {
                token.ThrowIfCancellationRequested();
                string candidate = Path.Combine(directory, sidecarName);
                if (!File.Exists(candidate)) continue;
                var bytes = File.ReadAllBytes(candidate);
                if (bytes.Length > 0) return new TrackArtworkPayload(bytes, SourceKind.Sidecar, candidate);
            }
        }

        if (!string.IsNullOrWhiteSpace(track?.AlbumArtPath)
            && IsImagePath(track.AlbumArtPath)
            && File.Exists(track.AlbumArtPath))
        {
            var bytes = File.ReadAllBytes(track.AlbumArtPath);
            if (bytes.Length > 0) return new TrackArtworkPayload(bytes, SourceKind.External, track.AlbumArtPath);
        }
        return null;
    }

    private void ResetTrackArtworkCacheIfNeeded()
    {
        string versionPath = Path.Combine(WinUiAppPaths.AppDataPath, "artwork-cache-version.txt");
        try
        {
            if (!File.Exists(versionPath))
            {
                // Missing/unreadable version marker on reboot is not proof cache
                // contents are invalid; never wipe valid embedded_v2_/track_ files.
                WinUiAppPaths.AtomicWriteAllText(versionPath, TrackArtworkCacheVersion);
                return;
            }
            if (string.Equals(WinUiAppPaths.ReadAllTextShared(versionPath).Trim(), TrackArtworkCacheVersion, StringComparison.Ordinal))
                return;

            // Only an explicitly readable, mismatched old version permits reset.
            // Preserve valid embedded_v2_ cache payloads regardless.
            var embeddedV2Protected = Directory.EnumerateFiles(_diskCache.BaseDirectory)
                .Where(file => Path.GetFileName(file).StartsWith("embedded_v2_", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (embeddedV2Protected.Length == 0)
            {
                foreach (string file in Directory.EnumerateFiles(_diskCache.BaseDirectory))
                    File.Delete(file);
                foreach (string file in Directory.EnumerateFiles(_diskCache.TempDirectory))
                    File.Delete(file);
                foreach (var record in _database.GetAllAlbumArtRecords())
                    _database.DeleteAlbumArtRecord(record.NormalizedTrackPath);
            }
            WinUiAppPaths.AtomicWriteAllText(versionPath, TrackArtworkCacheVersion);
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Could not reset the WinUI artwork cache: {ex}");
        }
    }

    private string? FindArtistCachePath(string key)
    {
        string path = Path.Combine(_artistCacheDirectory, key + ".jpg");
        if (File.Exists(path)) return path;
        string compact = key.Replace("_", string.Empty);
        var legacy = Path.Combine(_artistCacheDirectory, compact + ".jpg");
        return compact != key && File.Exists(legacy) ? legacy : null;
    }

    private static string GetFileIdentity(string path)
    {
        try { var info = new FileInfo(path); return $"{SourceIdentity.NormalizePath(path)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"; }
        catch { return SourceIdentity.NormalizePath(path); }
    }

    private static string GetTrackCacheKey(string normalizedTrackPath)
        => "track_" + SourceIdentity.ComputeSha256(Encoding.UTF8.GetBytes(normalizedTrackPath));

    private static bool IsImagePath(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".gif";

    private static bool IsAudioPath(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".mp3" or ".flac" or ".m4a" or ".aac" or ".wav" or ".ogg" or ".wma" or ".opus" or ".aiff" or ".ape" or ".ac3";

    private static bool IsImageMime(string? mime)
        => !string.IsNullOrWhiteSpace(mime) && mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private bool TryGetMemory(string key, out BitmapImage? image)
    {
        lock (_memoryGate)
        {
            if (_memory.TryGetValue(key, out var entry)) { _lru.Remove(entry.Node); _lru.AddFirst(entry.Node); image = entry.Image; return true; }
        }
        image = null; return false;
    }

    private void PutMemory(string key, BitmapImage image)
    {
        long size = _decodedDimensions.TryGetValue(image, out var dimensions)
            ? Math.Max(1, dimensions.Width) * (long)Math.Max(1, dimensions.Height) * 4
            : 1024L * 1024 * 4;
        lock (_memoryGate)
        {
            if (_memory.Remove(key, out var previous)) { _lru.Remove(previous.Node); _memoryBytes -= previous.Bytes; }
            var node = _lru.AddFirst(key); _memory[key] = new MemoryEntry(image, size, node); _memoryBytes += size;
            while (_memoryBytes > MemoryBudgetBytes && _lru.Last is { } last)
            {
                _lru.RemoveLast(); if (_memory.Remove(last.Value, out var victim)) _memoryBytes -= victim.Bytes;
            }
        }
    }

    private void RemoveMemoryPrefix(string prefix)
    {
        lock (_memoryGate)
        {
            foreach (string key in _memory.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray())
                if (_memory.Remove(key, out var entry)) { _lru.Remove(entry.Node); _memoryBytes -= entry.Bytes; }
        }
    }

    // Medium widened to 480: card slots routinely exceed 320px on wide
    // windows, and a FLIP scale-up of an undersized decode looks pixelated.
    private static int PixelWidth(ImageQuality quality) => quality switch { ImageQuality.Thumbnail => 96, ImageQuality.Small => 176, ImageQuality.Medium => 480, ImageQuality.Large => 640, _ => 1024 };
    private static bool IsPng(byte[] data) => data.Length >= 4 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47;
    private static bool IsHttpUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
    private static bool IsInvalidArtist(string artist) => string.IsNullOrWhiteSpace(artist) || artist.Trim().Length <= 2 || Regex.IsMatch(artist.Trim(), "^\\d+$") || new[] { "unknown", "<unknown>", "unknown artist", "various artists", "various", "none", "n/a", ".misc", "instrumental", "soundtrack" }.Contains(artist.Trim(), StringComparer.OrdinalIgnoreCase);
    private static string NormalizeArtistKey(string artist)
    {
        string key = artist.Trim().ToLowerInvariant();
        key = Regex.Replace(key, @"\s*feat\.? .*?$|\s*ft\.? .*?$|\s*,.*$|\s*&.*$", string.Empty, RegexOptions.IgnoreCase);
        key = Regex.Replace(key, @"[^a-z0-9\u0600-\u06FF\s]", string.Empty);
        return Regex.Replace(key, @"\s+", "_").Trim('_');
    }
    private static string CleanArtistName(string name) => Regex.Replace(name.Trim(), @"\s*(feat\.?|ft\.?|vs\.?)\s.*$|\s*[\(\[].*?[\)\]]|\s*[, &].*$", string.Empty, RegexOptions.IgnoreCase).Trim();
    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel(); _http.Dispose(); _scheduler.Dispose(); _lifetime.Dispose(); ClearMemoryCache();
    }
}

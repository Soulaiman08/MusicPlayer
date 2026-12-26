using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging;
using MusicPlayer.Database;
using MusicPlayer.Models;
using MusicPlayer.Utilities;

namespace MusicPlayer.ImageLoading;

public sealed class AlbumArtProvider
{
    private static readonly string[] SidecarNames =
    {
        "cover.jpg", "folder.jpg", "front.jpg", "album.jpg",
        "cover.png", "folder.png", "front.png", "album.png"
    };

    private readonly ImageDiskCache _diskCache;
    private readonly ImageMemoryCache _memoryCache;
    private readonly ImageLoadScheduler _scheduler;
    private readonly DatabaseService? _databaseService;
    private readonly ILogger? _logger;
    private readonly SingleFlightCoordinator<ImageSource> _singleFlight = new();

    public AlbumArtProvider(
        ImageDiskCache diskCache,
        ImageMemoryCache memoryCache,
        ImageLoadScheduler scheduler,
        DatabaseService? databaseService = null,
        ILogger? logger = null)
    {
        _diskCache = diskCache;
        _memoryCache = memoryCache;
        _scheduler = scheduler;
        _databaseService = databaseService;
        _logger = logger;
    }

    public ImageSource? TryGetFromMemory(string? trackPath, ImageQuality quality)
    {
        if (string.IsNullOrWhiteSpace(trackPath)) return null;
        string normPath = SourceIdentity.NormalizePath(trackPath);
        if (_memoryCache.TryGet(normPath, ImageKind.AlbumArt, quality, out var cached) && cached != null)
        {
            return cached;
        }
        return null;
    }

    public async Task<ImageSource?> GetOrLoadAlbumArtAsync(
        MusicTrack? track,
        string? filePath,
        ImageQuality quality,
        ImagePriority priority,
        CancellationToken cancellationToken = default,
        bool embeddedOnly = false,
        int decodePixelWidth = 0)
    {
        string? sourcePath = embeddedOnly
            ? ResolveEmbeddedOnlySourcePath(track)
            : ResolveSourcePath(track, filePath);
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;

        string normPath = SourceIdentity.NormalizePath(sourcePath);
        int effectiveDecodePixelWidth = decodePixelWidth > 0 ? decodePixelWidth : 0;
        string memoryKey = embeddedOnly
            ? BuildEmbeddedOnlyMemoryKey(normPath, track, sourcePath, effectiveDecodePixelWidth, (int)quality)
            : normPath;

        if (_memoryCache.TryGet(memoryKey, ImageKind.AlbumArt, quality, out var memCached) && memCached != null)
        {
            ImageDecodeMetrics.RecordMemoryHit();
            return memCached;
        }
        ImageDecodeMetrics.RecordMemoryMiss();

        string flightKey = $"{memoryKey}:{(int)quality}:embeddedOnly={embeddedOnly}:width={effectiveDecodePixelWidth}";
        ImageDecodeMetrics.RecordSingleFlightRequest();
        return await _singleFlight.RunOrJoinAsync(
            flightKey,
            ct => LoadAndCacheArtAsync(
                track, sourcePath, normPath, quality, priority, ct,
                embeddedOnly, effectiveDecodePixelWidth, memoryKey),
            cancellationToken).ConfigureAwait(false);
    }

    public ImageSource? TryGetEmbeddedOnlyFromMemory(
        MusicTrack? track,
        ImageQuality quality,
        int decodePixelWidth)
    {
        string? sourcePath = NormalizeEmbeddedOnlyTrackPath(track);
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;

        string normPath = SourceIdentity.NormalizePath(sourcePath);
        string memoryKey = BuildEmbeddedOnlyMemoryKey(
            normPath, track, sourcePath, decodePixelWidth > 0 ? decodePixelWidth : 0, (int)quality, probeFile: false);
        return _memoryCache.TryGet(memoryKey, ImageKind.AlbumArt, quality, out var cached)
            ? cached
            : null; // memory-only: never opens the audio file or touches TagLib
    }

    private async Task<ImageSource?> LoadAndCacheArtAsync(
        MusicTrack? track,
        string sourcePath,
        string normPath,
        ImageQuality quality,
        ImagePriority priority,
        CancellationToken cancellationToken,
        bool embeddedOnly = false,
        int decodePixelWidth = 0,
        string? memoryKey = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string cacheKey = string.IsNullOrWhiteSpace(memoryKey) ? normPath : memoryKey!;

        if (_databaseService != null)
        {
            var record = _databaseService.GetAlbumArtRecord(normPath);
            bool sourceExists = File.Exists(sourcePath);
            bool sourceUnchanged = false;
            if (sourceExists && record != null)
            {
                try
                {
                    var fi = new FileInfo(sourcePath);
                    sourceUnchanged = record.FileSizeBytes == fi.Length && record.LastModifiedUtcTicks == fi.LastWriteTimeUtc.Ticks;
                }
                catch { }
            }

            bool cacheSourceUsable = embeddedOnly
                ? sourceUnchanged && sourceExists
                : sourceUnchanged || !sourceExists;
            bool sourceKindAllowed = !embeddedOnly || record?.SourceKind == (int)SourceKind.Embedded;

            if (record != null && cacheSourceUsable)
            {
                if (!record.HasArtwork)
                {
                    if (!embeddedOnly) return null;
                }
                else if (sourceKindAllowed && !string.IsNullOrEmpty(record.ContentHash))
                {
                    string? diskFile = null;
                    if (_diskCache.TryGetValidCachedFile(record.ContentHash, ImageQuality.Full, out var fullCachedFile) && fullCachedFile != null)
                        diskFile = fullCachedFile;
                    else if (_diskCache.TryGetValidCachedFile(record.ContentHash, quality, out var legacyFile) && legacyFile != null)
                        diskFile = legacyFile;

                    if (diskFile != null)
                    {
                        ImageDecodeMetrics.RecordDiskHit();
                        var decodedFromDisk = await _scheduler.ScheduleAsync(
                            OperationType.ImageDecode,
                            priority,
                            _ => Task.FromResult(ImageDecoder.DecodeFromFile(diskFile, quality, normPath, decodePixelWidth)),
                            cancellationToken).ConfigureAwait(false);

                        if (decodedFromDisk != null)
                        {
                            _memoryCache.Set(cacheKey, ImageKind.AlbumArt, quality, decodedFromDisk);
                            return decodedFromDisk;
                        }
                    }
                    else
                    {
                        ImageDecodeMetrics.RecordDiskMiss();
                    }
                }
            }
        }

        ExtractedArt? extracted = await _scheduler.ScheduleAsync(
            OperationType.TagLibExtraction,
            priority,
            ct => Task.FromResult(embeddedOnly
                ? ExtractEmbeddedArtwork(sourcePath, ct)
                : ExtractArtwork(sourcePath, track, ct)),
            cancellationToken).ConfigureAwait(false);

        if (extracted == null || extracted.RawBytes == null || extracted.RawBytes.Length == 0)
        {
            if (_databaseService != null && File.Exists(sourcePath) && !embeddedOnly)
            {
                try
                {
                    var fi = new FileInfo(sourcePath);
                    _databaseService.UpsertAlbumArtRecord(new AlbumArtRecord
                    {
                        NormalizedTrackPath = normPath,
                        TrackId = track?.Id ?? 0,
                        FileSizeBytes = fi.Length,
                        LastModifiedUtcTicks = fi.LastWriteTimeUtc.Ticks,
                        HasArtwork = false,
                        SchemaVersion = 4,
                        LastVerifiedUtcTicks = DateTime.UtcNow.Ticks
                    });
                }
                catch { }
            }
            return null;
        }

        string contentHash = SourceIdentity.ComputeSha256(extracted.RawBytes);
        bool isPng = IsPngBytes(extracted.RawBytes);

        var decoded = await _scheduler.ScheduleAsync(
            OperationType.ImageDecode,
            priority,
            _ => Task.FromResult(ImageDecoder.Decode(extracted.RawBytes, quality, normPath, decodePixelWidth)),
            cancellationToken).ConfigureAwait(false);

        if (decoded != null)
        {
            _memoryCache.Set(cacheKey, ImageKind.AlbumArt, quality, decoded);

            try
            {
                string? fullSavedPath = await _diskCache.SaveAtomicAsync(
                    contentHash, ImageQuality.Full, extracted.RawBytes, isPng,
                    metadataText: $"{DateTime.UtcNow.Ticks}|{extracted.RawBytes.Length}|{extracted.Kind}",
                    cancellationToken: cancellationToken).ConfigureAwait(false);

                if (_databaseService != null && File.Exists(sourcePath))
                {
                    var fi = new FileInfo(sourcePath);
                    var existingRec = _databaseService.GetAlbumArtRecord(normPath);
                    var rec = existingRec ?? new AlbumArtRecord
                    {
                        NormalizedTrackPath = normPath,
                        TrackId = track?.Id ?? 0,
                    };

                    rec.FileSizeBytes = fi.Length;
                    rec.LastModifiedUtcTicks = fi.LastWriteTimeUtc.Ticks;
                    rec.ContentHash = contentHash;
                    rec.SourceKind = embeddedOnly ? (int)SourceKind.Embedded : (int)extracted.Kind;
                    rec.SourceArtPath = embeddedOnly ? sourcePath : extracted.SourceArtPath;
                    rec.HasArtwork = true;
                    rec.SchemaVersion = 4;
                    rec.LastVerifiedUtcTicks = DateTime.UtcNow.Ticks;

                    if (fullSavedPath != null) rec.FullPath = fullSavedPath;

                    _databaseService.UpsertAlbumArtRecord(rec);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Disk cache or DB save failed for {Hash}", contentHash);
            }

            return decoded;
        }

        return null;
    }

    public async Task<string?> GetCachedArtFilePathAsync(
        MusicTrack? track,
        string? filePath,
        CancellationToken cancellationToken = default)
    {
        string? sourcePath = ResolveSourcePath(track, filePath);
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;

        string normPath = SourceIdentity.NormalizePath(sourcePath);

        // Check DB first
        if (_databaseService != null)
        {
            var record = _databaseService.GetAlbumArtRecord(normPath);
            bool sourceExists = File.Exists(sourcePath);
            bool sourceUnchanged = false;
            if (sourceExists && record != null)
            {
                try
                {
                    var fi = new FileInfo(sourcePath);
                    sourceUnchanged = record.FileSizeBytes == fi.Length && record.LastModifiedUtcTicks == fi.LastWriteTimeUtc.Ticks;
                }
                catch { }
            }

            if (record != null && (sourceUnchanged || !sourceExists) && record.HasArtwork)
            {
                if (!string.IsNullOrEmpty(record.MediumPath) && File.Exists(record.MediumPath))
                    return record.MediumPath;
                if (!string.IsNullOrEmpty(record.FullPath) && File.Exists(record.FullPath))
                    return record.FullPath;
                if (!string.IsNullOrEmpty(record.ThumbnailPath) && File.Exists(record.ThumbnailPath))
                    return record.ThumbnailPath;

                if (!string.IsNullOrEmpty(record.ContentHash))
                {
                    if (_diskCache.TryGetValidCachedFile(record.ContentHash, ImageQuality.Medium, out var medFile))
                        return medFile;
                    if (_diskCache.TryGetValidCachedFile(record.ContentHash, ImageQuality.Full, out var fullFile))
                        return fullFile;
                }
            }
        }

        // Otherwise extract and save
        var art = await GetOrLoadAlbumArtAsync(track, sourcePath, ImageQuality.Medium, ImagePriority.Playback, cancellationToken).ConfigureAwait(false);
        if (art != null && _databaseService != null)
        {
            var record = _databaseService.GetAlbumArtRecord(normPath);
            if (record?.MediumPath != null && File.Exists(record.MediumPath))
                return record.MediumPath;
            if (record?.ContentHash != null && _diskCache.TryGetValidCachedFile(record.ContentHash, ImageQuality.Medium, out var p))
                return p;
        }

        return null;
    }

    public void InvalidateTrack(string? trackPath)
    {
        if (string.IsNullOrWhiteSpace(trackPath)) return;
        string normPath = SourceIdentity.NormalizePath(trackPath);
        _memoryCache.RemoveAllForSource(normPath);
        _databaseService?.DeleteAlbumArtRecord(normPath);
    }

    private static string? NormalizeEmbeddedOnlyTrackPath(MusicTrack? track)
    {
        if (string.IsNullOrWhiteSpace(track?.FilePath)) return null;
        string sourcePath;
        try { sourcePath = SourceIdentity.NormalizePath(track.FilePath.Trim()); }
        catch { return null; }
        return IsAudioPath(sourcePath) ? sourcePath : null;
    }

    private static string? ResolveEmbeddedOnlySourcePath(MusicTrack? track)
    {
        string? sourcePath = NormalizeEmbeddedOnlyTrackPath(track);
        return sourcePath != null && File.Exists(sourcePath) ? sourcePath : null;
    }

    private static string BuildEmbeddedOnlyMemoryKey(
        string normalizedTrackPath,
        MusicTrack? track,
        string sourcePath,
        int decodePixelWidth,
        int quality,
        bool probeFile = true)
    {
        // Prefer persisted metadata so the synchronous probe does no disk stat.
        long fileSize = track?.FileSize ?? 0;
        long lastModifiedUtcTicks = track is { DateModified: > 0 }
            ? DateTimeOffset.FromUnixTimeSeconds(track.DateModified).UtcTicks
            : 0;
        if ((fileSize <= 0 || lastModifiedUtcTicks <= 0) && probeFile)
        {
            try
            {
                var info = new FileInfo(sourcePath);
                if (info.Exists)
                {
                    fileSize = info.Length;
                    lastModifiedUtcTicks = info.LastWriteTimeUtc.Ticks;
                }
            }
            catch { }
        }

        return $"{normalizedTrackPath}|{fileSize}|{lastModifiedUtcTicks}|embeddedOnly|{decodePixelWidth}|{quality}";
    }

    internal static ExtractedArt? ExtractEmbeddedArtwork(string sourcePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || !IsAudioPath(sourcePath))
            return null;

        try
        {
            using var tagFile = TagLib.File.Create(sourcePath);
            TagLib.IPicture? best = null;
            foreach (var picture in tagFile.Tag.Pictures)
            {
                ct.ThrowIfCancellationRequested();
                if (picture.Data.Data == null || picture.Data.Data.Length == 0) continue;
                if (!IsImageMime(picture.MimeType)) continue;

                if (picture.Type == TagLib.PictureType.FrontCover)
                {
                    best = picture;
                    break;
                }
                best ??= picture;
            }

            if (best?.Data.Data == null || best.Data.Data.Length == 0) return null;
            return new ExtractedArt(best.Data.Data, SourceKind.Embedded, sourcePath);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    public static string? ResolveSourcePath(MusicTrack? track, string? filePath)
    {
        if (!string.IsNullOrWhiteSpace(track?.AlbumArtPath) && File.Exists(track.AlbumArtPath))
            return track.AlbumArtPath;

        if (!string.IsNullOrWhiteSpace(filePath) && File.Exists(filePath))
            return filePath;

        if (!string.IsNullOrWhiteSpace(track?.FilePath) && File.Exists(track.FilePath))
            return track.FilePath;

        if (!string.IsNullOrWhiteSpace(track?.AlbumArtPath))
            return track.AlbumArtPath;

        return filePath ?? track?.FilePath;
    }

    internal sealed record ExtractedArt(byte[] RawBytes, SourceKind Kind, string? SourceArtPath);

    internal static ExtractedArt? ExtractArtwork(string sourcePath, MusicTrack? track, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(sourcePath)) return null;

        ImageDecodeMetrics.RecordExtraction(ImageDecodeMetrics.CompactKey(sourcePath));
        long extractStart = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            // 1. Check external image path
            if (File.Exists(sourcePath) && IsImagePath(sourcePath))
            {
                try
                {
                    var bytes = MusicPlayer.Utilities.AtomicFile.ReadAllBytesShared(sourcePath);
                    if (bytes.Length > 0) return new ExtractedArt(bytes, SourceKind.External, sourcePath);
                }
                catch { }
            }

            // 2. Check embedded tags in audio file
            if (File.Exists(sourcePath) && IsAudioPath(sourcePath))
            {
                try
                {
                    using var tagFile = TagLib.File.Create(sourcePath);

                    // Two-pass selection: skip non-image frames (e.g. C2PA manifests with MIME
                    // "application/c2pa" that TagLib exposes as PictureType.NotAPicture).
                    // Pass 1: FrontCover with an image/* MIME — best possible match.
                    // Pass 2: any picture with an image/* MIME — fallback for unlabeled art.
                    TagLib.IPicture? best = null;
                    foreach (var picture in tagFile.Tag.Pictures)
                    {
                        if (picture.Data.Data == null || picture.Data.Data.Length == 0) continue;
                        if (!IsImageMime(picture.MimeType)) continue; // skip C2PA, PDF, etc.

                        if (picture.Type == TagLib.PictureType.FrontCover)
                        {
                            best = picture;
                            break; // perfect match, stop immediately
                        }
                        best ??= picture; // remember first valid image as fallback
                    }

                    if (best != null)
                        return new ExtractedArt(best.Data.Data!, SourceKind.Embedded, sourcePath);
                }
                catch { }
            }

            // 3. Check sidecar images in track folder
            try
            {
                string? dir = Path.GetDirectoryName(sourcePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    foreach (var sidecarName in SidecarNames)
                    {
                        string sidecarPath = Path.Combine(dir, sidecarName);
                        if (File.Exists(sidecarPath))
                        {
                            var bytes = MusicPlayer.Utilities.AtomicFile.ReadAllBytesShared(sidecarPath);
                            if (bytes.Length > 0) return new ExtractedArt(bytes, SourceKind.Sidecar, sidecarPath);
                        }
                    }
                }
            }
            catch { }

            return null;
        }
        finally
        {
            ImageDecodeMetrics.RecordPhase("extract", System.Diagnostics.Stopwatch.GetTimestamp() - extractStart);
        }
    }

    private static bool IsImagePath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAudioPath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".flac", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".aac", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".wma", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".opus", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".aiff", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ape", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".ac3", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns true when the MIME type is an image/* type.
    /// Rejects non-image frames such as C2PA manifests ("application/c2pa"),
    /// PDF attachments, and any other embedded binary that isn't a rendered image.
    /// </summary>
    private static bool IsImageMime(string? mime)
        => !string.IsNullOrEmpty(mime) &&
           mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    private static bool IsPngBytes(byte[] bytes)
    {
        return bytes.Length >= 4 &&
               bytes[0] == 0x89 &&
               bytes[1] == 0x50 &&
               bytes[2] == 0x4E &&
               bytes[3] == 0x47;
    }
}

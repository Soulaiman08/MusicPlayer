using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MusicPlayer.Database;
using MusicPlayer.Models;

namespace MusicPlayer.ImageLoading;

/// <summary>
/// Platform-agnostic artwork payload containing either a cached file path on disk
/// or raw encoded image bytes (JPEG/PNG) without any UI framework dependency.
/// </summary>
public sealed record ArtworkData(string? CachedFilePath, byte[]? RawBytes)
{
    public bool HasData => !string.IsNullOrEmpty(CachedFilePath) || (RawBytes != null && RawBytes.Length > 0);
}

/// <summary>
/// Resolves track/album artwork into platform-agnostic file paths or raw byte arrays
/// using <see cref="ImageDiskCache"/>, <see cref="DatabaseService"/>, and TagLib metadata.
/// </summary>
public interface IAlbumArtPathResolver
{
    Task<ArtworkData?> ResolveAlbumArtAsync(
        MusicTrack? track,
        string? filePath,
        ImageQuality quality = ImageQuality.Thumbnail,
        CancellationToken cancellationToken = default);
}

public sealed class AlbumArtPathResolver : IAlbumArtPathResolver
{
    private static readonly string[] SidecarNames =
    {
        "cover.jpg", "folder.jpg", "front.jpg", "album.jpg",
        "cover.png", "folder.png", "front.png", "album.png"
    };

    private readonly ImageDiskCache _diskCache;
    private readonly DatabaseService? _databaseService;

    public AlbumArtPathResolver(ImageDiskCache diskCache, DatabaseService? databaseService = null)
    {
        _diskCache = diskCache;
        _databaseService = databaseService;
    }

    public Task<ArtworkData?> ResolveAlbumArtAsync(
        MusicTrack? track,
        string? filePath,
        ImageQuality quality = ImageQuality.Thumbnail,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (track != null && !string.IsNullOrWhiteSpace(track.AlbumArtPath) && File.Exists(track.AlbumArtPath))
                return new ArtworkData(track.AlbumArtPath, null);

            string? sourcePath = !string.IsNullOrWhiteSpace(filePath)
                ? filePath
                : track?.FilePath;
            if (string.IsNullOrWhiteSpace(sourcePath))
                return null;

            string normPath = SourceIdentity.NormalizePath(sourcePath);

            // 1. Check persisted AlbumArtRecord / ImageDiskCache by content hash
            if (_databaseService != null)
            {
                var record = _databaseService.GetAlbumArtRecord(normPath);
                if (record != null)
                {
                    if (!record.HasArtwork)
                        return null;

                    if (!string.IsNullOrEmpty(record.ContentHash))
                    {
                        if (_diskCache.TryGetValidCachedFile(record.ContentHash, ImageQuality.Full, out string? cachedPath) ||
                            _diskCache.TryGetValidCachedFile(record.ContentHash, quality, out cachedPath))
                        {
                            return new ArtworkData(cachedPath, null);
                        }
                    }
                }
            }

            // 2. Check sidecar cover image in track directory
            string? dir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                foreach (var sidecar in SidecarNames)
                {
                    string candidate = Path.Combine(dir, sidecar);
                    if (File.Exists(candidate))
                        return new ArtworkData(candidate, null);
                }
            }

            // 3. Extract embedded artwork bytes from audio tags via TagLib
            if (File.Exists(sourcePath))
            {
                try
                {
                    using var tagFile = TagLib.File.Create(sourcePath);
                    var pic = tagFile.Tag.Pictures is { Length: > 0 } ? tagFile.Tag.Pictures[0] : null;
                    if (pic?.Data?.Data is { Length: > 0 } bytes)
                        return new ArtworkData(null, bytes);
                }
                catch
                {
                    // Ignore corrupt or unsupported tags
                }
            }

            return null;
        }, cancellationToken);
    }
}

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MusicPlayer.Database;
using MusicPlayer.Models;
using MusicPlayer.Utilities;

namespace MusicPlayer.ImageLoading;

public sealed class ImageLoadingCoordinator : IDisposable
{
    private readonly ImageDiskCache _albumArtDiskCache;
    private readonly ImageMemoryCache _memoryCache;
    private readonly ImageLoadScheduler _scheduler;
    private readonly AlbumArtProvider _albumArtProvider;
    private readonly ArtistImageProvider _artistImageProvider;
    private readonly DatabaseService? _databaseService;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private ImageSource? _defaultArt;
    private static volatile bool _scrollingActive;
    private bool _disposed;
    private Timer? _metricsTimer;

    public static ImageLoadingCoordinator? Instance { get; internal set; }

    public ImageLoadingCoordinator(
        DatabaseService? databaseService = null,
        ILogger? logger = null)
    {
        _databaseService = databaseService;
        _logger = logger;

        string baseArtCache = AppPaths.AlbumArtCachePath;
        _albumArtDiskCache = new ImageDiskCache(baseArtCache, logger);
        _memoryCache = new ImageMemoryCache(128 * 1024 * 1024); // 128 MB: keeps 512+ 64×64 track thumbnails resident
        _scheduler = new ImageLoadScheduler(logger);

        _albumArtProvider = new AlbumArtProvider(
            _albumArtDiskCache,
            _memoryCache,
            _scheduler,
            databaseService,
            logger);

        _artistImageProvider = new ArtistImageProvider(
            _memoryCache,
            _scheduler,
            logger);

        Instance = this;

        StartMetricsTimer();
    }

    /// <summary>
    /// Emits the image-pipeline counters to the log while a performance run is
    /// active. The counters themselves are always on; only the periodic dump is
    /// gated, so a normal session pays nothing but the increments.
    /// </summary>
    private void StartMetricsTimer()
    {
        if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") != "1")
            return;

        try
        {
            _metricsTimer = new Timer(_ => DumpMetrics(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
        catch { }
    }

    private void DumpMetrics()
    {
        try
        {
            if (_disposed) return;
            LogHelper.LogInfo(ImageDecodeMetrics.FormatSnapshot());

            var duplicates = ImageDecodeMetrics.GetDuplicateDecodes(5);
            if (duplicates.Count > 0)
            {
                var sb = new System.Text.StringBuilder("PERF-IMAGE-DUP");
                foreach (var d in duplicates)
                {
                    sb.Append(' ').Append(d.Source).Append(' ').Append(d.Rendition).Append('=').Append(d.Count);
                }
                LogHelper.LogInfo(sb.ToString());
            }
        }
        catch { }
    }

    public AlbumArtProvider AlbumArt => _albumArtProvider;
    public ArtistImageProvider ArtistImages => _artistImageProvider;
    public ImageMemoryCache MemoryCache => _memoryCache;
    public ImageDiskCache DiskCache => _albumArtDiskCache;
    public ImageLoadScheduler Scheduler => _scheduler;

    public static bool ScrollingActive => _scrollingActive;

    public void SetScrollingActive(bool active)
    {
        _scrollingActive = active;
    }

    public ImageSource? TryGetAlbumArt(MusicTrack? track, ImageQuality quality)
    {
        string? path = AlbumArtProvider.ResolveSourcePath(track, null);
        return _albumArtProvider.TryGetFromMemory(path, quality);
    }

    public ImageSource? TryGetAlbumArt(string? path, ImageQuality quality)
    {
        return _albumArtProvider.TryGetFromMemory(path, quality);
    }

    public Task<ImageSource?> LoadAlbumArtAsync(
        MusicTrack? track,
        string? path,
        ImageQuality quality,
        ImagePriority priority,
        CancellationToken cancellationToken = default,
        bool embeddedOnly = false,
        int decodePixelWidth = 0)
    {
        if (_disposed) return Task.FromResult<ImageSource?>(null);
        return _albumArtProvider.GetOrLoadAlbumArtAsync(
            track, path, quality, priority, cancellationToken, embeddedOnly, decodePixelWidth);
    }

    public ImageSource? TryGetEmbeddedTrackArt(MusicTrack? track, ImageQuality quality, int decodePixelWidth)
    {
        if (_disposed) return null;
        return _albumArtProvider.TryGetEmbeddedOnlyFromMemory(track, quality, decodePixelWidth);
    }

    public Task<string?> GetCachedArtFilePathAsync(
        MusicTrack? track,
        string? path,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.FromResult<string?>(null);
        return _albumArtProvider.GetCachedArtFilePathAsync(track, path, cancellationToken);
    }

    public ImageSource? TryGetArtistImage(string artist, bool isHighRes)
    {
        return _artistImageProvider.TryGetFromMemory(artist, isHighRes);
    }

    public BitmapSource? TryGetPermanentArtistArtwork(string artist)
        => _artistImageProvider.TryGetPermanentArtistArtwork(artist);

    public void RememberArtistArtwork(string artist, ImageSource? image)
        => _artistImageProvider.RememberArtistArtwork(artist, image);

    public Task<ImageSource?> LoadArtistImageAsync(
        string artist,
        bool isHighRes,
        ImagePriority priority,
        CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.FromResult<ImageSource?>(null);
        return _artistImageProvider.GetOrLoadArtistImageAsync(artist, isHighRes, priority, cancellationToken);
    }

    public Task<string?> GetOrFetchArtistImagePathAsync(string artist, CancellationToken cancellationToken = default)
    {
        if (_disposed) return Task.FromResult<string?>(null);
        return _artistImageProvider.GetOrFetchArtistImagePathAsync(artist, cancellationToken);
    }

    public ImageSource GetDefaultAlbumArt()
    {
        if (_defaultArt != null) return _defaultArt;
        _defaultArt = CreateDefaultArt();
        return _defaultArt;
    }

    private static ImageSource? _frozenDefaultImage;
    private static readonly object _defaultArtLock = new();

    public static ImageSource CreateDefaultArt()
    {
        if (_frozenDefaultImage != null) return _frozenDefaultImage;

        lock (_defaultArtLock)
        {
            if (_frozenDefaultImage != null) return _frozenDefaultImage;

            const int size = 256;
            var group = new DrawingGroup();

            // Full-bleed background: fills the whole square with no rounded
            // corners, so the artwork reaches every edge of its container.
            var bgBrush = new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            bgBrush.Freeze();
            var bgGeom = new RectangleGeometry(new Rect(0, 0, size, size));
            bgGeom.Freeze();
            group.Children.Add(new GeometryDrawing(bgBrush, null, bgGeom));

            // Same music-note glyph as the app logo (Icon.Songs in Themes/Icons.xaml).
            // Keep this path byte-for-byte identical to that resource so the
            // default artwork always mirrors the brand mark.
            var iconGeometry = Geometry.Parse(
                "M18.85,2.00 L9.54,3.74 L8.76,4.34 L8.64,17.20 L7.44,16.83 L6.35,16.83 L5.39,17.08 L4.13,17.98 L3.65,18.94 L3.65,19.84 L4.13,20.86 L4.91,21.52 L6.41,22.00 L7.32,22.00 L8.64,21.64 L9.72,20.74 L10.08,19.96 L10.14,9.09 L10.62,8.43 L18.07,6.80 L18.79,7.05 L18.85,15.03 L17.83,14.67 L16.38,14.67 L15.00,15.21 L14.04,16.29 L13.86,17.62 L14.16,18.40 L14.82,19.12 L16.38,19.78 L17.29,19.84 L18.67,19.54 L19.33,19.18 L20.05,18.40 L20.35,17.62 L20.35,2.96 L19.93,2.24 L19.45,2.00 L18.91,2.00 Z");
            iconGeometry.Freeze();

            var bounds = iconGeometry.Bounds;

            double targetSize = 96.0;
            double scale = targetSize / Math.Max(bounds.Width, bounds.Height);
            double offsetX = (size / 2.0) - (bounds.X + bounds.Width / 2.0) * scale;
            double offsetY = (size / 2.0) - (bounds.Y + bounds.Height / 2.0) * scale;

            var noteBrush = new SolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF));
            noteBrush.Freeze();

            var noteGroup = new DrawingGroup();
            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(scale, scale));
            tg.Children.Add(new TranslateTransform(offsetX, offsetY));
            tg.Freeze();
            noteGroup.Transform = tg;
            noteGroup.Children.Add(new GeometryDrawing(noteBrush, null, iconGeometry));
            group.Children.Add(noteGroup);

            // Stay vector-based so the logo glyph stays razor sharp at every
            // size (the full player scales it up to ~560px).
            var drawingImage = new DrawingImage(group);
            drawingImage.Freeze();
            _frozenDefaultImage = drawingImage;
            return drawingImage;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (ReferenceEquals(Instance, this))
        {
            Instance = null;
        }

        try { _metricsTimer?.Dispose(); } catch { }
        try { _metricsTimer = null; } catch { }

        try { _lifetimeCts.Cancel(); } catch { }

        _scheduler.Dispose();
        _artistImageProvider.Dispose();
        _memoryCache.Clear();
        _lifetimeCts.Dispose();

        try
        {
            _albumArtDiskCache.CleanOldTempFiles(TimeSpan.FromMinutes(5));
        }
        catch { }
    }
}


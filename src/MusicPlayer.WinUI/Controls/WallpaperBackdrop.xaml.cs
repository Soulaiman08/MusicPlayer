using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MusicPlayer.WinUI.Appearance;
using Windows.Foundation;

namespace MusicPlayer.WinUI.Controls;

public sealed partial class WallpaperBackdrop : UserControl
{
    private sealed class SurfaceEntry(CanvasBitmap bitmap, long bytes, long stamp)
    {
        public CanvasBitmap Bitmap { get; } = bitmap;
        public long Bytes { get; } = bytes;
        public long Stamp { get; set; } = stamp;
    }

    private const long SurfaceCacheBudget = 384L * 1024 * 1024;
    private readonly Dictionary<string, SurfaceEntry> _surfaceCache = new(StringComparer.OrdinalIgnoreCase);
    private ThemeService? _themeService;
    private CancellationTokenSource? _loadCancellation;
    private CanvasBitmap? _activeBitmap;
    private CanvasBitmap? _previewBitmap;
    private CanvasRenderTarget? _blurredSurface;
    private GaussianBlurEffect? _blurEffect;
    private string? _path;
    private int _blur;
    private int _dim;
    private string? _settingsKey;
    private long _cacheBytes;
    private long _cacheStamp;
    private int _preloadIndex;
    private bool _isInteractiveResize;

    public double WallpaperLuminance { get; private set; } = 0.58;
    public event EventHandler? WallpaperLuminanceChanged;

    public Border Tint => BackdropTint;

    public WallpaperBackdrop()
    {
        InitializeComponent();
        Loaded += Backdrop_Loaded;
        Unloaded += Backdrop_Unloaded;
        SizeChanged += (_, args) =>
        {
            if (!_isInteractiveResize && args.NewSize.Width > 0 && args.NewSize.Height > 0)
                WallpaperCanvas.Invalidate();
        };
    }

    public void SetInteractiveResize(bool active)
    {
        if (_isInteractiveResize == active) return;
        _isInteractiveResize = active;
        if (!active && ActualWidth > 0 && ActualHeight > 0)
            WallpaperCanvas.Invalidate();
    }

    public Task<CanvasBitmap> GetCachedSurfaceAsync(string path, CancellationToken token)
        => GetOrLoadSurfaceAsync(path, token);

    public void SetPreviewSurface(CanvasBitmap bitmap)
    {
        _previewBitmap = bitmap;
    }

    public void SetThemeService(ThemeService? service)
    {
        if (ReferenceEquals(_themeService, service)) return;
        if (IsLoaded) UnsubscribeThemeService();
        _themeService = service;
        if (IsLoaded) SubscribeThemeServiceAndRender();
    }

    public void CancelPendingLoad()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
    }

    public void InvalidateWallpaper()
    {
        if (ActualWidth > 0 && ActualHeight > 0)
            WallpaperCanvas.Invalidate();
    }

    private void Backdrop_Loaded(object sender, RoutedEventArgs e)
    {
        SubscribeThemeServiceAndRender();
    }

    private void Backdrop_Unloaded(object sender, RoutedEventArgs e)
    {
        UnsubscribeThemeService();
        CancelPendingLoad();
    }

    private void SubscribeThemeServiceAndRender()
    {
        if (_themeService is null) return;
        _themeService.Changed -= ThemeService_Changed;
        _themeService.Changed += ThemeService_Changed;
        ApplyThemeSettings();
    }

    private void UnsubscribeThemeService()
    {
        if (_themeService is not null) _themeService.Changed -= ThemeService_Changed;
    }

    private void ThemeService_Changed(object? sender, EventArgs e)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(ApplyThemeSettings);
            return;
        }
        ApplyThemeSettings();
    }

    private void ApplyThemeSettings()
    {
        if (_themeService is null) return;
        var settings = _themeService.Settings;
        string? path = _themeService.CurrentWallpaper?.SourcePath;
        string nextKey = $"{path}|{settings.Dim}|{settings.Blur}";
        if (string.Equals(_settingsKey, nextKey, StringComparison.OrdinalIgnoreCase)) return;

        _settingsKey = nextKey;
        _path = path;
        _blur = settings.Blur;
        _dim = settings.Dim;
        BackdropDimOverlay.Opacity = Math.Clamp(_dim / 255d, 0d, 1d);
        UpdateBlurEffect();
        ScheduleWallpaperLoad();
    }

    private void ScheduleWallpaperLoad()
    {
        CancelPendingLoad();
        if (string.IsNullOrWhiteSpace(_path))
        {
            WallpaperFallbackImage.Source = null;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ScheduleWallpaperPreload);
            return;
        }
        try
        {
            WallpaperFallbackImage.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(_path))
            {
                DecodePixelWidth = 1280
            };
        }
        catch
        {
            WallpaperFallbackImage.Source = null;
        }
        var cancellation = new CancellationTokenSource();
        _loadCancellation = cancellation;
        _ = LoadWallpaperAsync(_path, cancellation.Token);
    }

    private async Task LoadWallpaperAsync(string path, CancellationToken token)
    {
        try
        {
            CanvasBitmap bitmap = await GetOrLoadSurfaceAsync(path, token);
            token.ThrowIfCancellationRequested();
            await RunOnDispatcherAsync(() =>
            {
                if (token.IsCancellationRequested || !string.Equals(_path, path, StringComparison.OrdinalIgnoreCase)) return;
                var previous = _activeBitmap;
                _activeBitmap = bitmap;
                WallpaperLuminance = AdaptiveSliderContrast.EstimateLuminance(bitmap);
                WallpaperLuminanceChanged?.Invoke(this, EventArgs.Empty);
                UpdateBlurEffect();
                WallpaperCanvas.Invalidate();
                if (previous is not null && !ReferenceEquals(previous, bitmap)
                    && !_surfaceCache.Values.Any(entry => ReferenceEquals(entry.Bitmap, previous)))
                    previous.Dispose();
                ScheduleWallpaperPreload();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"GPU wallpaper load failed for '{path}': {ex}");
            System.Diagnostics.Debug.WriteLine($"[WallpaperBackdrop] GPU wallpaper load failed for '{path}': {ex}");
        }
    }

    private async Task<CanvasBitmap> GetOrLoadSurfaceAsync(string path, CancellationToken token)
    {
        string key = GetSurfaceCacheKey(path);
        if (_surfaceCache.TryGetValue(key, out var cached))
        {
            cached.Stamp = ++_cacheStamp;
            return cached.Bitmap;
        }

        token.ThrowIfCancellationRequested();
        var bitmap = await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), path);
        long bytes = (long)bitmap.SizeInPixels.Width * bitmap.SizeInPixels.Height * 4;
        if (bytes <= 0 || bytes > SurfaceCacheBudget / 2)
        {
            token.ThrowIfCancellationRequested();
            return bitmap;
        }

        while (_cacheBytes + bytes > SurfaceCacheBudget && _surfaceCache.Count > 0)
        {
            var oldest = _surfaceCache
                .Where(entry => !ReferenceEquals(entry.Value.Bitmap, _activeBitmap)
                    && !ReferenceEquals(entry.Value.Bitmap, _previewBitmap))
                .MinBy(entry => entry.Value.Stamp);
            if (oldest.Value is null) break;
            _cacheBytes -= oldest.Value.Bytes;
            oldest.Value.Bitmap.Dispose();
            _surfaceCache.Remove(oldest.Key);
        }
        _surfaceCache[key] = new SurfaceEntry(bitmap, bytes, ++_cacheStamp);
        _cacheBytes += bytes;
        token.ThrowIfCancellationRequested();
        return bitmap;
    }

    private static string GetSurfaceCacheKey(string path)
    {
        string fullPath = Path.GetFullPath(path);
        var info = new FileInfo(fullPath);
        return $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    private bool _preloadScheduled;

    private void ScheduleWallpaperPreload()
    {
        if (_preloadScheduled) return;
        _preloadScheduled = true;
        _preloadIndex = 0;
        QueueNextWallpaperPreload();
    }

    private void QueueNextWallpaperPreload()
    {
        var wallpapers = _themeService?.Wallpapers;
        if (wallpapers is null || _preloadIndex >= wallpapers.Count) return;
        var path = wallpapers[_preloadIndex++].SourcePath;
        if (string.Equals(path, _path, StringComparison.OrdinalIgnoreCase))
        {
            QueueNextWallpaperPreload();
            return;
        }
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            try { await GetOrLoadSurfaceAsync(path, CancellationToken.None); }
            catch (Exception) { }
            QueueNextWallpaperPreload();
        });
    }

    private void UpdateBlurEffect()
    {
        _blurredSurface?.Dispose();
        _blurredSurface = null;
        if (_activeBitmap is null)
        {
            _blurEffect = null;
            return;
        }

        double radius = Math.Clamp(_blur, 0, 50);
        int boxHalfWidth = radius <= 0 ? 0 : Math.Max(1, (int)Math.Round(radius / 3d));
        if (boxHalfWidth <= 0)
        {
            _blurEffect = null;
            return;
        }

        // The standard deviation of WPF's three box passes is sqrt(r * (r+1));
        // using it as Win2D BlurAmount preserves the original 0..50 strength.
        float amount = (float)Math.Sqrt(boxHalfWidth * (boxHalfWidth + 1d));
        _blurEffect ??= new GaussianBlurEffect
        {
            BorderMode = EffectBorderMode.Hard,
            Optimization = EffectOptimization.Speed
        };
        _blurEffect.Source = _activeBitmap;
        _blurEffect.BlurAmount = amount;

        // Pre-bake the Gaussian blur into an offscreen CanvasRenderTarget once
        // so manual resize (WM_SIZING) only blits a single cached texture instead
        // of re-running a full-screen blur pass on every resize tick.
        try
        {
            float srcW = (float)_activeBitmap.Size.Width;
            float srcH = (float)_activeBitmap.Size.Height;
            float scale = Math.Min(1f, Math.Min(1920f / Math.Max(1f, srcW), 1080f / Math.Max(1f, srcH)));
            float dstW = Math.Max(1f, MathF.Round(srcW * scale));
            float dstH = Math.Max(1f, MathF.Round(srcH * scale));
            var device = CanvasDevice.GetSharedDevice();
            var target = new CanvasRenderTarget(device, dstW, dstH, _activeBitmap.Dpi);
            using (var ds = target.CreateDrawingSession())
            {
                ds.DrawImage(_blurEffect, new Rect(0, 0, dstW, dstH), new Rect(0, 0, srcW, srcH));
            }
            _blurredSurface = target;
        }
        catch
        {
            _blurredSurface?.Dispose();
            _blurredSurface = null;
        }
    }

    private void WallpaperCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var bitmap = _blurredSurface ?? _activeBitmap;
        if (bitmap is null || sender.ActualWidth <= 0 || sender.ActualHeight <= 0) return;

        double targetWidth = sender.ActualWidth;
        double targetHeight = sender.ActualHeight;
        double targetAspect = targetWidth / targetHeight;
        double sourceAspect = bitmap.Size.Width / bitmap.Size.Height;
        Rect sourceRect = sourceAspect > targetAspect
            ? new Rect((bitmap.Size.Width - bitmap.Size.Height * targetAspect) / 2d, 0, bitmap.Size.Height * targetAspect, bitmap.Size.Height)
            : new Rect(0, (bitmap.Size.Height - bitmap.Size.Width / targetAspect) / 2d, bitmap.Size.Width, bitmap.Size.Width / targetAspect);
        var destinationRect = new Rect(0, 0, targetWidth, targetHeight);
        if (_blurredSurface is null && !_isInteractiveResize && _blurEffect is { BlurAmount: > 0 })
            args.DrawingSession.DrawImage(_blurEffect, destinationRect, sourceRect);
        else
            args.DrawingSession.DrawImage(bitmap, destinationRect, sourceRect);
    }

    private Task RunOnDispatcherAsync(Action action)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try { action(); completion.TrySetResult(); }
            catch (Exception ex) { completion.TrySetException(ex); }
        }))
            completion.TrySetException(new InvalidOperationException("The UI dispatcher is shutting down."));
        return completion.Task;
    }
}

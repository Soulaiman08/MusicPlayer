using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MusicPlayer.ImageLoading;
using MusicPlayer.ViewModels;

namespace MusicPlayer.Views.Controls;

/// <summary>Loads artist thumbnails via the centralized ImageLoadingCoordinator.</summary>
public sealed class AsyncArtistImage : Image
{
    public static readonly DependencyProperty ArtistNameProperty = DependencyProperty.Register(
        nameof(ArtistName), typeof(string), typeof(AsyncArtistImage),
        new PropertyMetadata(string.Empty, OnArtistNameChanged));

    private MainViewModel? _viewModel;
    private int _requestVersion;
    private CancellationTokenSource? _requestCts;

    public AsyncArtistImage()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public string ArtistName
    {
        get => (string)GetValue(ArtistNameProperty);
        set => SetValue(ArtistNameProperty, value);
    }

    public bool HasArtistImage => Source is ImageSource;

    internal enum ImageRequestDecision
    {
        Request,
        SkipNoArtist,
        SkipNoViewModel,
        SkipNotLoaded
    }

    /// <summary>
    /// Decides whether an artist thumbnail request may start.
    /// </summary>
    internal static ImageRequestDecision DecideImageRequest(
        string? artist,
        bool hasViewModel,
        bool isLoaded,
        bool isInViewport)
    {
        if (string.IsNullOrWhiteSpace(artist)) return ImageRequestDecision.SkipNoArtist;
        if (!hasViewModel) return ImageRequestDecision.SkipNoViewModel;
        if (!isLoaded) return ImageRequestDecision.SkipNotLoaded;
        _ = isInViewport; // intentionally ignored
        return ImageRequestDecision.Request;
    }

    private static void OnArtistNameChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (AsyncArtistImage)d;
        string? artist = control.ArtistName?.Trim();

        // Permanent-cache fast path: bind the frozen bitmap synchronously
        // without clearing Source first and without any opacity fade.
        if (control.TryGetCachedArtwork(artist) is { } cached)
        {
            control.CancelPendingRequest();
            control.BeginAnimation(OpacityProperty, null);
            control.Opacity = 1.0;
            if (!ReferenceEquals(control.Source, cached)) control.Source = cached;
            control.StoreCachedArtwork(artist, cached);
            return;
        }

        control.ResetForNewArtist();
        control.RequestImage();
    }

    private BitmapSource? TryGetCachedArtwork(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return null;
        if (ImageLoadingCoordinator.Instance?.TryGetPermanentArtistArtwork(artist) is { } permanent)
            return permanent;

        var vm = _viewModel ?? Application.Current?.MainWindow?.DataContext as MainViewModel;
        if (vm != null && vm.ArtistImageCache.TryGetValue(artist, out var cached) && cached is BitmapSource bitmap)
        {
            try
            {
                if (bitmap.CanFreeze && !bitmap.IsFrozen) bitmap.Freeze();
            }
            catch (InvalidOperationException) { return null; }
            return bitmap;
        }
        return null;
    }

    private void StoreCachedArtwork(string? artist, BitmapSource artwork)
    {
        if (string.IsNullOrWhiteSpace(artist)) return;
        var vm = _viewModel ?? Application.Current?.MainWindow?.DataContext as MainViewModel;
        vm?.ArtistImageCache.TryAdd(artist, artwork); // permanent; never trimmed
        ImageLoadingCoordinator.Instance?.RememberArtistArtwork(artist, artwork);
    }

    private void CancelPendingRequest()
    {
        _requestCts?.Cancel();
        _requestCts?.Dispose();
        _requestCts = null;
        _pendingArtist = null;
        Interlocked.Increment(ref _requestVersion);
    }

    /// <summary>
    /// A virtualizing panel reuses containers: the same control can be bound to a
    /// different artist while the previous decode is still running. The old bitmap
    /// has to be cleared and the in-flight request has to be cancelled so a late
    /// decode cannot paint the wrong artist.
    /// </summary>
    private void ResetForNewArtist()
    {
        // Cancel only because the container is being rebound to a different
        // artist. Scrolling off-screen (Unloaded) must never cancel the load.
        CancelPendingRequest();

        BeginAnimation(OpacityProperty, null);
        Opacity = 1.0;
        Source = null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel = Application.Current?.MainWindow?.DataContext as MainViewModel;
        if (_viewModel != null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        RequestImage();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel != null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = null;
        // Deliberately keep any in-flight portrait request alive: once decoded
        // it is stored permanently, so scrolling back is a synchronous cache hit.
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.ArtistImages)) return;
        // Don't short-circuit if Source is already set - the new ArtistImages notification
        // may indicate a higher-quality image is available, or the artist changed in a
        // recycled container. RequestImage() handles deduplication and version guards.
        RequestImage();
    }

    private void RequestImage()
    {
        var artist = ArtistName?.Trim();
        var vm = _viewModel ?? (Application.Current?.MainWindow?.DataContext as MainViewModel);
        if (vm == null) return;

        // Synchronous permanent-cache bind: never clear a valid portrait and
        // never start another decode for an artist already resolved this session.
        if (TryGetCachedArtwork(artist) is { } cached)
        {
            _pendingArtist = null;
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            if (!ReferenceEquals(Source, cached)) Source = cached;
            StoreCachedArtwork(artist, cached);
            MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
            return;
        }

        // Cancel previous request only when a different artist is requested.
        if (!string.IsNullOrEmpty(artist) &&
            string.Equals(_pendingArtist, artist, StringComparison.OrdinalIgnoreCase))
        {
            return; // Request for this artist is already in flight
        }

        var version = Interlocked.Increment(ref _requestVersion);
        _requestCts?.Cancel();
        _requestCts?.Dispose();
        _requestCts = new CancellationTokenSource();

        if (DecideImageRequest(artist, true, IsLoaded, true) != ImageRequestDecision.Request)
        {
            Source = null;
            return;
        }

        if (MusicPlayer.Diagnostics.ScrollDiagHarness.Mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.A)
        {
            _pendingArtist = null;
            Source = null;
            return;
        }
        if (MusicPlayer.Diagnostics.ScrollDiagHarness.Mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.B)
        {
            _pendingArtist = null;
            Source = vm.ArtistImageCache.TryGetValue(artist!, out var bCached)
                ? bCached
                : MusicPlayer.Diagnostics.ScrollDiagHarness.GetOrCreateRamFallbackBitmap();
            MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
            return;
        }
        if (MusicPlayer.Diagnostics.ScrollDiagHarness.Mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.C)
        {
            if (!vm.ArtistImages.TryGetValue(artist!, out var cPath) || string.IsNullOrWhiteSpace(cPath))
            {
                Source = null;
                return;
            }
            var cToken = _requestCts.Token;
            var cVer = version;
            _ = Task.Run(() =>
            {
                var bi = ImageDecoder.DecodeFromFile(cPath, ImageQuality.Medium);
                if (bi == null || cToken.IsCancellationRequested) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (cToken.IsCancellationRequested || cVer != Volatile.Read(ref _requestVersion)) return;
                    if (!string.Equals(ArtistName?.Trim(), artist, StringComparison.OrdinalIgnoreCase)) return;
                    Source = bi;
                    MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
                }, System.Windows.Threading.DispatcherPriority.Background);
            }, cToken);
            return;
        }

        // Check VM cache first (fast path)
        if (vm.ArtistImageCache.TryGetValue(artist, out var vmCached))
        {
            _pendingArtist = null;
            if (!ReferenceEquals(Source, vmCached)) Source = vmCached;
            MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
            return;
        }

        // Check coordinator memory cache
        var coord = ImageLoadingCoordinator.Instance;
        if (coord != null)
        {
            var coordCached = coord.TryGetArtistImage(artist, isHighRes: false)
                           ?? coord.TryGetArtistImage(artist, isHighRes: true);
            if (coordCached != null)
            {
                var image = vm.ArtistImageCache.GetOrAdd(artist, coordCached);
                _pendingArtist = null;
                if (!ReferenceEquals(Source, image)) Source = image;
                return;
            }
        }
        if (coord == null) return;

        // Request via centralized coordinator with proper priority. No cached
        // path is required: the provider resolves/fetches on demand for the
        // visible card only, then stores the portrait permanently.
        _pendingArtist = artist;
        var requestCts = _requestCts.Token;

        // Visible priority so artists in viewport decode and render promptly
        var priority = ImagePriority.Visible;

        _ = coord.LoadArtistImageAsync(artist, isHighRes: false, priority, requestCts)
            .ContinueWith(task =>
            {
                if (Dispatcher == null || Dispatcher.HasShutdownStarted) return;
                Dispatcher.BeginInvoke(() =>
                {
                    if (requestCts.IsCancellationRequested) return;
                    if (version != Volatile.Read(ref _requestVersion)) return;
                    if (!string.Equals(ArtistName?.Trim(), artist, StringComparison.OrdinalIgnoreCase)) return;

                    if (task.Status == TaskStatus.RanToCompletion && task.Result != null)
                    {
                        if (string.Equals(_pendingArtist, artist, StringComparison.OrdinalIgnoreCase))
                            _pendingArtist = null;
                        Opacity = 1.0; // cached artist thumbnail appears immediately; no scroll fade
                        if (!ReferenceEquals(Source, task.Result)) Source = task.Result;
                        if (task.Result is BitmapSource bitmap)
                            StoreCachedArtwork(artist, bitmap);
                        MusicPlayer.Diagnostics.ScrollDiagHarness.RecordSourceUpdate();
                    }
                    else if (IsLoaded && string.Equals(ArtistName?.Trim(), artist, StringComparison.OrdinalIgnoreCase))
                    {
                        // Retry if still relevant. The guard is intentionally kept on a
                        // failure so a permanently missing artist is not re-requested
                        // on every notification.
                        RequestImage();
                    }
                }, System.Windows.Threading.DispatcherPriority.Render);
            }, TaskScheduler.Default);
    }

    private string? _pendingArtist;

    private static ScrollViewer? FindAncestorScrollViewer(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent != null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is ScrollViewer scrollViewer) return scrollViewer;
        return null;
    }
}

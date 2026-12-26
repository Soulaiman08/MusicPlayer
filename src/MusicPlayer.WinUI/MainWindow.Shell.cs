using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Input;
using MusicPlayer.WinUI.Controls;
using MusicPlayer.WinUI.Pages;
using Windows.Foundation;
using Windows.Graphics;

namespace MusicPlayer.WinUI;

public sealed partial class MainWindow
{
    private bool _initialTitleBarRefreshQueued;
    private bool _titleBarRefreshQueued;
    private FrameworkElement MainTitleBarDragRegion =>
        TopBarHost.Visibility == Visibility.Visible ? MainShellCaptionDragRegion : HomeCaptionDragRegion;

    private void RootGrid_TitleBarLoaded(object sender, RoutedEventArgs e)
    {
        AttachTitleBarRegionEvents();
        _platform.EnsureChildWindowHooks();
        string startupTarget = MapRouteToSidebarTarget(_currentRoute.Page) ?? "home";
        NavigationSidebar.SetSelectedTarget(startupTarget, animate: false);
        NavigationSidebar.RefreshSelectionIndicator(animate: false);
        RootGrid.DispatcherQueue.TryEnqueue(() => NavigationSidebar.RefreshSelectionIndicator(animate: false));
        SynchronizeSidebarOverlayBounds();
        UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);
        QueueInitialTitleBarRefresh();
    }

    private void RootGrid_TitleBarUnloaded(object sender, RoutedEventArgs e) => DetachTitleBarRegionEvents();

    private void AttachTitleBarRegionEvents()
    {
        if (_titleBarRegionEventsAttached) return;
        _titleBarRegionEventsAttached = true;
        HomeCaptionDragRegion.SizeChanged += TitleBarRegion_SizeChanged;
        MainShellCaptionDragRegion.SizeChanged += TitleBarRegion_SizeChanged;
        RootGrid.SizeChanged += TitleBarRegion_SizeChanged;
        NavigationSidebar.SizeChanged += TitleBarRegion_SizeChanged;
        NowPlayingSurface.Loaded += NowPlayingSurface_Loaded;
        NowPlayingSurface.BackButton.SizeChanged += TitleBarRegion_SizeChanged;
        NowPlayingSurface.QueueButton.SizeChanged += TitleBarRegion_SizeChanged;
    }

    private void DetachTitleBarRegionEvents()
    {
        if (!_titleBarRegionEventsAttached) return;
        _titleBarRegionEventsAttached = false;
        HomeCaptionDragRegion.SizeChanged -= TitleBarRegion_SizeChanged;
        MainShellCaptionDragRegion.SizeChanged -= TitleBarRegion_SizeChanged;
        RootGrid.SizeChanged -= TitleBarRegion_SizeChanged;
        NavigationSidebar.SizeChanged -= TitleBarRegion_SizeChanged;
        NowPlayingSurface.Loaded -= NowPlayingSurface_Loaded;
        NowPlayingSurface.BackButton.SizeChanged -= TitleBarRegion_SizeChanged;
        NowPlayingSurface.QueueButton.SizeChanged -= TitleBarRegion_SizeChanged;
    }

    private void TitleBarRegion_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        SynchronizeSidebarOverlayBounds();
        UpdateNativeTitleBarRegions(_fullPlayerCaptionActive);
    }

    private void QueueInitialTitleBarRefresh()
    {
        if (_initialTitleBarRefreshQueued) return;
        _initialTitleBarRefreshQueued = true;
        QueueTitleBarRefresh(force: true);
    }

    private void QueueTitleBarRefresh(bool force = false)
    {
        if (_titleBarRefreshQueued) return;
        _titleBarRefreshQueued = true;
        RootGrid.DispatcherQueue.TryEnqueue(() =>
        {
            _titleBarRefreshQueued = false;
            UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force);
        });
    }

    private void RefreshTitleBarRegionsOnActivation() => QueueTitleBarRefresh(force: true);

    private void NowPlayingSurface_Loaded(object sender, RoutedEventArgs e) =>
        UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);

    private void UpdateSidebarDismissBackdrop(bool? fullPlayerOpen = null)
        => SynchronizeSidebarOverlayBounds();

    private void SynchronizeSidebarOverlayBounds()
    {
        double sidebarWidth = NavigationSidebar.IsExpanded ? 216d : 52d;
        double sidebarRight = NavigationSidebar.Margin.Left + sidebarWidth;
        HomeCaptionDragRegion.Margin = new Thickness(sidebarRight, 0, 138, 0);
    }

    private void UpdateNativeTitleBarRegions(bool fullPlayerOpen, bool force = false)
    {
        if (RootGrid.XamlRoot is null) return;
        var captionRects = new List<RectInt32>(1);
        var passthroughRects = new List<RectInt32>(fullPlayerOpen ? 2 : 0);
        double scale = RootGrid.XamlRoot.RasterizationScale;

        if (fullPlayerOpen)
        {
            Rect? back = GetClientBounds(NowPlayingSurface.BackButton);
            Rect? queue = GetClientBounds(NowPlayingSurface.QueueButton);
            if (back is { } backBounds && queue is { } queueBounds && queueBounds.X > backBounds.Right)
            {
                // These controls sit in the extended title-bar band. Explicitly
                // classify their physical bounds as client content so Windows
                // never treats their clicks as caption input.
                passthroughRects.Add(ToPhysicalRect(backBounds, scale));
                passthroughRects.Add(ToPhysicalRect(queueBounds, scale));
                int left = (int)Math.Ceiling(backBounds.Right * scale);
                int right = (int)Math.Floor(queueBounds.X * scale);
                int height = 44;
                if (right > left && height > 0)
                    captionRects.Add(new RectInt32 { X = left, Y = 0, Width = right - left, Height = height });
            }
        }
        else if (GetClientBounds(MainTitleBarDragRegion) is { } mainBounds)
        {
            if (TopBarHost.Visibility == Visibility.Visible)
            {
                double maxRight = Math.Max(mainBounds.X, RootGrid.ActualWidth - 138);
                if (mainBounds.Right > maxRight)
                    mainBounds = new Rect(mainBounds.X, mainBounds.Y, Math.Max(0, maxRight - mainBounds.X), mainBounds.Height);
            }
            if (mainBounds.Width > 0 && mainBounds.Height > 0)
                captionRects.Add(ToPhysicalRect(mainBounds, scale));
        }

        if (force || !RectListsEqual(_lastCaptionRects, captionRects))
        {
            _nonClientPointerSource.SetRegionRects(NonClientRegionKind.Caption, captionRects.ToArray());
            _lastCaptionRects = captionRects.ToArray();
        }

        if (force || !RectListsEqual(_lastPassthroughRects, passthroughRects))
        {
            _nonClientPointerSource.SetRegionRects(NonClientRegionKind.Passthrough, passthroughRects.ToArray());
            _lastPassthroughRects = passthroughRects.ToArray();
        }

        Rect? GetClientBounds(FrameworkElement element)
        {
            if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
                return null;
            try
            {
                return element.TransformToVisual(RootGrid).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }
    }

    private static RectInt32 ToPhysicalRect(Rect rect, double scale)
    {
        int left = (int)Math.Floor(rect.X * scale);
        int top = (int)Math.Floor(rect.Y * scale);
        return new RectInt32
        {
            X = left,
            Y = top,
            Width = Math.Max(0, (int)Math.Ceiling(rect.Right * scale) - left),
            Height = Math.Max(0, (int)Math.Ceiling(rect.Bottom * scale) - top)
        };
    }

    private static bool RectListsEqual(IReadOnlyList<RectInt32> current, IReadOnlyList<RectInt32> next)
    {
        if (current.Count != next.Count) return false;
        for (int i = 0; i < current.Count; i++)
        {
            if (current[i].X != next[i].X || current[i].Y != next[i].Y || current[i].Width != next[i].Width || current[i].Height != next[i].Height)
                return false;
        }
        return true;
    }

    private ShellPage ShellContent => (ShellPage)ContentFrame.Content;
    private Grid HomeRoot => ShellContent.Home.LayoutRoot;
    private Border HomePanel => ShellContent.Home.Panel;
    private TextBlock WindowStatusText => ShellContent.Home.StatusText;
    private Grid HomeShortcutsHost => ShellContent.Home.ShortcutsHost;
    private ItemsControl HomePlaylistsHost => ShellContent.Home.PlaylistsHost;
    private Border AppearancePanel => ShellContent.Appearance.Panel;
    private ContentControl RouteContentHost => ShellContent.RouteHost;
    private ItemsControl WallpaperItems => ShellContent.Appearance.Wallpapers;
    private Slider BlurSlider => ShellContent.Appearance.Blur;
    private Slider DimSlider => ShellContent.Appearance.Dim;

    private Border BackdropTint => WallpaperLayer.Tint;
    private Border PlaybackBar => BottomPlayerSurface.Surface;
    private Border PlaybackArtworkFrame => BottomPlayerSurface.ArtworkFrame;
    private Image PlaybackArtwork => BottomPlayerSurface.Artwork;
    private Border NowPlayingOverlay => NowPlayingSurface.Surface;
    private Image NowPlayingArtwork => NowPlayingSurface.Artwork;
    private Button NowPlayingToggleButton => NowPlayingSurface.ToggleButton;
    private Button FavoritePlaybackButton => BottomPlayerSurface.FavoriteButton;
    private Button PlaybackModeButton => BottomPlayerSurface.ModeButton;
    private Slider PlaybackSeekSlider => BottomPlayerSurface.SeekSlider;
    private TextBlock PlaybackPositionText => BottomPlayerSurface.PositionText;
    private TextBlock PlaybackDurationText => BottomPlayerSurface.DurationText;
    private Slider PlaybackVolumeSlider => BottomPlayerSurface.VolumeSlider;
}

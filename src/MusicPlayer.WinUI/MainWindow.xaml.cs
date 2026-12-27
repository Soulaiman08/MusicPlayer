using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Windows.Foundation;
using Windows.Graphics;
using System.Collections.Concurrent;
using System.Numerics;
using System.Text.Json;
using MusicPlayer.Abstractions;
using MusicPlayer.Audio;
using MusicPlayer.ImageLoading;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Library;
using MusicPlayer.Utilities;
using MusicPlayer.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using MusicPlayer.WinUI.Appearance;
using MusicPlayer.WinUI.Controls;
using MusicPlayer.WinUI.Images;
using MusicPlayer.WinUI.Navigation;
using MusicPlayer.WinUI.Pages;
using MusicPlayer.WinUI.Platform;
using WinRT.Interop;

namespace MusicPlayer.WinUI;

public sealed partial class MainWindow : Window
{
    private static readonly SolidColorBrush TrackGridOptionsHoverBrush =
        new(Windows.UI.Color.FromArgb(0x20, 255, 255, 255));
    private static readonly SolidColorBrush TrackGridOptionsTransparentBrush =
        new(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
    {
        public static ReferenceComparer<T> Instance { get; } = new();
        public bool Equals(T? left, T? right) => ReferenceEquals(left, right);
        public int GetHashCode(T value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
    }

    private enum GridCardKind
    {
        Track,
        Artist,
        Album,
        Genre
    }

    private readonly record struct GridMetrics(int Columns, double ItemWidth, double ItemHeight, double ArtworkSize);

    private sealed class CollectionGridLayoutMetrics
    {
        public double LastSlotWidth { get; set; } = double.NaN;
        public int LastColumns { get; set; }
        public double ArtworkSize { get; set; }
        public double ItemHeight { get; set; }
        public bool UpdateQueued { get; set; }
    }

    private sealed class GridCardSizingState
    {
        public bool UpdateQueued { get; set; }
        public bool IsHovered { get; set; }
    }

    private sealed record HeroSourceContext(Rect Bounds, string ItemId, string ItemKind, string SourceRouteKey);

    private readonly WindowPlatformService _platform;
    private WinUiSystemTrayService _tray = null!;
    private WinUiWindowsIntegrationService _windowsIntegration = null!;
    private ThemeService _themes = null!;
    private NavigationService _navigation = null!;
    private WinUiImageLoadingService _images = null!;
    private AudioEngine _audioEngine = null!;
    private PlaybackService _playback = null!;
    private SettingsService _settingsService = null!;
    private PlayerViewModel _player = null!;
    private ShellViewModel _shell = null!;
    private MusicScanner _scanner = null!;
    private readonly Dictionary<string, TrackTableState> _trackTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Microsoft.UI.Dispatching.DispatcherQueue _uiDispatcher;
    private InputNonClientPointerSource? _nonClientPointerSource;
    private readonly CancellationTokenSource _startupCancellation = new();
    private RectInt32[] _lastCaptionRects = Array.Empty<RectInt32>();
    private RectInt32[] _lastPassthroughRects = Array.Empty<RectInt32>();
    private bool _titleBarRegionEventsAttached;
    private bool _fullPlayerCaptionActive;
    private int _drawerAnimGeneration;
    private bool _isDrawerTransitionActive;
    private EventHandler<object>? _drawerRenderHandler;
    // Reusable brand-title clip for the drawer animation: per-frame Rect
    // writes on one attached geometry instead of per-frame allocations.
    private RectangleGeometry? _drawerBrandClip;
    // Saved ItemsStackPanel.CacheLength while the drawer transition zeroes
    // it (null = no zeroing in flight).
    private double? _drawerPanelCacheRestore;
    // Drawer live secondary-column channel (per toggle): the visible-row
    // snapshot, the secondary (Pixel) column index, and the header grid +
    // table state to write its live width directly each frame.
    private List<TrackTableRow>? _drawerSecondaryRows;
    private int _drawerSecondaryIndex;
    private Grid? _drawerSecondaryHeader;
    private TrackTableState? _drawerSecondaryTable;
    // Pre-toggle viewport + spacer widths for the per-frame viewport
    // prediction (viewport_new = _drawerStartViewport - (spacer - _drawerStartSpacer)).
    private double _drawerStartViewport;
    private double _drawerStartSpacer;
    private readonly List<ListViewItem> _activeFlipContainers = new();
    private readonly Dictionary<ListViewItem, (float Dx, float Dy, float Sx, float Sy)> _activeFlipFlights = new();
    private long _activeFlipStartTicks;
    private ListView? _activeFlipList;
    // Silent rapid-click guard for the sidebar toggle (see SidebarToggle_Click).
    private bool _isSidebarToggleBusy;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sidebarToggleUnlockTimer;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ListView, Action> _trackHeaderSyncs = new();
    // Drawer live-squeeze channel: per ListView, the header grid + its
    // table state, captured at page build so the drawer render handler can
    // write the secondary column width directly (zero FindDescendants).
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ListView, TrackHeaderChannel> _trackHeaderChannel = new();

    private sealed class TrackHeaderChannel
    {
        public required Grid Header { get; init; }
        public required TrackTableState Table { get; init; }
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ListView, CollectionGridLayoutMetrics> _collectionGridLayouts = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ListViewItem, GridCardSizingState> _gridCardSizing = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkElement, HoverScaleState> _hoverScales = new();

    private sealed class HoverScaleState
    {
        public ScaleTransform Transform = null!;
        public Storyboard Storyboard = null!;
        public DoubleAnimation X = null!;
        public DoubleAnimation Y = null!;
        public float LastTarget = 1f;
    }
    private readonly Stack<NavigationState> _navigationHistory = new();
    private readonly Dictionary<string, UIElement> _routeViews = new(StringComparer.OrdinalIgnoreCase);
    // Cached total for the Folders-tab subtitle: querying GetAllCounts on
    // the UI thread per drill/toggle made the tab feel slower than the
    // standalone Folders page. Invalidated wherever _routeViews clears.
    private int? _cachedLibraryTrackCount;
    private readonly ConcurrentDictionary<string, BitmapImage> _artistArtworkCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _routeSearch = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action<string>> _routeSearchApply = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Action> _routeRefresh = new(StringComparer.OrdinalIgnoreCase);
    private TextBox? _topBarSearch;
    private TextChangedEventHandler? _topBarSearchHandler;
    private Button? _viewModeToggleButton;
    private RoutedEventHandler? _viewModeToggleHandler;
    private string _librarySortOrder = "title";
    private readonly Dictionary<string, bool> _librarySortDirections = new(StringComparer.OrdinalIgnoreCase);
    private bool _multiSelectMode;
    private NavigationState _currentRoute = new();
    // ONE shared List/Grid layout for every track surface (Tracks,
    // All Songs â†’ Folders root + drills, standalone Folders/folder_detail):
    // toggling anywhere updates everywhere; only header/chrome differs.
    private string _trackLayout = "list";
    private NavigationState? _appearanceReturnRoute;
    // Exact sidebar target of the page open underneath the Equalizer /
    // Sound Effects modal, captured when the modal opens (e.g. "themes").
    // Non-null only while one of those modals owns the sidebar selection.
    private string? _underlyingRouteTarget;
    private CancellationTokenSource? _routeNavigationCts;
    private CancellationTokenSource? _artworkRouteCancellation;
    private CancellationTokenSource? _artistPrefetchCancellation;
    private long _routeLoadGeneration;
    private CancellationTokenSource? _previewCancellation;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _previewFrameTimer;
    private PreviewImageRequest? _queuedPreviewImage;
    private bool _previewWorkerRunning;
    private string? _scheduledPreviewPath;
    private string _editingWallpaper = WallpaperCatalog.DefaultId;
    private int _editingBlur;
    private int _editingDim = 51;
    private int _appearanceCategoryIndex;
    private string _savedWallpaper = WallpaperCatalog.DefaultId;
    private int _savedBlur;
    private int _savedDim = 51;
    private bool _shellReady;
    private bool _initialRouteLoadStarted;
    private UIElement? _activeDetailArtworkTarget;
    private UIElement? _activeTabTransitionTarget;
    private const double HeroTransitionDurationMilliseconds = 320;
    private readonly Dictionary<string, HeroSourceContext> _heroSourceContexts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<FrameworkElement, double> _heroHiddenElements = new();
    private FrameworkElement? _heroSourceHost;
    private FrameworkElement? _heroDestinationHost;
    private ListView? _heroSourceList;
    private ListView? _heroDestinationList;
    private ArtworkNavigationItem? _heroTargetItem;
    // Reversible two-layer route host: while an artist detail view is open,
    // keep the cached Artists grid mounted (laid out, invisible, non-hit-testable)
    // underneath so returning does not unload/re-upload every portrait.
    private Grid? _routeLayerHost;
    private UIElement? _routeUnderlayView;
    private UIElement? _routeOverlayView;
    private bool _detailExitInProgress;
    private Border? _heroFloatingCard;
    private Visual? _heroFloatingVisual;
    private Border? _heroFloatingScrim;
    private ScrollViewer? _heroScrollViewer;
    private EventHandler<ScrollViewerViewChangingEventArgs>? _heroScrollViewChangingHandler;
    private double _heroInitialScrollX;
    private double _heroInitialScrollY;
    private CompositionScopedBatch? _heroAnimationBatch;
    private EventHandler<object>? _heroDeferredStartRenderingHandler;
    private EventHandler<object>? _heroSourceConcealRenderingHandler;
    private Border? _heroDeferredArtworkTarget;
    private ImageSource? _heroDeferredArtworkSource;
    private string? _heroDeferredArtworkPage;
    private ImageSource? _heroImageSource;
    private Rect _heroStartBounds;
    private bool _heroDestMeasureRetried;
    private Rect _heroSavedSourceBounds;
    private string? _heroItemId;
    private string? _heroItemKind;
    private string? _heroReturnContextRouteKey;
    private bool _heroIsArtist;
    private bool _heroIsReverse;
    private bool _heroTransitionPending;
    private bool _heroAnimationStarted;
    // Set by FullPlayer (non-hero) Artist/Album menu actions; consumed by
    // PresentRouteView to run the whole-view drill-in entrance. Card-hero
    // navigation never sets this.
    private bool _pendingFullPlayerDetailEntrance;
    private bool _heroOpenedFromPopup;
    private bool _playlistHeroEntered;
    private int _activeMorphPlaylistId;
    private List<FrameworkElement> _playlistMorphFadedTexts = new();
    private bool _playlistDetailSwitchPending;
    private bool _playlistHeroEntrancePending;
    // Rapid-back safety: every playlist enter/exit bumps _transitionGen so
    // stale Completed callbacks become no-ops, and the active panel
    // Storyboard is tracked so it can be stopped capturing LIVE values.
    private int _transitionGen;
    private Microsoft.UI.Xaml.Media.Animation.Storyboard? _activePageTransition;
    private bool _playlistMorphFlightActive;
    private bool _morphIsReverse;
    // Mid-flight sidebar-toggle handling: destination element of the active
    // morph flight, revealed in-place when the flight aborts (never re-aim
    // at intermediate pane-animation coordinates).
    private FrameworkElement? _activeFlightTrackElement;
    private FrameworkElement? _morphDestinationElement;
    private bool _playlistsPopupBuilt;
    private ListView? _playlistsPopupList;
    private readonly Dictionary<ListViewItem, PopupPlaylistCardState> _popupCardHoverStates = new();
    private EventHandler<object>? _heroRadiusRenderHandler;
    private long _heroRadiusStartTicks;
    private int _playlistHeroFlightGen;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? _playlistMorphRoundRect;
    private double _heroRadiusDurationMs;
    private double _heroRadiusFrom;
    private double _heroRadiusTo;
    private int _fullPlayerEntranceGeneration;
    private bool _heroReturnResolved;
    private bool _heroDestinationResolutionQueued;
    private int _heroTransitionGeneration;
    private bool _heroTransitionPreparedForNavigation;
    private long _heroSuppressHoverUntilTick;

    public IDialogFilePicker Dialogs { get; private set; } = null!;
    private WinUiDialogFilePicker _winUiDialogs = null!;

    private long _pendingResizeTimestamp;
    private double _pendingResizeWidth;
    private double _pendingResizeHeight;
    private bool _resizeRenderHooked;

    public MainWindow()
    {
        App.WriteStartupTrace("MainWindow constructor entered");
        LogHero("[HERO] AppStarted");
        long initStart = System.Diagnostics.Stopwatch.GetTimestamp();
        InitializeComponent();
        double initMs = (System.Diagnostics.Stopwatch.GetTimestamp() - initStart) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        App.PerfLog($"InitializeComponent() duration: {initMs:F2} ms");
        HookStartupAndResizePerf();
        RootGrid.Loaded += RootGrid_InitialLoaded;

        Title = "NOVA";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        SystemBackdrop = null;
        _uiDispatcher = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("The main window must be created on the WinUI dispatcher.");

        _platform = new WindowPlatformService(this, RootGrid);
        _platform.Initialize();
        _platform.DumpForensicState("Post-MainWindowCtor");

        Activated += OnActivated;
        Closed += OnClosed;
        NovaSplash.LoadingAnimationStopped += NovaLoader_LoadingAnimationStopped;
    }

    private bool _modalOverlayLoaded;
    private bool _foldersEmptyLoaded;
    private bool _hiddenFilesEmptyLoaded;
    private bool _playlistsOverlayLoaded;

    private void EnsureModalOverlayHost()
    {
        if (_modalOverlayLoaded) return;
        _modalOverlayLoaded = true;
        if (RootGrid.FindName("ModalOverlayHost") is null) return;
        ModalOverlayHost.Configure(_player, _shell.Equalizer, _audioEngine, _settingsService);
        ModalOverlayHost.MoreActionRequested += HandleMoreAction;
        ModalOverlayHost.TrackRowActionRequested += HandleTrackRowAction;
        ModalOverlayHost.RelatedLyricsActionRequested += HandleRelatedLyricsAction;
        ModalOverlayHost.LyricsAppearanceChanged += (a, b, c) => NowPlayingSurface.ApplyLyricsAppearance(a, b, c);
        ModalOverlayHost.ErrorRequested += async (title, message) => await Dialogs.ShowMessageAsync(title, message);
        ModalOverlayHost.Closed += (_, _) => RestoreUnderlyingSidebarSelection();
    }

    private void EnsureFoldersEmptyOverlay()
    {
        if (_foldersEmptyLoaded) return;
        _foldersEmptyLoaded = true;
        if (RootGrid.FindName("FoldersEmptyOverlay") is not null)
            AddActionPillButtonBehavior.Attach(FoldersEmptyAddFolderButton);
    }

    private void EnsureHiddenFilesEmptyOverlay()
    {
        if (_hiddenFilesEmptyLoaded) return;
        _hiddenFilesEmptyLoaded = true;
        if (RootGrid.FindName("HiddenFilesEmptyOverlay") is not null)
            AddActionPillButtonBehavior.Attach(HiddenFilesAddFilesButton);
    }

    private void EnsurePlaylistsOverlayGrid()
    {
        if (_playlistsOverlayLoaded) return;
        _playlistsOverlayLoaded = true;
        if (RootGrid.FindName("PlaylistsOverlayGrid") is not null)
        {
            AddActionPillButtonBehavior.Attach(PlaylistsPopupNewPlaylistButton);
            AddActionPillButtonBehavior.Attach(PlaylistsPopupCreateFirstButton);
        }
    }

    private static Task WaitForRenderFramesAsync(int frameCount, CancellationToken token)
    {
        if (frameCount <= 0) return Task.CompletedTask;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int remaining = frameCount;
        EventHandler<object>? handler = null;
        CancellationTokenRegistration reg = default;
        handler = (_, _) =>
        {
            if (--remaining <= 0)
            {
                CompositionTarget.Rendering -= handler;
                reg.Dispose();
                tcs.TrySetResult(true);
            }
        };
        reg = token.Register(() =>
        {
            CompositionTarget.Rendering -= handler;
            tcs.TrySetCanceled(token);
        });
        CompositionTarget.Rendering += handler;
        return tcs.Task;
    }

    private async Task InitializeShellServicesAsync(CancellationToken token)
    {
        if (_shellReady) return;
        try
        {
            string appIconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "NOVA.ico");
            if (File.Exists(appIconPath))
                AppWindow.SetIcon(appIconPath);
            _nonClientPointerSource = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            _platform.MessageReceived += OnWindowMessage;
            _platform.InteractiveResizeStarted += OnInteractiveResizeStarted;
            _platform.InteractiveResizeCompleted += OnInteractiveResizeCompleted;
            _platform.WindowRestored += OnWindowRestored;

            RootGrid.IsRightTapEnabled = true;
            RootGrid.AddHandler(UIElement.RightTappedEvent, new Microsoft.UI.Xaml.Input.RightTappedEventHandler(OnGlobalTrackRightTapped), true);
            RootGrid.SizeChanged += (_, _) =>
            {
                if (_shellReady && _platform?.IsInteractiveResize != true) UpdateHeroOverlayClip();
            };
            RootGrid.Unloaded += RootGrid_TitleBarUnloaded;

            HeroTransitionCanvas.Visibility = Visibility.Visible;
            HeroTransitionCanvas.Opacity = 1;
            HeroTransitionCanvas.IsHitTestVisible = false;
            InitializeTitleBarAfterShellLoaded();

        await Task.Run(() => SQLitePCL.Batteries_V2.Init(), token);
        await Task.Yield();
        token.ThrowIfCancellationRequested();

        ContentFrame.Navigate(typeof(MusicPlayer.WinUI.Pages.ShellPage));
        NavigationSidebar.SetFrostedBackdropHost(SidebarFrostedBackdropLayer);
        NavigationSidebar.UseHostSynchronizedTransition = true;
        NavigationSidebar.NavigationRequested += ShellNavigation_SelectionChanged;
        NavigationSidebar.PaneStateChanged += (expanded, animate) =>
        {
            UpdateDrawerBrandName(expanded, animate: animate);
            UpdateSidebarDismissBackdrop();
            UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);
            AbortActiveFlightForSidebarToggle();
        };
        SidebarBrandGrid.Width = 52;
        ShellContent.Home.NewPlaylistRequested += NewPlaylist_Click;
        RouteContentHost.SizeChanged += (_, _) =>
        {
            if (_platform?.IsInteractiveResize != true) UpdateHeroOverlayClip();
        };
        ShellContent.Appearance.BackRequested += Back_Click;
        ShellContent.Appearance.WallpaperRequested += Wallpaper_Click;
        ShellContent.Appearance.ChoosePictureRequested += ChoosePicture_Click;
        ShellContent.Appearance.BackdropSettingChanged += BackdropSetting_Changed;
        ShellContent.Appearance.ResetRequested += Reset_Click;
        ShellContent.Appearance.CancelRequested += Cancel_Click;
        ShellContent.Appearance.SaveRequested += Save_Click;
        ShellContent.Appearance.EditRequested += EditWallpaper_Click;
        ShellContent.Appearance.PageLoaded += AppearancePage_Loaded;
        BottomPlayerSurface.SoundEffectsRequested += SoundEffects_Click;
        BottomPlayerSurface.FavoriteRequested += PlaybackFavorite_Click;
        BottomPlayerSurface.PreviousRequested += PreviousPlayback_Click;
        BottomPlayerSurface.PlayPauseRequested += PlayPause_Click;
        BottomPlayerSurface.NextRequested += NextPlayback_Click;
        BottomPlayerSurface.PlaybackModeRequested += PlaybackMode_Click;
        BottomPlayerSurface.EqualizerRequested += Equalizer_Click;
        BottomPlayerSurface.QueueRequested += QueuePlayback_Click;
        BottomPlayerSurface.SpeedPitchRequested += SpeedPitch_Click;
        BottomPlayerSurface.MuteRequested += MutePlayback_Click;
        BottomPlayerSurface.NowPlayingRequested += NowPlaying_Click;
        BottomPlayerSurface.PlaylistsRequested += (_, _) => _ = ShowPlaylistsPopupAsync();
        BottomPlayerSurface.SeekPressed += PlaybackSeek_PointerPressed;
        BottomPlayerSurface.SeekReleased += PlaybackSeek_PointerReleased;
        BottomPlayerSurface.SeekCaptureLost += PlaybackSeek_PointerCaptureLost;
        BottomPlayerSurface.VolumeChanged += PlaybackVolume_Changed;
        NowPlayingSurface.FavoriteRequested += PlaybackFavorite_Click;
        NowPlayingSurface.PreviousRequested += PreviousPlayback_Click;
        NowPlayingSurface.PlayPauseRequested += PlayPause_Click;
        NowPlayingSurface.NextRequested += NextPlayback_Click;
        NowPlayingSurface.QueueRequested += QueuePlayback_Click;
        NowPlayingSurface.PlaybackModeRequested += PlaybackMode_Click;
        NowPlayingSurface.SoundEffectsRequested += SoundEffects_Click;
        NowPlayingSurface.SpeedPitchRequested += SpeedPitch_Click;
        NowPlayingSurface.EqualizerRequested += Equalizer_Click;
        LibraryTabStrip.SelectionChanged += (_, args) =>
        {
            if (AppearancePanel.Visibility == Visibility.Visible && !ShellContent.Appearance.IsEditorVisible)
            {
                _appearanceCategoryIndex = args.SelectedIndex;
                ApplyWallpaperCategory(args.SelectedIndex, Math.Sign(args.SelectedIndex - args.PreviousIndex));
                return;
            }
            if (_currentRoute.Page != "library") return;
            string tab = args.SelectedIndex switch
            {
                1 => "artists",
                2 => "albums",
                3 => "genres",
                4 => "folders",
                _ => "songs"
            };
            var next = _currentRoute with { Tab = tab };
            if (tab is "folders" or "songs") next = next with { TrackLayout = _trackLayout };
            _ = NavigateAsync(next, pushHistory: false);
        };

        await Task.Yield();
        token.ThrowIfCancellationRequested();

        _winUiDialogs = new WinUiDialogFilePicker(_platform.WindowHandle, () => RootGrid.XamlRoot);
        Dialogs = _winUiDialogs;
        _windowsIntegration = new WinUiWindowsIntegrationService(_platform.WindowHandle);
        _tray = new WinUiSystemTrayService(_platform.WindowHandle);

        _themes = new ThemeService();
        NavigationSidebar.SetThemeService(_themes);
        WallpaperLayer.SetThemeService(_themes);
        WallpaperLayer.WallpaperLuminanceChanged += WallpaperLuminance_Changed;
        Controls.AdaptiveTableSurface.Update(_themes.Settings.Dim, _themes.CurrentWallpaper is not null);
        Controls.AdaptiveTableSurface.Changed += OnAdaptiveTableSurfaceChanged;

        await Task.Yield();
        token.ThrowIfCancellationRequested();

        _navigation = new NavigationService();
        _images = new WinUiImageLoadingService(_navigation.Database);
        _scanner = new MusicScanner(_navigation.Database, NullLogger<MusicScanner>.Instance);

        _audioEngine = new AudioEngine();
        int savedRepeat = int.TryParse(_navigation.Database.GetSetting("pref_repeat", "1"), out var parsedRepeat) ? parsedRepeat : 1;
        _repeatMode = savedRepeat is 0 or 1 or 3 ? (PlayMode)savedRepeat : PlayMode.LoopAll;
        bool savedShuffle = bool.TryParse(_navigation.Database.GetSetting("pref_shuffle", "false"), out var parsedShuffle) && parsedShuffle;
        _audioEngine.PlayMode = savedShuffle ? PlayMode.Shuffle : _repeatMode;
        _audioEngine.ShuffleEnabled = savedShuffle;
        _playback = new PlaybackService(_audioEngine, _navigation.Database, NullLogger<PlaybackService>.Instance);
        _settingsService = new SettingsService(_navigation.Database);
        _settingsService.LoadAll();

        await Task.Yield();
        token.ThrowIfCancellationRequested();

        _audioEngine.Volume = Math.Clamp(_settingsService.Volume, 0f, 1f);
        _lastNonZeroVolume = _audioEngine.Volume > 0.001f
            ? _audioEngine.Volume
            : Math.Clamp(_navigation.Database.GetSettingFloat("pref_volume_last_nonzero", 0.5f), 0.01f, 1f);
        LoadLibrarySortState();
        _shell = new ShellViewModel(_playback, _navigation.Database, _settingsService, _scanner,
            new WinUiDispatcher(), new WinUiAppTimerFactory(), Dialogs, new WinUiAppLifecycle());
        _player = _shell.Player;
        _shell.Toasts.CollectionChanged += ShellToasts_CollectionChanged;
        NowPlayingSurface.LyricsStyleRequested += (_, _) => { EnsureModalOverlayHost(); ModalOverlayHost.ShowLyricsStyle(); };
        NowPlayingSurface.RelatedLyricsRequested += (_, _) => { EnsureModalOverlayHost(); ModalOverlayHost.ShowRelatedLyrics(_player.CurrentTrack is { } t ? $"{t.Artist} {t.Title}" : string.Empty); };
        NowPlayingSurface.VolumeMuteRequested += (_, _) => TogglePlaybackMute();
        NowPlayingSurface.MoreActionsRequested += (sender, _) =>
        {
            EnsureModalOverlayHost();
            ModalOverlayHost.ShowMoreActions(sender as UIElement);
        };
        NowPlayingSurface.OpenStateChanged += NowPlaying_OpenStateChanged;
        NowPlayingSurface.VisibilityTransitionCompleted += NowPlaying_VisibilityTransitionCompleted;
        _playerReady = true;
        _player.Queue.CollectionChanged += PlayerQueue_CollectionChanged;
        BottomPlayerSurface.SetPlayer(_player);
        NowPlayingSurface.SetPlayer(_player);
        PlaybackBar.DataContext = _player;
        NowPlayingOverlay.DataContext = _player;
        _player.PropertyChanged += OnPlayerPropertyChanged;
        _player.TrackChanged += OnPlayerTrackChanged;
        UpdatePlaybackControls();
        _audioEngine.PlaybackStarted += OnPlaybackStarted;
        _audioEngine.PlaybackPaused += OnPlaybackPaused;
        _audioEngine.PlaybackStopped += OnPlaybackStopped;
        _audioEngine.PositionChanged += OnPlaybackPositionChanged;
        _windowsIntegration.SetTimelineProvider(() => (_audioEngine.Position, _audioEngine.Duration));
        _themes.Changed += OnThemeChanged;
        OnThemeChanged(this, EventArgs.Empty);
        _tray.OpenRequested += RestoreAndActivate;
        _tray.ExitRequested += CloseFromTray;
        _tray.PlayPauseRequested += _windowsIntegration.RequestPlayPause;
        _tray.NextRequested += _windowsIntegration.RequestNext;
        _tray.PreviousRequested += _windowsIntegration.RequestPrevious;
        _windowsIntegration.PlayPauseRequested += _player.PlayPause;
        _windowsIntegration.NextRequested += _player.Next;
        _windowsIntegration.PreviousRequested += _player.Previous;
        _shellReady = true;
        RouteContentHost.SizeChanged += (_, _) =>
        {
            if (_platform.IsInteractiveResize) return;
            ResizeCurrentRouteList(fromResize: true, exactColumns: true);
            _uiDispatcher.TryEnqueue(() =>
            {
                if (!_platform.IsInteractiveResize)
                    ResizeCurrentRouteList(fromResize: true, exactColumns: true);
            });
        };
        PlaybackBar.SizeChanged += (_, _) => UpdatePlaybackArtworkSize();
        PlaybackBar.Loaded += (_, _) => UpdatePlaybackArtworkSize();
        ShellContent.Appearance.SetWallpaperItems(_themes.Wallpapers, _themes.Settings.Wallpaper);
        UpdateWindowStatus();
        _uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, BuildTopBarGlassFade);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            App.PerfLog($"InitializeShellServicesAsync CRASH: {ex}");
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                File.AppendAllText(Path.Combine(desktop, "nova_crash.log"), $"{DateTimeOffset.Now:O} [InitializeShellServicesAsync]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
            throw;
        }
    }

    private bool _topBarGlassFadeBuilt;

    private void BuildTopBarGlassFade()
    {
        if (_topBarGlassFadeBuilt) return;
        _topBarGlassFadeBuilt = true;
        // WPF's absolute 130-DIP OpacityMask is represented as native WinUI strips:
        // each strip scales the exact vertical WPF tint layers by this x-position's mask alpha.
        const int fadeWidth = 130;
        var horizontalMask = GetBrush("DS.TopBarGlassEdgeFade") as LinearGradientBrush;
        var topBarTint = GetBrush("DS.TopBarGlassTint") as LinearGradientBrush;
        var identityTint = GetBrush("DS.IdentityGlassTint") as LinearGradientBrush;
        var topSheen = GetBrush("DS.IdentityTopSheen") as LinearGradientBrush;
        if (horizontalMask is null || topBarTint is null || identityTint is null || topSheen is null)
            return;

        var horizontalStops = horizontalMask.GradientStops
            .OrderBy(stop => stop.Offset)
            .Select(stop => (Offset: (double)stop.Offset, Opacity: stop.Color.A / 255d))
            .ToArray();

        double OpacityAt(double position)
        {
            for (int i = 1; i < horizontalStops.Length; i++)
            {
                var (rightOffset, rightOpacity) = horizontalStops[i];
                if (position > rightOffset) continue;
                var (leftOffset, leftOpacity) = horizontalStops[i - 1];
                double progress = (position - leftOffset) / (rightOffset - leftOffset);
                return leftOpacity + ((rightOpacity - leftOpacity) * progress);
            }
            return 1;
        }

        TopBarGlassLeftFadeHost.Children.Clear();
        TopBarGlassLeftFadeHost.ColumnDefinitions.Clear();
        for (int x = 0; x < fadeWidth; x++)
        {
            double opacity = OpacityAt((x + 0.5) / fadeWidth);
            TopBarGlassLeftFadeHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
            var cell = new Grid();
            cell.Children.Add(new Border { Background = FadeBrush(topBarTint, opacity) });
            cell.Children.Add(new Border { Background = FadeBrush(identityTint, opacity) });
            cell.Children.Add(new Border { Background = FadeBrush(topSheen, opacity) });
            Grid.SetColumn(cell, x);
            TopBarGlassLeftFadeHost.Children.Add(cell);
        }

        static LinearGradientBrush FadeBrush(LinearGradientBrush source, double opacity)
        {
            var faded = new LinearGradientBrush
            {
                StartPoint = source.StartPoint,
                EndPoint = source.EndPoint
            };
            foreach (var stop in source.GradientStops)
            {
                byte alpha = (byte)Math.Round(stop.Color.A * opacity);
                faded.GradientStops.Add(new GradientStop
                {
                    Color = Windows.UI.Color.FromArgb(alpha, stop.Color.R, stop.Color.G, stop.Color.B),
                    Offset = stop.Offset
                });
            }
            return faded;
        }
    }

    internal void DumpForensicAfterActivate() => _platform.DumpForensicState("Post-Activate");

    private void HookStartupAndResizePerf()
    {
        int startupTicks = 0;
        EventHandler<object>? startupTickHandler = null;
        startupTickHandler = (_, _) =>
        {
            startupTicks++;
            App.PerfLog($"CompositionTarget.Rendering startup tick #{startupTicks}");
            if (startupTicks >= 2)
                CompositionTarget.Rendering -= startupTickHandler;
        };
        CompositionTarget.Rendering += startupTickHandler;

        SizeChanged += (_, args) =>
        {
            _pendingResizeTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _pendingResizeWidth = args.Size.Width;
            _pendingResizeHeight = args.Size.Height;
            App.PerfLog($"Window.SizeChanged: {_pendingResizeWidth:F0}x{_pendingResizeHeight:F0}");
            if (!_resizeRenderHooked)
            {
                _resizeRenderHooked = true;
                CompositionTarget.Rendering += OnResizeNextRenderFrame;
            }
        };
    }

    private void OnResizeNextRenderFrame(object? sender, object e)
    {
        CompositionTarget.Rendering -= OnResizeNextRenderFrame;
        _resizeRenderHooked = false;
        if (_pendingResizeTimestamp != 0)
        {
            double gapMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _pendingResizeTimestamp) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            App.PerfLog($"Next CompositionTarget.Rendering after SizeChanged ({_pendingResizeWidth:F0}x{_pendingResizeHeight:F0}): gap = {gapMs:F2} ms");
            _pendingResizeTimestamp = 0;
        }
    }

    private void RootGrid_InitialLoaded(object sender, RoutedEventArgs e)
    {
        App.PerfLog("First RootGrid.Loaded");
        if (_initialRouteLoadStarted) return;
        _initialRouteLoadStarted = true;
        _ = RunStartupInitializationAsync();
    }

    private async Task RunStartupInitializationAsync()
    {
        CancellationToken token = _startupCancellation.Token;
        try
        {
            // Wait for 2 rendered frames + brief DComp commit yield BEFORE showing
            // the window, and start PlayIntroAsync + InitializeShellServicesAsync
            // only AFTER ShowAfterFirstFrame() executes so the user sees the
            // loading animation from frame 0 with no premature timer race.
            await WaitForRenderFramesAsync(2, token);
            await Task.Delay(50, token);
            token.ThrowIfCancellationRequested();

            _platform.ShowAfterFirstFrame();
            App.PerfLog("ShowAfterFirstFrame() called after 2 rendered frames");

            Task introTask = NovaSplash.PlayIntroAsync(token, playEqIntro: false);
            await InitializeShellServicesAsync(token);
            _scanner.ProgressChanged += StartupScan_ProgressChanged;

            App.WriteStartupTrace("Startup: checking first-run state");
            bool firstRun = _settingsService.IsFirstRun
                && await Task.Run(() => _navigation.Database.GetManagedFolders().Count == 0, token);
            await RunOnUiAsync(() =>
            {
                StartupSplashOverlay.Visibility = Visibility.Visible;
                StartupSplashOverlay.Opacity = 1;
            });
            await introTask;
            token.ThrowIfCancellationRequested();

            App.WriteStartupTrace($"Startup: firstRun={firstRun}");
            if (firstRun)
            {
                await RunOnUiAsync(() =>
                {
                    RootGrid.FindName("FirstRunOverlay");
                    AddActionPillButtonBehavior.Attach(FirstRunAddFolderButton);
                    _firstRunStep = 0;
                    UpdateFirstRunStepVisuals(animate: false);
                    FirstRunOverlay.Opacity = 1;
                    FirstRunOverlay.IsHitTestVisible = false;
                    ElementCompositionPreview.SetIsTranslationEnabled(FirstRunOverlay, true);
                    var overlayVisual = ElementCompositionPreview.GetElementVisual(FirstRunOverlay);
                    overlayVisual.Opacity = 0.0f;
                    overlayVisual.Properties.InsertVector3("Translation", new Vector3(0.0f, 14.0f, 0.0f));
                    FirstRunOverlay.Visibility = Visibility.Visible;
                    FirstRunOverlay.UpdateLayout();
                });
                // Yield one frame so FirstRunLogoPlaceholder has real layout bounds
                await Task.Delay(32, token);
                Task flyTask = NovaSplash.FlyLogoToTargetAsync(FirstRunLogoPlaceholder, token);
                // Overlap onboarding UI entrance (~60% into the 0.62s flight)
                await Task.Delay(350, token);
                await RunOnUiAsync(() =>
                {
                    FirstRunOverlay.IsHitTestVisible = true;
                    RevealFirstRunOverlay();
                    App.WriteStartupTrace("Startup: OnboardingVisible=true, waiting for user");
                });
                await flyTask;
                await _firstRunCompleted.Task;
                token.ThrowIfCancellationRequested();
                await NovaSplash.FlyLogoBackAsync(token);
                token.ThrowIfCancellationRequested();
            }

            await RunOnUiAsync(() =>
            {
                StartupSplashOverlay.Visibility = Visibility.Visible;
                StartupSplashOverlay.Opacity = 1;
                NovaSplash.EnsureOrbitStarted();
                App.WriteStartupTrace("Startup: splash visible, ring draw-in & orbit ensured");
            });
            // Overlap audio device enumeration with the splash display off the UI thread.
            Task audioWarmupTask = PrewarmAudioEngineAsync(token);
            await Task.Delay(80);
            token.ThrowIfCancellationRequested();

            // Zero managed folders => the library is intentionally empty.
            // Purge any leftover orphan rows so nothing can resurface, and
            // never scan a default folder in this state.
            if (await Task.Run(() => _navigation.Database.GetManagedFolders().Count == 0, token))
                await Task.Run(() => _navigation.Database.PurgeAllTracksAndDependents(), token);
            // Verification only reads directory metadata, never tags or artwork.
            // Exact match: hydrate/render persisted library immediately; no scan.
            StartupLibraryDelta startupDelta;
            try
            {
                App.WriteStartupTrace("Startup: verifying library delta");
                startupDelta = await CheckStartupLibraryDeltaAsync(token);
                App.WriteStartupTrace($"Startup: delta added={startupDelta.Added} modified={startupDelta.Modified} removed={startupDelta.Removed} requiresScan={startupDelta.RequiresScan} changed={startupDelta.ChangedPaths.Count}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                App.WriteStartupTrace($"Startup library verification failed; syncing conservatively: {ex}");
                startupDelta = StartupLibraryDelta.InconclusiveMatch();
            }

            bool libraryChanged = startupDelta.RequiresScan;
            if (libraryChanged)
            {
                await RunOnUiAsync(() =>
                {
                    NovaSplash.SetEqWaveActive(true);
                    SetStartupStatus(startupDelta.FirstEmptyLibraryInitialization
                        ? "Scanning folders..."
                        : "Updating changed music files...");
                });
                // Brief delay so the status/splash frame paints, then run
                // the whole scan on the thread pool (its tag parsing + DB
                // writes must never occupy the UI thread - that froze the
                // orbit until the scan was nearly done).
                await Task.Delay(80);
                App.WriteStartupTrace("Startup: scan starting on thread pool");
                await Task.Run(() => _scanner.RefreshAndSyncLibraryAsync(token), token); // incremental + prune; unchanged tracks untouched
                App.WriteStartupTrace("Startup: scan finished");
            }
            token.ThrowIfCancellationRequested();

            App.WriteStartupTrace("Startup: refreshing counts/home/tracks");
            await _shell.Library.RefreshCountsAndHomeAsync(token);
            await _shell.Library.LoadAllTracksAsync(token);
            _navigation.InvalidateCache();
            _routeViews.Clear();
        _cachedLibraryTrackCount = null;
            _heroSourceContexts.Clear();

            var tracks = await Task.Run(() => _navigation.Database.GetManagedFolderTracks(), token);
            var changedPaths = new HashSet<string>(startupDelta.ChangedPaths, StringComparer.OrdinalIgnoreCase);
            var tracksToIndex = changedPaths.Count > 0
                ? tracks.Where(track => changedPaths.Contains(NormalizeStartupPath(track.FilePath))).ToList()
                : new List<MusicTrack>();
            App.WriteStartupTrace($"Startup: tracksToIndex={tracksToIndex.Count}");

            if (tracksToIndex.Count > 0)
            {
                await RunOnUiAsync(() => SetStartupStatus("Extracting metadata..."));
                await Task.Delay(80); // let the status/splash frame paint before indexing starts
                App.WriteStartupTrace("Startup: artwork extraction starting on thread pool");
                int completed = 0;
                long lastStatusTick = 0;
                var statusGate = new object();
                // Run the whole parallel indexing pass on the thread pool so
                // artwork/tag work never occupies the UI thread, and throttle
                // status writes to at most once per 100ms (checked every 5
                // files, always on completion): flooding the dispatcher with
                // per-file enqueues starved the render pipeline and made the
                // orbit appear frozen until extraction was nearly finished.
                await Task.Run(async () => await Parallel.ForEachAsync(
                    tracksToIndex,
                    new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4) },
                    async (track, cancellationToken) =>
                    {
                        try
                        {
                            await _images.IndexTrackArtworkAsync(track, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            App.WriteStartupTrace($"Startup artwork indexing failed for '{track.FilePath}': {ex}");
                        }

                        int count = Interlocked.Increment(ref completed);
                        if (count % 5 != 0 && count != tracksToIndex.Count) return;
                        long now = Environment.TickCount64;
                        lock (statusGate)
                        {
                            if (count != tracksToIndex.Count && now - lastStatusTick < 100) return;
                            lastStatusTick = now;
                        }
                        int snapshot = count;
                        int total = tracksToIndex.Count;
                        _uiDispatcher.TryEnqueue(() => SetStartupStatus($"Extracting metadata... {snapshot} / {total}"));
                    }).ConfigureAwait(false));
                await RunOnUiAsync(() =>
                {
                    NovaSplash.SetEqWaveActive(false);
                    SetStartupStatus("Preparing your music...");
                });
            }
            else
            {
                await RunOnUiAsync(() => NovaSplash.SetEqWaveActive(false));
            }

            token.ThrowIfCancellationRequested();
            // Route render: stage the first page underneath the splash. The
            // overlay stays up while the ring decelerates - the reveal below
            // is gated by the ring-stopped task, so Home entrance and ring
            // settle finish together with zero flicker (fast startup
            // included: the ring ALWAYS gets its 1.5s deceleration).
            bool homeRoute = _currentRoute.Page == "home";
            Task renderTask = homeRoute
                ? RenderRouteAsync(_currentRoute, dismissStartupSplash: true, animateStartupSplash: libraryChanged)
                : RenderRouteAsync(_currentRoute);
            Task warmupTask = PrewarmFirstScreenAndLibraryAsync(tracks, audioWarmupTask, token);
            // All REQUIRED startup work is complete: begin the splash's min-display
            // + 0.4s fade-out NOW while route render and background warmup overlap
            // underneath, and reveal only when all three complete (bounded by timeout).
            await RunOnUiAsync(NovaSplash.FinishLoading);
            await Task.WhenAll(renderTask, warmupTask, _novaRingStopped.Task); // work + warmup done AND ring settled
            await RunOnUiAsync(PrewarmHeroTransitionLayer); // only cheap shared Hero visual prewarm; tabs build on demand
            await RunOnUiAsync(() => SetStartupStatus("Ready"));
            _ = DismissNovaSplashAsync(); // ring settled: fade overlay, reveal shell (non-home routes; Home handled in RenderRouteAsync)
            _uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                _ = WarmTracksViewShellAfterStartupAsync(token)); // Tracks shell only, after startup settles
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"WinUI startup initialization failed: {ex}");
            App.PerfLog($"RunStartupInitializationAsync CRASH: {ex}");
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                File.AppendAllText(Path.Combine(desktop, "nova_crash.log"), $"{DateTimeOffset.Now:O} [RunStartupInitializationAsync]{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch { }
            // Error path: keep the existing error handling - surface the
            // failure text on the splash, then stop the ring and reveal the
            // shell. Never pretend loading succeeded by hiding the error.
            try
            {
                await RunOnUiAsync(() => SetStartupStatus("Library initialization failed"));
                await RunOnUiAsync(NovaSplash.FinishLoading); // ring decelerates to rest (idempotent)
                await _novaRingStopped.Task; // wait out the 1.5s deceleration so the error is readable
            }
            catch { }
            _ = DismissNovaSplashAsync(animate: false);
        }
        finally
        {
            if (_scanner is not null)
                _scanner.ProgressChanged -= StartupScan_ProgressChanged;
        }
    }

    private sealed record StartupLibraryDelta(
        int Added,
        int Modified,
        int Removed,
        bool FirstEmptyLibraryInitialization,
        bool Inconclusive,
        IReadOnlyList<string> ChangedPaths)
    {
        public bool RequiresScan => Added > 0 || Modified > 0 || Removed > 0 || FirstEmptyLibraryInitialization || Inconclusive;
        public static StartupLibraryDelta InconclusiveMatch() => new(0, 0, 0, false, true, Array.Empty<string>());
    }

    private async Task<StartupLibraryDelta> CheckStartupLibraryDeltaAsync(CancellationToken token)
    {
        // Only tracks that belong to an active managed folder participate in
        // startup verification (orphans must never look like live tracks).
        // ConfigureAwait(false) is load-bearing here: without it the
        // continuation resumes on the UI synchronization context and the
        // recursive enumeration + per-file metadata checks below would run
        // synchronously on the UI thread, starving the splash orbit for the
        // entire verification pass. The caller re-acquires the UI context
        // for its own status updates.
        var persistedTracks = await Task.Run(() => _navigation.Database.GetManagedFolderTracks(), token).ConfigureAwait(false);
        var persistedByPath = new Dictionary<string, MusicTrack>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in persistedTracks)
        {
            if (string.IsNullOrWhiteSpace(track.FilePath)) continue;
            persistedByPath[NormalizeStartupPath(track.FilePath)] = track;
        }

        var currentFiles = new List<string>();
        bool inconclusive = false;
        var scanRoots = GetStartupScanRoots(out bool rootsInconclusive);
        inconclusive |= rootsInconclusive;
        if (scanRoots.Count == 0 && persistedByPath.Count > 0) inconclusive = true;
        foreach (string folder in scanRoots)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(folder)) continue;
            if (!Directory.Exists(folder)) { inconclusive = true; continue; }
            try
            {
                foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
                {
                    token.ThrowIfCancellationRequested();
                    if (MusicScanner.IsMusicFile(file)) currentFiles.Add(NormalizeStartupPath(file));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { inconclusive = true; } // cannot prove no changes; scanner retries safely
        }

        currentFiles = currentFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var changedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int added = 0, modified = 0, removed = 0;

        foreach (string file in currentFiles)
        {
            if (!persistedByPath.TryGetValue(file, out var existing))
            {
                added++;
                changedPaths.Add(file);
                continue;
            }

            try
            {
                var info = new FileInfo(file);
                if (info.Exists)
                {
                    bool sizeChanged = existing.FileSize != info.Length;
                    bool timeChanged;
                    try
                    {
                        timeChanged = Math.Abs((info.LastWriteTimeUtc - DateTimeOffset.FromUnixTimeSeconds(existing.DateModified).UtcDateTime).TotalSeconds) > 2;
                    }
                    catch { timeChanged = true; }
                    if (sizeChanged || timeChanged)
                    {
                        modified++;
                        changedPaths.Add(file);
                    }
                }
            }
            catch { inconclusive = true; }
        }

        foreach (var (path, _) in persistedByPath)
        {
            if (File.Exists(path)) continue;
            removed++;
            // scanner owns trusted deletion safety; it rechecks roots before pruning.
        }

        // If directory enumeration was incomplete, absence can't prove removal,
        // but conservative scan is still preferable to incorrectly taking fast path.
        bool firstEmptyLibraryInitialization = persistedByPath.Count == 0 && (currentFiles.Count > 0 || inconclusive);
        return new StartupLibraryDelta(added, modified, removed, firstEmptyLibraryInitialization, inconclusive, changedPaths.ToList());
    }

    private IReadOnlyList<string> GetStartupScanRoots(out bool inconclusive)
    {
        inconclusive = false;
        var db = _navigation.Database;
        // Strictly the active managed folders. With none, there are no scan
        // roots: never re-scan a default/OS Music folder and resurrect ghosts.
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in db.GetManagedFolders())
            if (!string.IsNullOrWhiteSpace(folder.Path)) folders.Add(folder.Path);

        var roots = new List<string>();
        foreach (string folder in folders.OrderBy(f => f.Length))
        {
            string normalizedRoot;
            try
            {
                normalizedRoot = Path.GetFullPath(folder.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch { inconclusive = true; continue; }
            if (!roots.Any(root => PathContainment.IsWithin(normalizedRoot, root))) roots.Add(normalizedRoot);
        }
        return roots;
    }

    private static string NormalizeStartupPath(string path)
    {
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    private static Task PrewarmAudioEngineAsync(CancellationToken token)
    {
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested) return;
            try
            {
                _ = AudioEngine.GetOutputDevices();
                App.WriteStartupTrace("Startup warmup: audio output devices enumerated");
            }
            catch (Exception ex)
            {
                App.WriteStartupTrace($"Startup warmup: audio prewarm skipped ({ex.Message})");
            }
        }, token);
    }

    private async Task PrewarmFirstScreenAndLibraryAsync(
        IReadOnlyList<MusicTrack> tracks,
        Task audioWarmupTask,
        CancellationToken token)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromMilliseconds(1800));
        CancellationToken warmupToken = timeoutCts.Token;

        try
        {
            Task playlistsTask = Task.Run(() =>
            {
                if (warmupToken.IsCancellationRequested) return;
                _ = _navigation.Database.GetAllPlaylists();
                _ = _navigation.Database.GetAlbumCards();
            }, warmupToken);

            var previewTracks = tracks
                .Where(t => !string.IsNullOrWhiteSpace(t.FilePath))
                .GroupBy(t => string.IsNullOrWhiteSpace(t.Album) ? t.FilePath : $"{t.Album}\0{t.AlbumArtist}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Take(16)
                .ToList();

            Task artworkTask = previewTracks.Count == 0
                ? Task.CompletedTask
                : Task.Run(async () =>
                {
                    await Parallel.ForEachAsync(
                        previewTracks,
                        new ParallelOptions
                        {
                            CancellationToken = warmupToken,
                            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
                        },
                        async (track, ct) =>
                        {
                            try
                            {
                                await _images.GetAlbumArtAsync(
                                    track,
                                    filePath: null,
                                    ImageQuality.Thumbnail,
                                    ImagePriority.Visible,
                                    cancellationToken: ct,
                                    useFallback: false).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                            catch { }
                        }).ConfigureAwait(false);
                }, warmupToken);

            await Task.WhenAll(playlistsTask, artworkTask, audioWarmupTask).WaitAsync(TimeSpan.FromMilliseconds(1800), token);
            App.WriteStartupTrace($"Startup warmup: preloaded {previewTracks.Count} cover thumbnails, playlists, and audio engine");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            App.WriteStartupTrace("Startup warmup: timed out after 1800ms; proceeding with reveal");
        }
        catch (OperationCanceledException)
        {
            App.WriteStartupTrace("Startup warmup: timed out after 1800ms; proceeding with reveal");
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Startup warmup skipped: {ex.Message}");
        }
    }

    /// <summary>Very light post-startup warmup: cache only the realized-later
    /// Tracks shell, not off-screen tabs/artwork. No attach, UpdateLayout,
    /// rendering, image decode, or _navigation other-tab cache work.</summary>
    private async Task WarmTracksViewShellAfterStartupAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(600, token);
            token.ThrowIfCancellationRequested();

            var tracksState = new NavigationState("library", "songs", TrackLayout: _trackLayout);
            string routeKey = RouteKey(tracksState);
            if (_currentRoute.Page != "home" || _routeViews.ContainsKey(routeKey)) return; // user hasn't navigated away / already built

            var data = await _navigation.LoadAsync(tracksState, token); // metadata only; never _images
            token.ThrowIfCancellationRequested();

            await RunOnUiAsync(() =>
            {
                if (_currentRoute.Page != "home" || _routeViews.ContainsKey(routeKey)) return;
                _routeViews[routeKey] = BuildNavigationPage(tracksState, data); // shell + ItemsSource; not mounted/measured
                // Deliberately no artwork, no _images, no other tabs, no TabPrewarmHost.
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Tracks shell warmup skipped: {ex.Message}");
        }
    }

    private async Task RebuildLibraryTabViewsAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await RenderRouteAsync(_currentRoute, pushHistory: false); // re-render current; other tabs stay on-demand
    }

    // Single status write point for the NOVA splash: drives the loading
    // control's StatusText (the one visible TextBlock, below the logo).
    // SetStatus marshals to the UI thread when called off-thread and never
    // touches the ring animation.
    private void SetStartupStatus(string message)
        => NovaSplash.SetStatus(message);

    // The scanner raises ProgressChanged once per parsed file from its
    // background thread; enqueueing every one floods the UI dispatcher and
    // starves rendering (the orbit looked frozen during long scans).
    // Throttle to at most one status write per 100ms.
    private long _lastStartupScanStatusTick;
    private void StartupScan_ProgressChanged(object? sender, int count)
    {
        long now = Environment.TickCount64;
        long last = Interlocked.Read(ref _lastStartupScanStatusTick);
        if (now - last < 100) return;
        if (Interlocked.CompareExchange(ref _lastStartupScanStatusTick, now, last) != last) return;
        _uiDispatcher.TryEnqueue(() => SetStartupStatus($"Scanning folders... {count} tracks"));
    }

    // NOVA splash sequence: the ring's deceleration is the reveal gate.
    // RunStartupInitializationAsync finishes ALL required work, then calls
    // NovaLoader.FinishLoading() - the ring decelerates for 1.5s while the
    // route renders underneath. LoadingAnimationStopped only latches this
    // task; the render paths await it so the overlay never hides before
    // BOTH the ring has settled and the content is staged (no blank frame,
    // no flicker). Optional background warmup never gates the reveal.
    private readonly TaskCompletionSource<bool> _novaRingStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _novaSplashDismissed;

    // First-run welcome gate: RunStartupInitializationAsync parks on this
    // task while FirstRunOverlay is up (first launch only); the Add/Skip
    // handlers complete it after the 0.35s fade-out, and startup then
    // continues into the normal NovaLoadingScreen scan/load underneath.
    private readonly TaskCompletionSource<bool> _firstRunCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _firstRunDismissed;
    private bool _firstRunFolderPickInProgress;
    private int _firstRunStep;

    private void RevealFirstRunOverlay()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(FirstRunOverlay, true);
        var visual = ElementCompositionPreview.GetElementVisual(FirstRunOverlay);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var duration = TimeSpan.FromSeconds(0.38);

        var opAnim = compositor.CreateScalarKeyFrameAnimation();
        opAnim.Duration = duration;
        opAnim.InsertKeyFrame(0.0f, 0.0f);
        opAnim.InsertKeyFrame(1.0f, 1.0f, ease);

        var transAnim = compositor.CreateVector3KeyFrameAnimation();
        transAnim.Duration = duration;
        transAnim.InsertKeyFrame(0.0f, new Vector3(0.0f, 14.0f, 0.0f));
        transAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);

        visual.StartAnimation("Opacity", opAnim);
        visual.StartAnimation("Translation", transAnim);
    }

    private void FirstRunBack_Click(object sender, RoutedEventArgs e)
    {
        if (_firstRunStep <= 0) return;
        _firstRunStep--;
        UpdateFirstRunStepVisuals(animate: true, forward: false);
    }

    private void FirstRunContinue_Click(object sender, RoutedEventArgs e)
    {
        if (_firstRunStep >= 2) return;
        _firstRunStep++;
        UpdateFirstRunStepVisuals(animate: true, forward: true);
    }

    private void UpdateFirstRunStepVisuals(bool animate, bool forward = true)
    {
        StackPanel[] steps = { FirstRunStep0, FirstRunStep1, FirstRunStep2 };
        for (int i = 0; i < steps.Length; i++)
        {
            steps[i].Visibility = i == _firstRunStep ? Visibility.Visible : Visibility.Collapsed;
        }

        Border[] dots = { FirstRunDot0, FirstRunDot1, FirstRunDot2 };
        var activeBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xA8, 0x7C, 0xFF));
        var inactiveBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        for (int i = 0; i < dots.Length; i++)
        {
            dots[i].Width = i == _firstRunStep ? 22 : 8;
            dots[i].Background = i == _firstRunStep ? activeBrush : inactiveBrush;
        }

        FirstRunBackButton.Visibility = _firstRunStep > 0 ? Visibility.Visible : Visibility.Collapsed;
        FirstRunContinueButton.Visibility = _firstRunStep < 2 ? Visibility.Visible : Visibility.Collapsed;

        if (!animate) return;
        var activePanel = steps[_firstRunStep];
        var visual = ElementCompositionPreview.GetElementVisual(activePanel);
        var compositor = visual.Compositor;
        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var duration = TimeSpan.FromMilliseconds(220);

        var opAnim = compositor.CreateScalarKeyFrameAnimation();
        opAnim.Duration = duration;
        opAnim.InsertKeyFrame(0.0f, 0.0f);
        opAnim.InsertKeyFrame(1.0f, 1.0f, ease);

        var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
        offsetAnim.Duration = duration;
        offsetAnim.InsertKeyFrame(0.0f, new Vector3(forward ? 24.0f : -24.0f, 0.0f, 0.0f));
        offsetAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);

        visual.StartAnimation("Opacity", opAnim);
        visual.StartAnimation("Offset", offsetAnim);
    }

    private void NovaLoader_LoadingAnimationStopped(object? sender, EventArgs e)
        => _novaRingStopped.TrySetResult(true);

    private Task DismissNovaSplashAsync(bool animate = true)
    {
        if (_novaSplashDismissed) return Task.CompletedTask;
        _novaSplashDismissed = true;
        if (!animate)
        {
            StartupSplashOverlay.Opacity = 0;
            StartupSplashOverlay.Visibility = Visibility.Collapsed;
            RootGrid.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 19, 22, 28));
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storyboard = new Storyboard();
        var animation = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(250)
        };
        Storyboard.SetTarget(animation, StartupSplashOverlay);
        Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            StartupSplashOverlay.Visibility = Visibility.Collapsed;
            RootGrid.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 19, 22, 28));
            completion.TrySetResult(true);
        };
        storyboard.Begin();
        return completion.Task;
    }

    // First-run welcome actions. Adding registers the picked folder through
    // the same managed-folder service as AddManagedFolder_Click, but does
    // NOT scan here: the gated startup flow resumes right after the fade
    // and its normal verification/scan picks the new folder up exactly
    // once. Cancelling the picker simply returns to the welcome.
    private async void FirstRunAddFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_firstRunDismissed || _firstRunFolderPickInProgress) return;
        _firstRunFolderPickInProgress = true;
        try
        {
            string? path = await Dialogs.PickFolderAsync("Select music folder");
            if (string.IsNullOrWhiteSpace(path)) return;
            if (_navigation.Database.GetManagedFolder(path) is null)
            {
                var folder = new ManagedMusicFolder { Path = path, Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), Enabled = true, AddedDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
                if (string.IsNullOrWhiteSpace(folder.Name)) folder.Name = path;
                _navigation.Database.AddManagedFolder(folder);
            }
            _settingsService.IsFirstRun = false;
            await DismissFirstRunOverlayAsync();
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"First-run folder pick failed: {ex}");
            try { await Dialogs.ShowMessageAsync("Add folder", ex.Message); } catch { }
        }
        finally
        {
            _firstRunFolderPickInProgress = false;
        }
    }

    private async void FirstRunSkip_Click(object sender, RoutedEventArgs e)
    {
        if (_firstRunDismissed) return;
        _settingsService.IsFirstRun = false;
        await DismissFirstRunOverlayAsync();
    }

    // Fades the welcome out over 0.35s, collapses it, and only then releases
    // the startup gate so the NovaLoadingScreen scan/load begins underneath
    // a fully-retired overlay (same Storyboard pattern as the splash fade).
    private Task DismissFirstRunOverlayAsync(bool animate = true)
    {
        if (_firstRunDismissed) return Task.CompletedTask;
        _firstRunDismissed = true;
        FirstRunOverlay.IsHitTestVisible = false;
        if (!animate)
        {
            FirstRunOverlay.Opacity = 0;
            FirstRunOverlay.Visibility = Visibility.Collapsed;
            FirstRunOverlay.Opacity = 1;
            _firstRunCompleted.TrySetResult(true);
            return Task.CompletedTask;
        }
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var storyboard = new Storyboard();
        var animation = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(220)
        };
        Storyboard.SetTarget(animation, FirstRunOverlay);
        Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Children.Add(animation);
        // Release startup gate immediately so FlyLogoBackAsync runs concurrently with the 0.22s fade
        _firstRunCompleted.TrySetResult(true);
        storyboard.Completed += (_, _) =>
        {
            FirstRunOverlay.Visibility = Visibility.Collapsed;
            FirstRunOverlay.Opacity = 1;
            completion.TrySetResult(true);
        };
        storyboard.Begin();
        return completion.Task;
    }

    private void OnActivated(object sender, WindowActivatedEventArgs args)
    {
        UpdateWindowStatus();
        RefreshTitleBarRegionsOnActivation();
    }

    private void StopDrawerRenderLoop()
    {
        if (_drawerRenderHandler is not null)
        {
            CompositionTarget.Rendering -= _drawerRenderHandler;
            _drawerRenderHandler = null;
        }
    }

    private void SetActiveTrackTableDrawerTransition(bool active)
    {
        foreach (var table in _trackTables.Values)
            table.SetLayoutFrozen(active);

        if (RouteContentHost.Content is not FrameworkElement content) return;
        foreach (var list in FindDescendants<ListView>(content))
        {
            var panel = FindDescendants<ItemsStackPanel>(list).FirstOrDefault();
            if (panel is null) continue;
            foreach (var child in panel.Children)
            {
                if (child is ListViewItem itemContainer && itemContainer.ContentTemplateRoot is TrackTableRow row)
                    row.SetDrawerTransitionActive(active);
            }
        }
    }

    private void UpdateDrawerBrandName(bool isOpen, bool animate)
    {
        const double collapsedOffsetX = -12d;
        const double collapsedCapsuleWidth = 52d;
        const double expandedCapsuleWidth = 216d;
        // Match NavigationSidebar's uniform squircle radius (16 both states);
        // the old 26/22 targets snapped the radius at transition completion.
        const double collapsedCapsuleRadius = 16d;
        const double expandedCapsuleRadius = 16d;
        const double railClearanceOffset = 16d; // 10 DIP left margin + 6 DIP breathing gap (68 <-> 232)
        int generation = ++_drawerAnimGeneration;
        StopDrawerRenderLoop();
        var translate = (TranslateTransform)AppBrandName.RenderTransform;
        double targetCapsuleWidth = isOpen ? expandedCapsuleWidth : collapsedCapsuleWidth;
        double targetCapsuleRadius = isOpen ? expandedCapsuleRadius : collapsedCapsuleRadius;
        double targetRailWidth = targetCapsuleWidth + railClearanceOffset;

        if (!animate || !AppBrandName.IsLoaded)
        {
            _isDrawerTransitionActive = false;
            if (_activeFlipContainers.Count > 0 || _activeFlipList is not null)
                ResetActiveTrackGridFlip();
            SetActiveTrackTableDrawerTransition(false);
            if (CurrentRouteRootForLayout() is FrameworkElement resetRoot
                && FindDescendants<ListView>(resetRoot).FirstOrDefault() is { } resetList)
                resetList.IsHitTestVisible = true;
            RightContentGrid.RenderTransform = null;
            RightContentGrid.Clip = null;
            TitleHeaderGrid.RenderTransform = null;
            LibraryTabStrip.RenderTransform = null;
            AppBrandName.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
            AppBrandName.Opacity = isOpen ? 1 : 0;
            translate.X = isOpen ? 0 : collapsedOffsetX;
            AppBrandName.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, -10, isOpen ? expandedCapsuleWidth - 60 : 0, 80) };
            NavigationSidebar.CompleteHostTransition(isOpen);
            ShellRailSpacer.Width = targetRailWidth;
            // Recompute grid metrics at the final width even on the
            // non-animated path, so no stale ItemWidth lock can survive.
            ResizeCurrentRouteList(fromDrawerSettle: true);
            return;
        }

        if (isOpen && AppBrandName.Visibility != Visibility.Visible)
        {
            AppBrandName.Opacity = 0;
            translate.X = collapsedOffsetX;
            AppBrandName.Visibility = Visibility.Visible;
        }

        double startCapsuleWidth = NavigationSidebar.CurrentCapsuleWidth;
        double startCapsuleRadius = NavigationSidebar.CurrentCapsuleRadius;
        double startOpacity = AppBrandName.Opacity;
        double targetOpacity = isOpen ? 1d : 0d;
        double startOffsetX = translate.X;
        double targetOffsetX = isOpen ? 0d : collapsedOffsetX;

        _isDrawerTransitionActive = true;
        SetActiveTrackTableDrawerTransition(true);
        ListView? transitionList = CurrentRouteRootForLayout() is FrameworkElement transitionRoot
            ? FindDescendants<ListView>(transitionRoot).FirstOrDefault()
            : null;
        bool isFlipTarget = transitionList?.Tag is NavigationState transitionState && IsFlipGrid(transitionState);
        if (transitionList is not null)
        {
            transitionList.IsHitTestVisible = false;
            ResetCollectionGridFadeVisual(transitionList);
        }
        // CacheLength 1.0 -> 0.0 for the slide: belt-and-braces alongside
        // the frozen spacer - no per-frame layout runs during the drawer,
        // and the settle reflow re-realizes the buffer in that single pass.
        ItemsStackPanel? transitionPanel = transitionList is null
            ? null
            : FindDescendants<ItemsStackPanel>(transitionList).FirstOrDefault();
        if (transitionPanel is not null && Math.Abs(transitionPanel.CacheLength - 0.0) > 0.01)
        {
            _drawerPanelCacheRestore = transitionPanel.CacheLength;
            transitionPanel.CacheLength = 0.0;
        }
        else
        {
            _drawerPanelCacheRestore = null;
        }
        // Live secondary-column channel, captured ONCE per toggle: the
        // header grid + table state for this list, the SECONDARY visible
        // column index (the Pixel flex partner of the Star primary), and
        // the realized visible row snapshot (CacheLength is 0 now, so this
        // is just the ~10-15 on-screen rows). Zero FindDescendants per
        // frame; cleared at settle and on superseded toggles.
        _drawerSecondaryRows = null;
        _drawerSecondaryIndex = -1;
        _drawerSecondaryHeader = null;
        _drawerSecondaryTable = null;
        if (transitionList is not null
            && !isFlipTarget
            && _trackHeaderChannel.TryGetValue(transitionList, out var headerChannel))
        {
            // Secondary = the SECOND visible column (primary Star squeezes
            // natively via the spacer-driven layout pass).
            int secondary = -1;
            int visibleSeen = 0;
            for (int i = 0; i < headerChannel.Table.Columns.Count; i++)
            {
                if (!headerChannel.Table.Columns[i].IsVisible) continue;
                visibleSeen++;
                if (visibleSeen == 2) { secondary = i; break; }
            }
            if (secondary >= 0)
            {
                _drawerSecondaryIndex = secondary;
                _drawerSecondaryHeader = headerChannel.Header;
                _drawerSecondaryTable = headerChannel.Table;
                _drawerSecondaryRows = FindDescendants<TrackTableRow>(transitionList).ToList();
                // Pre-toggle realized viewport (excl. scrollbar) for exact
                // per-frame prediction: viewport_new = viewport_old -
                // (spacer_new - spacer_old). Feeding the prediction into
                // SetViewportWidth keeps the secondary width fresh on the
                // SAME frame (no one-frame lag behind the Star primary);
                // the later SizeChanged-driven sync with the real width is
                // a <1px no-op (self-healing if a scrollbar flips).
                var startScroll = FindDescendants<ScrollViewer>(transitionList).FirstOrDefault();
                _drawerStartViewport = startScroll is { ViewportWidth: > 0 } ? startScroll.ViewportWidth : 0;
                _drawerStartSpacer = startCapsuleWidth + railClearanceOffset;
            }
        }
        RightContentGrid.RenderTransform = null;
        RightContentGrid.Clip = null;
        TitleHeaderGrid.RenderTransform = null;
        LibraryTabStrip.RenderTransform = null;
        NavigationSidebar.ApplyTransitionDimensions(startCapsuleWidth, startCapsuleRadius);
        // Seeded at the start width; the render handler tracks the capsule
        // live per frame (1px threshold) so the title bar and table squeeze
        // smoothly in lockstep with the sidebar. Settle commits the final
        // width exactly once.
        ShellRailSpacer.Width = startCapsuleWidth + railClearanceOffset;
        if (isFlipTarget)
        {
            // Always run the FLIP (single or rapid toggle): StartTrackGridFlip
            // first stops any conflicting previous animation cleanly (without
            // an extra UpdateLayout) and then inverts FIRST â†’ LAST for the
            // latest target layout.
            StartTrackGridFlip(transitionList, startCapsuleWidth + railClearanceOffset, targetRailWidth, exactColumns: true);
        }

        const double durationMs = 200d;
        long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        // 1px spacer-delta threshold: skip the XAML width write (and the
        // layout pass it queues) for sub-pixel frame deltas.
        double lastAppliedSpacerWidth = double.NaN;
        // Closure locals of the secondary-column channel.
        var secondaryRows = _drawerSecondaryRows;
        int secondaryIndex = _drawerSecondaryIndex;
        var secondaryHeader = _drawerSecondaryHeader;
        var secondaryTable = _drawerSecondaryTable;

        _drawerRenderHandler = (_, _) =>
        {
            if (generation != _drawerAnimGeneration)
            {
                StopDrawerRenderLoop();
                // Superseded mid-flight: the new toggle's own start block
                // re-seeds the spacer, re-zeros the panel CacheLength with a
                // fresh save, and rebuilds this channel - drop the stale
                // snapshot so it is never touched again.
                _drawerSecondaryRows = null;
                _drawerSecondaryIndex = -1;
                _drawerSecondaryHeader = null;
                _drawerSecondaryTable = null;
                return;
            }

            double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000d / System.Diagnostics.Stopwatch.Frequency;
            double t = Math.Clamp(elapsedMs / durationMs, 0d, 1d);
            double eased = 1d - Math.Pow(1d - t, 3d);

            double capsuleWidth = startCapsuleWidth + ((targetCapsuleWidth - startCapsuleWidth) * eased);
            double capsuleRadius = startCapsuleRadius + ((targetCapsuleRadius - startCapsuleRadius) * eased);
            // Live synchronized squeeze per frame: the capsule clip/geometry
            // follow the compositor PropertySet and the rail spacer tracks
            // the capsule width (1px delta threshold skips sub-pixel writes),
            // so the title bar and table columns compress in perfect
            // lockstep with the sidebar - no frozen UI, no overlap.
            NavigationSidebar.ApplyTransitionDimensions(capsuleWidth, capsuleRadius);
            double targetSpacerWidth = capsuleWidth + railClearanceOffset;
            if (double.IsNaN(lastAppliedSpacerWidth) || Math.Abs(targetSpacerWidth - lastAppliedSpacerWidth) >= 1.0)
            {
                lastAppliedSpacerWidth = targetSpacerWidth;
                ShellRailSpacer.Width = targetSpacerWidth;
                // Live secondary-column squeeze: predict this frame's
                // viewport from the spacer delta and feed it into the
                // flex-only SetViewportWidth SYNCHRONOUSLY, so the state's
                // secondary GridWidth is fresh on this very frame (no
                // one-frame lag behind the Star primary). The later
                // SizeChanged-driven sync with the real width is a <1px
                // no-op (self-healing if a scrollbar flips).
                if (secondaryTable is not null && secondaryHeader is not null && secondaryIndex >= 0
                    && _drawerStartViewport > 0)
                {
                    double predictedViewport = Math.Max(0, _drawerStartViewport - (targetSpacerWidth - _drawerStartSpacer));
                    if (predictedViewport > 0)
                        secondaryTable.SetViewportWidth(predictedViewport, flexOnly: true);
                    var secondaryWidth = secondaryTable.Columns[secondaryIndex].GridWidth;
                    if (secondaryWidth.GridUnitType == GridUnitType.Pixel)
                    {
                        var headerDefinition = secondaryHeader.ColumnDefinitions[secondaryIndex + 1];
                        if (headerDefinition.Width.GridUnitType == GridUnitType.Pixel
                            && Math.Abs(headerDefinition.Width.Value - secondaryWidth.Value) < 0.5)
                        {
                            // within half a pixel: nothing to write
                        }
                        else if (!headerDefinition.Width.Equals(secondaryWidth))
                            headerDefinition.Width = secondaryWidth;
                        if (secondaryRows is not null)
                            foreach (var row in secondaryRows)
                                row.ApplyDrawerSecondaryWidth(secondaryIndex);
                    }
                }
            }
            // Fade retiming on the same eased clock: expand fades in delayed
            // (last 85%), collapse fades out within the first 65%; slide X
            // stays on the full eased progress.
            double fadeT = isOpen
                ? Math.Clamp((eased - 0.15) / 0.85, 0, 1)
                : Math.Clamp((0.65 - eased) / 0.65, 0, 1);
            AppBrandName.Opacity = isOpen
                ? startOpacity + (targetOpacity - startOpacity) * fadeT
                : startOpacity * fadeT;
            translate.X = startOffsetX + ((targetOffsetX - startOffsetX) * eased);
            // Clip the title to the live sidebar width via one reusable
            // geometry: per-frame Rect writes only, no allocation. The
            // XAML-declared clip (width 0) and the non-animated path both
            // attach other instances, so compare by reference - ??= would
            // keep a foreign clip attached and the Rect writes would land
            // on a detached geometry (title stuck invisible when expanded).
            if (!ReferenceEquals(AppBrandName.Clip, _drawerBrandClip))
            {
                _drawerBrandClip ??= new RectangleGeometry();
                AppBrandName.Clip = _drawerBrandClip;
            }
            _drawerBrandClip.Rect = new Windows.Foundation.Rect(0, -10, Math.Max(0, capsuleWidth - 60), 80);

            if (t < 1d) return;

            StopDrawerRenderLoop();
            bool stillOpen = NavigationSidebar.IsExpanded;
            AppBrandName.Visibility = stillOpen ? Visibility.Visible : Visibility.Collapsed;
            AppBrandName.Opacity = stillOpen ? 1d : 0d;
            translate.X = stillOpen ? 0d : collapsedOffsetX;
            NavigationSidebar.CompleteHostTransition(stillOpen);
            // Single layout commit: the live squeeze already ended within a
            // pixel of this value, so the settle write is visually seamless.
            ShellRailSpacer.Width = (stillOpen ? expandedCapsuleWidth : collapsedCapsuleWidth) + railClearanceOffset;
            // Channel complete: clear the secondary-column snapshot so no
            // stale row set is ever touched after the settle reflow.
            _drawerSecondaryRows = null;
            _drawerSecondaryIndex = -1;
            _drawerSecondaryHeader = null;
            _drawerSecondaryTable = null;
            // Restore the panel's normal CacheLength before the settle
            // reflow so the buffer re-realizes in that single layout pass.
            if (_drawerPanelCacheRestore is { } cacheRestore && transitionPanel is not null)
                transitionPanel.CacheLength = cacheRestore;
            _drawerPanelCacheRestore = null;
            _isDrawerTransitionActive = false;
            if (_activeFlipContainers.Count > 0 || _activeFlipList is not null)
                ResetActiveTrackGridFlip();
            if (transitionList is not null)
            {
                transitionList.IsHitTestVisible = true;
                ResetCollectionGridFadeVisual(transitionList);
            }
            SetActiveTrackTableDrawerTransition(false);
            if (transitionList is not null)
            {
                // No fixed-width lock may survive the toggle: clear any flip
                // pin unconditionally (not only via _activeFlipList).
                transitionList.Width = double.NaN;
                transitionList.HorizontalAlignment = HorizontalAlignment.Stretch;
            }
            // The render handler above already returned early for a
            // superseded drawer generation, so this settle always runs.
            ResizeCurrentRouteList(fromDrawerSettle: true);
            UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);
        };
        CompositionTarget.Rendering += _drawerRenderHandler;
    }

    private void ResetActiveTrackGridFlip()
    {
        foreach (var container in _activeFlipContainers)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(container);
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Scale = Vector3.One;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        _activeFlipContainers.Clear();
        _activeFlipFlights.Clear();
        _activeFlipStartTicks = 0;
        if (_activeFlipList is not null)
        {
            if (!double.IsNaN(_activeFlipList.Width))
                _activeFlipList.Width = double.NaN;
            _activeFlipList.HorizontalAlignment = HorizontalAlignment.Stretch;
            _activeFlipList = null;
        }
    }

    private void ScheduleTrackGridResizeFlip(ListView list, bool exactColumns = false)
    {
        if (_isDrawerTransitionActive) return;
        // Direct pipeline for every grid kind: no coalescing wrapper (it
        // silently deferred most flips until they were dropped).
        StartTrackGridFlip(list, ShellRailSpacer.Width, ShellRailSpacer.Width, exactColumns);
    }

    private void StartTrackGridFlip(ListView? list, double startRailWidth, double targetRailWidth, bool exactColumns = false)
    {
        if (list is null || list.Visibility != Visibility.Visible || list.Items.Count == 0
            || list.Tag is not NavigationState state || !IsFlipGrid(state))
        {
            if (_activeFlipContainers.Count > 0 || _activeFlipList is not null)
                ResetActiveTrackGridFlip();
            return;
        }
        var panel = FindDescendants<ItemsWrapGrid>(list).FirstOrDefault();
        if (panel is null)
        {
            if (_activeFlipContainers.Count > 0 || _activeFlipList is not null)
                ResetActiveTrackGridFlip();
            return;
        }

        GridCardKind kind = IsTrackGrid(state)
            ? GridCardKind.Track
            : state.Tab == "artists"
                ? GridCardKind.Artist
                : state.Tab == "genres"
                    ? GridCardKind.Genre
                    : GridCardKind.Album;

        // 2-pre: compute target metrics matching ResolveGridAvailableWidth exactly.
        double shellWidth = ShellGrid.ActualWidth;
        if (!double.IsFinite(shellWidth) || shellWidth <= 32)
            return;
        double chromeInset = list.Padding.Left + list.Padding.Right + list.BorderThickness.Left + list.BorderThickness.Right;
        var scrollViewer = FindDescendants<ScrollViewer>(list).FirstOrDefault();
        double scrollbarInset = scrollViewer is { ComputedVerticalScrollBarVisibility: Visibility.Visible, ViewportWidth: > 0 }
            ? Math.Max(0.0, scrollViewer.ActualWidth - scrollViewer.ViewportWidth)
            : 0.0;
        double currentOuterWidth = Math.Max(32.0, shellWidth - startRailWidth);
        double targetOuterWidth = Math.Max(32.0, shellWidth - targetRailWidth);
        double targetAvailable = Math.Max(32.0, targetOuterWidth - chromeInset - scrollbarInset - panel.Margin.Left - panel.Margin.Right);
        var metrics = _collectionGridLayouts.GetValue(list, _ => new CollectionGridLayoutMetrics());
        // Drawer toggles are discrete 164px jumps: compute exact raw columns
        // (previousColumns: 0 disables hysteresis). Feeding back LastColumns
        // latched the previous count at wide widths â€” the flip itself writes
        // LastColumns, so every later toggle kept re-deciding against its own
        // output and columns never changed again in maximized windows.
        // Window-resize flips keep hysteresis (anti-flap during drags).
        GridMetrics computed = ComputeGridMetrics(kind, targetAvailable, exactColumns ? 0 : metrics.LastColumns);
        if (!double.IsFinite(computed.ItemWidth) || computed.ItemWidth <= 0)
            return;

        // 0. Neutralise every in-flight transform BEFORE capturing FIRST:
        // reading stale offsets corrupts the capture and cards bunch at the
        // edges. This pass is synchronous - no generation tokens, nothing
        // aborts mid-way.
        ResetActiveTrackGridFlip();

        // 1. FIRST: real on-screen position of every realized container in
        // the visible range. Transforms were neutralised above, so the
        // layout slot IS the on-screen position (scroll offset already folded
        // into TransformToVisual(list); reading stale flight state here is
        // what made mid-page FLIP jump). No viewport culling: the range comes
        // from the panel's realized window.
        double viewH = scrollViewer is { ViewportHeight: > 0 } ? scrollViewer.ViewportHeight : list.ActualHeight;
        (int start, int end) = GetVisibleIndexRange(list, panel);
        var firstRects = new List<(ListViewItem Container, int Index, Rect FirstRect)>();
        // Scroll anchor: first genuinely visible item + its viewport Y.
        // After a column-count change the pixel offset alone clamps to the
        // shrunk extent (scrollbar jumps to bottom) and mid-page items
        // recycle away before LAST; restoring the anchor fixes both.
        int anchorIndex = -1;
        double anchorLocalY = 0;
        for (int i = start; i <= end; i++)
        {
            if (list.ContainerFromIndex(i) is not ListViewItem container
                || container.ActualWidth <= 0
                || container.ActualHeight <= 0)
                continue;
            try
            {
                Rect slot = container.TransformToVisual(list).TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
                if (slot.Width > 0 && slot.Height > 0)
                {
                    firstRects.Add((container, i, slot));
                    if (anchorIndex < 0 && slot.Top < viewH && slot.Bottom > 0)
                    {
                        anchorIndex = i;
                        anchorLocalY = slot.Y;
                    }
                }
            }
            catch (InvalidOperationException) { }
        }
        // No early return when nothing was captured: the LAST step below must
        // still apply the target metrics, otherwise the panel keeps the
        // previous ItemWidth/columns and cards lock to a fixed size after
        // the first post-toggle resize (the invert loop simply no-ops).

        // 2. LAST: apply target layout once.
        _activeFlipList = list;
        if (targetOuterWidth > currentOuterWidth)
        {
            list.HorizontalAlignment = HorizontalAlignment.Left;
            list.Width = targetOuterWidth;
        }
        else if (!double.IsNaN(list.Width))
        {
            // Release a pin left by an earlier flip. Resize flips have no
            // completion callback, so a stale Width survived forever and the
            // grid stayed at the old column count until a sidebar toggle's
            // settle cleared it. Stretch to the real width instead.
            list.Width = double.NaN;
            list.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        metrics.LastColumns = computed.Columns;
        metrics.LastSlotWidth = computed.ItemWidth;
        metrics.ArtworkSize = computed.ArtworkSize;
        metrics.ItemHeight = computed.ItemHeight;
        SetGridPanelSize(panel, computed.ItemWidth, computed.ItemHeight, computed.Columns);
        try { list.UpdateLayout(); } catch (Exception) { }

        // Re-anchor: same top item at the same viewport Y under the new
        // column count (clamped to the scrollable range), so the scrollbar
        // never jumps to the bottom and the captured items stay realized
        // in the middle of the page for LAST.
        if (scrollViewer is not null && anchorIndex >= 0)
        {
            double contentTop;
            if (list.ContainerFromIndex(anchorIndex) is ListViewItem anchorContainer)
            {
                try
                {
                    var anchorSlot = anchorContainer.TransformToVisual(list)
                        .TransformBounds(new Rect(0, 0, anchorContainer.ActualWidth, anchorContainer.ActualHeight));
                    contentTop = anchorSlot.Y + scrollViewer.VerticalOffset;
                }
                catch (InvalidOperationException)
                {
                    contentTop = Math.Max(0, anchorIndex / Math.Max(1, computed.Columns)) * computed.ItemHeight;
                }
            }
            else
            {
                contentTop = Math.Max(0, anchorIndex / Math.Max(1, computed.Columns)) * computed.ItemHeight;
            }
            double desired = Math.Clamp(contentTop - anchorLocalY, 0, Math.Max(0, scrollViewer.ScrollableHeight));
            if (Math.Abs(desired - scrollViewer.VerticalOffset) > 0.5)
                scrollViewer.ScrollToVerticalOffset(desired);
            // Force the offset to commit and the anchored viewport to
            // re-realise BEFORE reading LAST rects: reading them earlier
            // captured stale coordinates / not-yet-realized containers,
            // which flickered cards out and back in mid-page.
            try { scrollViewer.UpdateLayout(); } catch (Exception) { }
        }

        // 3. INVERT & PLAY: pure GPU Composition Translation + Scale over 240ms
        // using CubicBezier(0.333333, 1, 0.666667, 1) == 1 - (1 - t)^3.
        _activeFlipStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        var easing = ElementCompositionPreview.GetElementVisual(list).Compositor
            .CreateCubicBezierEasingFunction(new Vector2(0.333333f, 1f), new Vector2(0.666667f, 1f));
        var duration = TimeSpan.FromMilliseconds(240);
        foreach (var (container, capturedIndex, firstRect) in firstRects)
        {
            if (container.ActualWidth <= 0 || container.ActualHeight <= 0)
                continue;
            // Recycled to a different item during relayout: never animate a
            // seat this container no longer holds.
            if (list.IndexFromContainer(container) != capturedIndex)
                continue;
            Rect lastRect;
            try
            {
                lastRect = container.TransformToVisual(list).TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            }
            catch (InvalidOperationException) { continue; }
            // Both reads must be genuine: finite, non-empty, from the exact
            // same captured index (checked above).
            if (!double.IsFinite(firstRect.X) || !double.IsFinite(firstRect.Y)
                || !double.IsFinite(lastRect.X) || !double.IsFinite(lastRect.Y)
                || firstRect.Width <= 1 || firstRect.Height <= 1
                || !double.IsFinite(firstRect.Width) || !double.IsFinite(firstRect.Height)
                || lastRect.Width <= 1 || lastRect.Height <= 1
                || !double.IsFinite(lastRect.Width) || !double.IsFinite(lastRect.Height))
                continue;
            // No culling, no crazy-wrap guards, no delta clamping: every
            // captured container animates from its captured First to its
            // settled Last. Containers newly realized during the layout pass
            // are not in firstRects and stay at identity.
            float dx = (float)(firstRect.X - lastRect.X);
            float dy = (float)(firstRect.Y - lastRect.Y);
            // Per-kind scale: fixed-height rectangular Track/Folder cards
            // keep sy = 1 ALWAYS (uniform sy stretched them vertically and
            // bounced back) - only TranslateX/Y + ScaleX animate. Aspect-
            // scaled Artist/Album/Genre cards use the exact rect ratios on
            // both axes. CenterPoint is pinned to (0,0) below so dx/dy from
            // the top-left corners map 1:1 with zero drift.
            float sx = (float)Math.Clamp(firstRect.Width / lastRect.Width, 0.2, 5.0);
            float sy = kind == GridCardKind.Track
                ? 1f
                : (float)Math.Clamp(firstRect.Height / lastRect.Height, 0.2, 5.0);
            if (Math.Abs(dx) < 0.5f && Math.Abs(dy) < 0.5f && Math.Abs(sx - 1f) < 0.005f && Math.Abs(sy - 1f) < 0.005f)
                continue;

            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(container);
                // Only enable the Translation property once per visual; the
                // repeated enable/insert cycle per click was measurable churn.
                if (visual.Properties.TryGetVector3("Translation", out _) != CompositionGetValueStatus.Succeeded)
                    ElementCompositionPreview.SetIsTranslationEnabled(container, true);
                var compositor = visual.Compositor;
                visual.CenterPoint = Vector3.Zero;

                var translationAnim = compositor.CreateVector3KeyFrameAnimation();
                translationAnim.Duration = duration;
                translationAnim.InsertKeyFrame(0f, new Vector3(dx, dy, 0f));
                translationAnim.InsertKeyFrame(1f, Vector3.Zero, easing);

                var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.Duration = duration;
                scaleAnim.InsertKeyFrame(0f, new Vector3(sx, Math.Abs(sy - 1f) >= 0.005f ? sy : 1f, 1f));
                scaleAnim.InsertKeyFrame(1f, Vector3.One, easing);

                visual.StartAnimation("Translation", translationAnim);
                visual.StartAnimation("Scale", scaleAnim);
                _activeFlipContainers.Add(container);
                _activeFlipFlights[container] = (dx, dy, sx, sy);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

    }

    /// <summary>Neutralises a card's flip visuals (used for culled/off-screen
    /// containers so nothing keeps animating behind the viewport).</summary>
    private static void ResetContainerFlipVisual(ListViewItem container)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(container);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static void ResetCollectionGridFadeVisual(ListView list)
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(list);
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private void OnWindowMessage(uint message, nint wParam, nint lParam)
    {
        if (!_shellReady) return;
        _tray.HandlesMessage(message, lParam);
        _windowsIntegration.HandleWindowMessage(message, wParam);
    }

    private void UpdateWindowStatus()
    {
        if (!_shellReady || ContentFrame.Content is not Pages.ShellPage) return;
        WindowStatusText.Text = $"{_platform.CurrentDpi} DPI Â· {_platform.Bounds.Width} Ã— {_platform.Bounds.Height} px Â· minimum 1116 Ã— 650 DIP";
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        BottomPlayerSurface.UpdateAdaptiveSliderContrast(_themes.Settings.Dim / 255d, _themes.Settings.Blur, WallpaperLayer.WallpaperLuminance);
        NowPlayingSurface?.UpdateAdaptiveSliderContrast(_themes.Settings.Dim / 255d, _themes.Settings.Blur);
        ShellContent.Appearance.UpdateAdaptiveSliderContrast(_themes.Settings.Dim / 255d, _themes.Settings.Blur, WallpaperLayer.WallpaperLuminance);

        // Update adaptive table surface. "Wallpaper theme" = a wallpaper is
        // actually rendered behind the UI (it always is in this shell); the
        // old check compared Settings.Theme to "Wallpaper", a name that does
        // not exist in ThemePalette.All and is rejected by SetTheme, so
        // isWallpaper was never true and k stayed 0 forever.
        bool isWallpaper = _themes.CurrentWallpaper is not null;
        Controls.AdaptiveTableSurface.UpdateFromWallpaperAlpha(
            (byte)Math.Clamp(_themes.Settings.Dim, 0, 255), isWallpaper);
    }

    private void WallpaperLuminance_Changed(object? sender, EventArgs e)
        => OnThemeChanged(sender, e);

    private void OnAdaptiveTableSurfaceChanged()
    {
        // Live k change (wallpaper alpha / theme switch): re-pull the adaptive
        // brushes on every realized track row. Headers and the outer frame are
        // rebuilt on the next navigation render, which reads the new k.
        if (RouteContentHost.Content is not FrameworkElement root) return;
        foreach (var row in FindDescendants<Controls.TrackTableRow>(root))
            row.RefreshAdaptiveSurfaces();
    }

    private void AppearancePage_Loaded(object? sender, EventArgs e)
    {
        // The view is retained in ShellPage and can be revisited without being
        // reconstructed. Reconcile its selected-card marker with persisted state.
        ShellContent.Appearance.SetSelectedWallpaper(_themes.Settings.Wallpaper);
    }

    private void OnInteractiveResizeStarted()
    {
        WallpaperLayer.SetInteractiveResize(true);
        NavigationSidebar.SetInteractiveResize(true);
    }

    private void OnInteractiveResizeCompleted()
    {
        WallpaperLayer.SetInteractiveResize(false);
        NavigationSidebar.SetInteractiveResize(false);
        if (!_shellReady) return;
        SynchronizeSidebarOverlayBounds();
        ResizeCurrentRouteList(fromResize: true, exactColumns: true);
        UpdateHeroOverlayClip();
        UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);
    }

    private void OnWindowRestored()
    {
        WallpaperLayer.InvalidateWallpaper();
        if (!_shellReady) return;
        UpdateHeroOverlayClip();
        UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);
        ResizeCurrentRouteList(fromResize: true, exactColumns: true);
    }

    private static Windows.UI.Color ParseColor(string hex)
    {
        if (hex.Length == 7) hex = "#FF" + hex[1..];
        return Windows.UI.Color.FromArgb(Convert.ToByte(hex.Substring(1, 2), 16), Convert.ToByte(hex.Substring(3, 2), 16), Convert.ToByte(hex.Substring(5, 2), 16), Convert.ToByte(hex.Substring(7, 2), 16));
    }

    private void OpenAppearance_Click(object sender, RoutedEventArgs e)
    {
        _appearanceReturnRoute = _currentRoute;
        _savedWallpaper = _themes.Settings.Wallpaper; _savedBlur = _themes.Settings.Blur; _savedDim = _themes.Settings.Dim;
        _editingWallpaper = _savedWallpaper; _editingBlur = _savedBlur; _editingDim = _savedDim;
        ShellContent.Appearance.Blur.Value = _editingBlur; ShellContent.Appearance.Dim.Value = _editingDim;
        ShellContent.Appearance.ShowGallery();
        ShellContent.ShowAppearance();
        AppearancePanel.Visibility = Visibility.Visible;
        SetTopBarVisibility(true);
        TopBarHost.Height = double.NaN;
        TopBarHost.Margin = new Thickness(0);
        Grid.SetRow(RightContentGrid, 1);
        Grid.SetRowSpan(RightContentGrid, 1);
        GoBackButton.IsEnabled = true;
        GoBackButton.Visibility = Visibility.Visible;
        _appearanceCategoryIndex = 0;
        BuildAppearanceToolbar(editor: false);
        NavigationSidebar.SetSelectedTarget("themes");
        ApplyWallpaperCategory(_appearanceCategoryIndex);
        RefreshWallpaperPreview();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => CancelEditor();
    private async void EditWallpaper_Click(object sender, RoutedEventArgs e)
    {
        _savedWallpaper = _themes.Settings.Wallpaper;
        _savedBlur = _themes.Settings.Blur;
        _savedDim = _themes.Settings.Dim;
        _editingWallpaper = _savedWallpaper;
        _editingBlur = _savedBlur;
        _editingDim = _savedDim;
        ShellContent.Appearance.Blur.Value = _editingBlur;
        ShellContent.Appearance.Dim.Value = _editingDim;
        ShellContent.Appearance.ShowEditor();
        BuildAppearanceToolbar(editor: true);
        try
        {
            var home = await _navigation.LoadAsync(new NavigationState(), CancellationToken.None);
            if (home.Home is { } data) ShellContent.Appearance.SetHomePreview(data);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Appearance] Home preview data load failed: {ex}");
        }
        RefreshWallpaperPreview();
    }
    private void Wallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id } && WallpaperCatalog.All.FirstOrDefault(x => x.Id == id) is { } entry)
        {
            // Selection guard: clicking the already-active wallpaper (with
            // unchanged blur/dim) is a no-op â€” no duplicate toast.
            if (string.Equals(entry.Id, _savedWallpaper, StringComparison.OrdinalIgnoreCase)
                && _editingBlur == _savedBlur && _editingDim == _savedDim)
                return;
            _editingWallpaper = entry.Id;
            // Selecting a gallery card commits that wallpaper as the active
            // theme. Edits made after opening Theme Editor remain staged.
            _shell.ShowStatusBarLoading("Applying theme...");
            _themes.SetWallpaper(entry.Id, _editingBlur, _editingDim);
            _savedWallpaper = _themes.Settings.Wallpaper;
            _savedBlur = _themes.Settings.Blur;
            _savedDim = _themes.Settings.Dim;
            _editingWallpaper = _themes.Settings.Wallpaper;
            ShellContent.Appearance.SetSelectedWallpaper(_themes.Settings.Wallpaper);
            RefreshWallpaperPreview();
            _shell.ShowStatusBar("Theme applied successfully", 2400);
        }
    }

    private void ApplyWallpaperCategory(int selectedIndex, int transitionDirection = 0)
    {
        string category = selectedIndex switch { 1 => "Default", 2 => "Live", _ => "All" };
        var filtered = _themes.Wallpapers.Where(x => category == "All" ||
            category == "Default" && x.Category.Equals("Defaut", StringComparison.OrdinalIgnoreCase) ||
            category == "Live" && x.Category.Equals("LIve", StringComparison.OrdinalIgnoreCase)).ToList();
        ShellContent.Appearance.SetWallpaperItems(filtered, _editingWallpaper, transitionDirection);
    }

    private async void ChoosePicture_Click(object sender, RoutedEventArgs e)
    {
        string? path = await Dialogs.PickFileAsync("Select wallpaper picture", "Image files", ".jpg", ".jpeg", ".png", ".webp", ".bmp");
        if (string.IsNullOrWhiteSpace(path)) return;
        _editingWallpaper = path;
        RefreshWallpaperPreview();
    }

    private void BackdropSetting_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        _editingBlur = (int)Math.Round(ShellContent.Appearance.Blur.Value); _editingDim = (int)Math.Round(ShellContent.Appearance.Dim.Value);
        RefreshWallpaperPreview();
        // Live Alpha preview: apply k to every table surface while dragging,
        // not only after Save (the commit path also re-runs this via
        // OnThemeChanged).
        Controls.AdaptiveTableSurface.UpdateFromWallpaperAlpha(
            (byte)Math.Clamp(_editingDim, 0, 255), isWallpaperTheme: true);
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _editingWallpaper = WallpaperCatalog.DefaultId; _editingBlur = 0; _editingDim = 51;
        ShellContent.Appearance.Blur.Value = 0; ShellContent.Appearance.Dim.Value = 51;
        RefreshWallpaperPreview();
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        // Selection guard: saving an unchanged theme still exits the editor
        // but skips the re-apply and the duplicate toast.
        bool unchanged = string.Equals(_editingWallpaper, _savedWallpaper, StringComparison.OrdinalIgnoreCase)
            && _editingBlur == _savedBlur && _editingDim == _savedDim;
        if (!unchanged)
        {
            _shell.ShowStatusBarLoading("Applying theme...");
            _themes.SetWallpaper(_editingWallpaper, _editingBlur, _editingDim);
            _savedWallpaper = _themes.Settings.Wallpaper; _savedBlur = _themes.Settings.Blur; _savedDim = _themes.Settings.Dim;
            _editingWallpaper = _savedWallpaper; _editingBlur = _savedBlur; _editingDim = _savedDim;
        }
        ShellContent.Appearance.ShowGallery();
        BuildAppearanceToolbar(editor: false);
        ApplyWallpaperCategory(_appearanceCategoryIndex);
        RefreshWallpaperPreview();
        if (!unchanged)
            _shell.ShowStatusBar("Theme applied successfully", 2400);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        CancelPreview();
        _editingWallpaper = _savedWallpaper; _editingBlur = _savedBlur; _editingDim = _savedDim;
        ShellContent.Appearance.Blur.Value = _editingBlur;
        ShellContent.Appearance.Dim.Value = _editingDim;
        ShellContent.Appearance.ShowGallery();
        BuildAppearanceToolbar(editor: false);
        ApplyWallpaperCategory(_appearanceCategoryIndex);
        RefreshWallpaperPreview();
    }
    private void CancelEditor()
    {
        CancelPreview();
        _editingWallpaper = _savedWallpaper; _editingBlur = _savedBlur; _editingDim = _savedDim;
        AppearancePanel.Visibility = Visibility.Collapsed;
        bool returnHome = _appearanceReturnRoute?.Page == "home" || _appearanceReturnRoute is null;
        if (returnHome) ShellContent.ShowHome(); else ShellContent.ShowRoute();
        if (_appearanceReturnRoute is { } route) _ = RenderRouteAsync(route, pushHistory: false);
        _appearanceReturnRoute = null;
    }

    /// <summary>Dismisses the Themes overlay because the caller is already
    /// navigating to a new route (its render follows immediately). The
    /// return route must NOT be rendered here: doing so raced the incoming
    /// render, re-synced the pill to the stale pre-Themes route, and could
    /// leave Themes stuck over the destination page.</summary>
    private void ReturnFromAppearance()
    {
        if (ShellContent.Appearance.IsEditorVisible)
        {
            CancelPreview();
        }
        AppearancePanel.Visibility = Visibility.Collapsed;
        _appearanceReturnRoute = null;
    }

    private void ShellNavigation_SelectionChanged(string target)
    {
        if (!_shellReady) return;
        if (target == "exit") { Close(); return; }
        if (target == "themes") { OpenAppearance_Click(NavigationSidebar, new RoutedEventArgs()); return; }
        if (target is "equalizer" or "sound_effects")
        {
            // Remember the EXACT page underneath before the modal takes the
            // selection. (Themes is an overlay panel, not a route, so this
            // must not be derived from _currentRoute alone at close time.)
            _underlyingRouteTarget = GetUnderlyingSidebarTarget();
            NavigationSidebar.SetPaneOpen(false, animate: false);
            // The modal button owns the pill while open. Do NOT call
            // RestoreRouteSidebarSelection() here: it reverted the pill to
            // the underlying route (or, with Themes open, to the stale
            // pre-Themes route such as Folders) before the modal even showed.
            NavigationSidebar.SetSelectedTarget(target, animate: true);
            EnsureModalOverlayHost();
            if (target == "equalizer") ModalOverlayHost.ShowEqualizer();
            else ModalOverlayHost.ShowSoundEffects();
            return;
        }
        _ = NavigateSidebarTargetAsync(target);
    }

    private Task NavigateSidebarTargetAsync(string target)
    {
        // Already on that exact page: no reload, no entrance replay, no flicker.
        if (IsAlreadyOnSidebarTarget(target)) return Task.CompletedTask;
        return target switch
        {
            "home" => NavigateAsync(new NavigationState()),
            "songs" => NavigateAsync(new NavigationState("library", "songs", TrackLayout: _trackLayout)),
            "folders" => NavigateAsync(new NavigationState("folders", TrackLayout: _trackLayout)),
            "playlists" => ShowPlaylistsPopupAsync(),
            "favorites" or "recent" or "recent_add" or "most_played" or "hidden_files" or "sleep_timer" => NavigateAsync(new NavigationState(target)),
            _ => Task.CompletedTask
        };
    }

    private bool IsAlreadyOnSidebarTarget(string target)
    {
        // Themes is an overlay panel, not a route: while it is visible the
        // user is NOT on _currentRoute's page (that still holds the stale
        // pre-Themes route). Comparing against it made Themes -> Sleep
        // Timer (when Sleep Timer was that stale route) early-return and
        // left the Themes page stuck on screen.
        if (AppearancePanel.Visibility == Visibility.Visible) return false;
        return target switch
        {
            "home" => _currentRoute.Page == "home",
            "songs" => _currentRoute.Page == "library" && _currentRoute.Tab == "songs",
            "folders" => _currentRoute.Page == "folders",
            "favorites" or "recent" or "recent_add" or "most_played" or "hidden_files" or "sleep_timer" => _currentRoute.Page == target,
            _ => false
        };
    }

    private static string? MapRouteToSidebarTarget(string? page) => page switch
    {
        "home" => "home",
        "library" or "hidden_files" or "artist_detail" or "album_detail" or "genre_detail" => "songs",
        "folders" => "folders",
        "playlists" or "playlist_detail" => "playlists",
        "favorites" => "favorites",
        "recent" or "recent_add" or "most_played" => "recent",
        "folder_detail" => "folders",
        "settings" => "settings",
        "sleep_timer" => "sleep_timer",
        "equalizer" => "equalizer",
        "sound_effects" => "sound_effects",
        "themes" => "themes",
        _ => null
    };

    /// <summary>Sidebar target of the page currently open underneath.
    /// Themes (AppearancePanel) is not a route - <c>_currentRoute</c> still
    /// holds whichever page was open before Themes, which is exactly how
    /// the pill used to jump to Folders after closing a modal over Themes.</summary>
    private string? GetUnderlyingSidebarTarget() =>
        AppearancePanel.Visibility == Visibility.Visible
            ? "themes"
            : MapRouteToSidebarTarget(_currentRoute.Page);

    private void RestoreRouteSidebarSelection() =>
        NavigationSidebar.SetSelectedTarget(GetUnderlyingSidebarTarget(), animate: true);

    /// <summary>Modal (Equalizer / Sound Effects) closed: slide the pill
    /// back to the exact underlying target captured when it opened.</summary>
    private void RestoreUnderlyingSidebarSelection()
    {
        if (_underlyingRouteTarget is { } underlying)
        {
            _underlyingRouteTarget = null;
            NavigationSidebar.SetSelectedTarget(underlying, animate: true);
            return;
        }
        RestoreRouteSidebarSelection();
    }

    private void SynchronizeShellChrome(NavigationState state)
    {
        bool isHome = state.Page == "home" && AppearancePanel.Visibility != Visibility.Visible;
        bool hideHeader = isHome || (NowPlayingSurface?.IsOpen == true);
        SetTopBarVisibility(!hideHeader);
        TopBarHost.Margin = new Thickness(0);
        ShellHeaderRowDefinition.Height = GridLength.Auto;
        Grid.SetRow(RightContentGrid, isHome ? 0 : 1);
        Grid.SetRowSpan(RightContentGrid, isHome ? 2 : 1);

        // While an Equalizer / Sound Effects modal is open it owns the
        // sidebar selection; never let a route sync revert it underneath.
        // Closed then restores the stored _underlyingRouteTarget exactly.
        if (_underlyingRouteTarget is null)
            NavigationSidebar.SetSelectedTarget(MapRouteToSidebarTarget(state.Page), animate: true);

        // Added Folders empty state lives as a direct XAML overlay so its
        // action button is always hittable.
        bool foldersSurface = state.Page == "folders" || (state.Page == "library" && state.Tab == "folders");
        bool foldersEmpty = foldersSurface
            && _navigation.Database.GetManagedFolders().Count == 0
            && string.IsNullOrWhiteSpace(_routeSearch.GetValueOrDefault(RouteKey(state)));
        if (foldersEmpty)
        {
            EnsureFoldersEmptyOverlay();
            FoldersEmptyOverlay.Visibility = Visibility.Visible;
        }
        else if (FoldersEmptyOverlay is not null)
        {
            FoldersEmptyOverlay.Visibility = Visibility.Collapsed;
        }
        bool hiddenEmpty = state.Page == "hidden_files"
            && _navigation.Database.GetHiddenTracks().Count == 0;
        if (hiddenEmpty)
        {
            EnsureHiddenFilesEmptyOverlay();
            HiddenFilesEmptyOverlay.Visibility = Visibility.Visible;
        }
        else if (HiddenFilesEmptyOverlay is not null)
        {
            HiddenFilesEmptyOverlay.Visibility = Visibility.Collapsed;
        }

        string title = state.Page switch
        {
            "home" => "Home",
            "library" => "All Songs",
            "folders" => "Folders",
            "playlists" => "Playlists",
            "playlist_detail" => state.Label ?? "Playlist",
            "artist_detail" => $"Artists â€º {state.Key ?? "Artist"}",
            "album_detail" => $"Albums â€º {state.Key ?? "Album"}",
            "genre_detail" => $"Genres â€º {state.Key ?? "Genre"}",
            "folder_detail" => state.Label ?? "Folder",
            "favorites" => "Favorites",
            "recent" => "Recent Play",
            "recent_add" => "Recent Add",
            "most_played" => "Most Play",
            "sleep_timer" => "Sleep Timer",
            _ => state.Page.Replace('_', ' ')
        };
        WindowTitleTitle.Text = title;
        WindowTitleTitle.FontSize = 22;
        WindowTitleTitle.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        WindowTitleSubtitle.Text = string.Empty;
        GoBackButton.IsEnabled = _navigationHistory.Count > 0 || state.Page is "artist_detail" or "album_detail" or "genre_detail" or "playlist_detail" or "folder_detail" or "hidden_files";
        GoBackButton.Visibility = GoBackButton.IsEnabled ? Visibility.Visible : Visibility.Collapsed;
        HomeRoot.Visibility = state.Page == "home" ? Visibility.Visible : Visibility.Collapsed;
        BuildContextToolbar(state);
    }

    private void NowPlaying_OpenStateChanged(bool isOpen)
    {
        UpdateSidebarDismissBackdrop(fullPlayerOpen: isOpen);
        BottomPlayerSurface.SetMarqueePaused(isOpen);
        if (isOpen)
        {
            // Switch native hit testing at transition start, while leaving the
            // shell visible beneath the incoming FullPlayer surface.
            _fullPlayerCaptionActive = true;
            UpdateNativeTitleBarRegions(fullPlayerOpen: true, force: true);
        }
        else
        {
            // Reveal the shell before the outgoing overlay starts moving away.
            RestoreShellChrome();
        }
    }

    private void NowPlaying_VisibilityTransitionCompleted(bool isOpen)
    {
        if (isOpen)
        {
            TitleBarGrid.IsHitTestVisible = false;
            MainTitleBarDragRegion.IsHitTestVisible = false;
            HomeCaptionDragRegion.Visibility = Visibility.Collapsed;
            SidebarFrostedBackdropLayer.Visibility = Visibility.Collapsed;
            NavigationSidebar.Visibility = Visibility.Collapsed;
            SidebarBrandGrid.Visibility = Visibility.Collapsed;
            AppBrandName.Visibility = Visibility.Collapsed;
            BottomPlayerSurface.Visibility = Visibility.Collapsed;
            SetTopBarVisibility(false);
            ShellHeaderRowDefinition.Height = new GridLength(48);
        }
        else
        {
            _fullPlayerCaptionActive = false;
            BottomPlayerSurface.RefreshMarquee();
        }
        UpdateNativeTitleBarRegions(_fullPlayerCaptionActive, force: true);
    }

    private void RestoreShellChrome()
    {
        bool isHome = _currentRoute.Page == "home" && AppearancePanel.Visibility != Visibility.Visible;
        TitleBarGrid.IsHitTestVisible = true;
        MainTitleBarDragRegion.IsHitTestVisible = true;
        SidebarFrostedBackdropLayer.Visibility = Visibility.Visible;
        NavigationSidebar.Visibility = Visibility.Visible;
        SidebarBrandGrid.Visibility = Visibility.Visible;
        AppBrandName.Visibility = Visibility.Visible;
        BottomPlayerSurface.Visibility = Visibility.Visible;
        ShellHeaderRowDefinition.Height = GridLength.Auto;
        SetTopBarVisibility(!isHome);
        UpdateDrawerBrandName(NavigationSidebar.IsExpanded, animate: false);
    }

    private void SetTopBarVisibility(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        TopBarHost.Visibility = visibility;
        TopBarGlass.Visibility = visibility;
        HomeCaptionDragRegion.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        ShellHeaderRowDefinition.Height = GridLength.Auto;
        QueueTitleBarRefresh(force: true);
    }

    private void PlaceTopBarActions()
    {
        if (TopBarActionsHost.Parent is Panel currentParent)
            currentParent.Children.Remove(TopBarActionsHost);

        TopBarContextGrid.Children.Add(TopBarActionsHost);
        Grid.SetRow(TopBarActionsHost, 0);
        Grid.SetColumn(TopBarActionsHost, 2);
        TopBarActionsHost.HorizontalAlignment = HorizontalAlignment.Right;
        TopBarActionsHost.VerticalAlignment = VerticalAlignment.Center;
    }

    private void UpdateTopBarLayout()
    {
        bool hasTabs = LibraryTabStrip.Tabs.Count > 0;
        bool hasActions = TopBarActionsHost.Children.Count > 0;
        bool showContextRow = hasTabs || hasActions;

        TopBarContextGrid.Visibility = showContextRow ? Visibility.Visible : Visibility.Collapsed;
        TopBarHost.Height = hasTabs ? 112 : showContextRow ? 84 : 72;
        TopBarHost.RowDefinitions[0].Height = new GridLength(hasTabs ? 52 : showContextRow ? 32 : 72);
        TopBarHost.RowDefinitions[1].Height = new GridLength(hasTabs ? 60 : showContextRow ? 52 : 0);

        LibraryTabStrip.Visibility = hasTabs ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetRow(TitleHeaderGrid, 0);
        Grid.SetRowSpan(TitleHeaderGrid, !hasTabs && showContextRow ? 2 : 1);
        TitleHeaderGrid.Margin = new Thickness(24, 0, 12, 0);
        TitleHeaderGrid.VerticalAlignment = VerticalAlignment.Center;
        WindowTitleTitle.FontSize = hasTabs ? 22 : hasActions ? 25 : 26;
        WindowTitleTitle.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        WindowTitleSubtitle.FontSize = 13;
        WindowTitleSubtitle.VerticalAlignment = VerticalAlignment.Center;
        LibraryTabStrip.VerticalAlignment = VerticalAlignment.Center;
        LibraryTabStrip.Margin = new Thickness(0, hasTabs ? 4 : 0, 0, hasTabs ? 10 : 0);
        TopBarActionsHost.HorizontalAlignment = HorizontalAlignment.Right;
        TopBarActionsHost.VerticalAlignment = VerticalAlignment.Center;
        TopBarActionsHost.Margin = new Thickness(0, 0, 24, hasTabs ? 14 : showContextRow ? 10 : 0);
    }

    private void BuildContextToolbar(NavigationState state)
    {
        PlaceTopBarActions();
        TopBarActionsHost.Children.Clear();
        _topBarSearch = null;
        _topBarSearchHandler = null;
        _viewModeToggleButton = null;
        _viewModeToggleHandler = null;
        if (AppearancePanel.Visibility == Visibility.Visible)
        {
            TopBarContextGrid.Visibility = Visibility.Collapsed;
            return;
        }

        if (state.Page == "library")
        {
            LibraryTabStrip.SetTabs(new[] { "Tracks", "Artists", "Albums", "Genres", "Folders" });
            LibraryTabStrip.SelectedIndex = state.Tab switch
            {
                "artists" => 1,
                "albums" => 2,
                "genres" => 3,
                "folders" => 4,
                _ => 0
            };
        }
        else
        {
            LibraryTabStrip.SetTabs(Array.Empty<string>());
        }

        if (state.Page == "library")
        {
            if (state.Tab == "folders" && _navigation.Database.GetManagedFolders().Count > 0)
                AddToolbarButton("Add Folder", AddManagedFolder_Click);
            if (state.Tab is "songs" or "albums" or "artists" or "genres" or "folders") AddSearchToolbar(state);
            AddSortToolbar(state);
            // Tracks AND Folders tabs get the List/Grid toggle (the Folders
            // tab previously had none, unlike the standalone Folders page).
            if (state.Tab is "songs" or "folders")
            {
                bool isGrid = state.TrackLayout == "grid";
                AddViewModeToggle(isGrid, () => _ = NavigateAsync(_currentRoute with { TrackLayout = isGrid ? "list" : "grid" }, pushHistory: false));
            }
        }
        else if (state.Page == "folders")
        {
            if (_navigation.Database.GetManagedFolders().Count > 0)
                AddToolbarButton("Add Folder", AddManagedFolder_Click);
            AddSearchToolbar(state);
            AddSortToolbar(state);
            bool isGrid = state.TrackLayout == "grid";
            AddViewModeToggle(isGrid, () => _ = NavigateAsync(_currentRoute with { TrackLayout = isGrid ? "list" : "grid" }, pushHistory: false));
        }
        else if (state.Page == "folder_detail")
        {
            // Freeze: inside any folder below Added Folders, adding a new
            // library root is disabled (muted, no hover animation, tooltip).
            AddAddFolderToolbarButton(enabled: false);
            AddSearchToolbar(state);
            AddSortToolbar(state);
            bool isGrid = state.TrackLayout == "grid";
            AddViewModeToggle(isGrid, () => _ = NavigateAsync(_currentRoute with { TrackLayout = isGrid ? "list" : "grid" }, pushHistory: false));
        }
        else if (state.Page is "favorites" or "recent" or "recent_add" or "most_played")
        {
            // Same control set as All Songs: Search, Sort, view toggle, then
            // the overflow button added below.
            AddSearchToolbar(state);
            AddSortToolbar(state);
            bool isGrid = state.TrackLayout == "grid";
            AddViewModeToggle(isGrid, () => _ = NavigateAsync(_currentRoute with { TrackLayout = isGrid ? "list" : "grid" }, pushHistory: false));
        }
        else if (state.Page == "hidden_files" && _navigation.Database.GetHiddenTracks().Count > 0)
            AddToolbarButton("Add Files", AddHiddenFiles_Click);
        else if (state.Page == "playlists") AddToolbarButton("New Playlist", NewPlaylist_Click);

        if (state.Page is "library" or "hidden_files" or "playlist_detail" or "folder_detail" or "genre_detail"
            or "favorites" or "recent" or "recent_add" or "most_played" or "folders")
        {
            const string moreIcon = "M12,5.5 C13.1,5.5 14,4.6 14,3.5 C14,2.4 13.1,1.5 12,1.5 C10.9,1.5 10,2.4 10,3.5 C10,4.6 10.9,5.5 12,5.5 Z M12,14 C13.1,14 14,13.1 14,12 C14,10.9 13.1,10 12,10 C10.9,10 10,10.9 10,12 C10,13.1 10.9,14 12,14 Z M12,22.5 C13.1,22.5 14,21.6 14,20.5 C14,19.4 13.1,18.5 12,18.5 C10.9,18.5 10,19.4 10,20.5 C10,21.6 10.9,22.5 12,22.5 Z";
            var more = new Button { Content = CreateWpfPathIcon(moreIcon, 15, GetBrush("APK.ToolbarForeground")!), Width = 36, Height = 36, CornerRadius = new CornerRadius(20), Padding = new Thickness(0), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Style = (Style)Application.Current.Resources["WpfIconButtonStyle"] };
            ToolTipService.SetToolTip(more, "More options");
            var menu = new MenuFlyout();
            if (state.Page is "favorites" or "recent" or "recent_add" or "most_played")
            {
                // Consistent page actions, applied to whatever the page is
                // currently displaying (list or grid, filtered or not).
                var playAll = new MenuFlyoutItem { Text = "Play all", Icon = MenuIcon("\uE768"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
                playAll.Click += (_, _) => { var tracks = CurrentlyDisplayedTracks(); if (tracks.Count > 0) _player.PlayAll(tracks); };
                menu.Items.Add(playAll);
                var shuffleAll = new MenuFlyoutItem { Text = "Shuffle all", Icon = MenuIcon("\uE8B1"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
                shuffleAll.Click += (_, _) => { var tracks = CurrentlyDisplayedTracks(); if (tracks.Count > 0) _player.PlayAll(tracks, shuffle: true); };
                menu.Items.Add(shuffleAll);
                var queueAll = new MenuFlyoutItem { Text = "Add all to queue", Icon = MenuIcon("\uE710"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
                queueAll.Click += (_, _) => { foreach (var track in CurrentlyDisplayedTracks()) _player.AddToQueue(track); };
                menu.Items.Add(queueAll);
                menu.Items.Add(new MenuFlyoutSeparator());
            }
            var select = new MenuFlyoutItem { Text = "Select", Icon = MenuIcon(_multiSelectMode ? "\uE73E" : "\uE762"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
            select.Click += (_, _) =>
            {
                var enabled = !_multiSelectMode;
                SetMultiSelectMode(enabled);
                select.Icon = MenuIcon(enabled ? "\uE73E" : "\uE762");
            };
            menu.Items.Add(select);
            bool inFoldersSystem = state.Page is "folders" or "folder_detail"
                || (state.Page == "library" && state.Tab == "folders");
            if (inFoldersSystem)
            {
                var hiddenFiles = new MenuFlyoutItem { Text = "Hidden files", Icon = MenuIcon("\uED1A"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
                hiddenFiles.Click += (_, _) => _ = NavigateAsync(new NavigationState("hidden_files"), pushHistory: true);
                menu.Items.Add(hiddenFiles);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            var refresh = new MenuFlyoutItem { Text = "Refresh media", Icon = MenuIcon("\uE72C"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
            refresh.Click += async (_, _) => await RefreshMediaAsync();
            menu.Items.Add(refresh);
            // Anchor under the â‹® button, right-aligned (attached Flyout placement
            // defaults to Bottom and opens shifted left). The closed-timestamp
            // guard stops a light-dismiss click from immediately reopening it.
            var menuOpen = false;
            var lastClosedUtc = DateTime.MinValue;
            menu.Opened += (_, _) => menuOpen = true;
            menu.Closed += (_, _) => { menuOpen = false; lastClosedUtc = DateTime.UtcNow; };
            more.Click += (_, _) =>
            {
                if (!menuOpen && (DateTime.UtcNow - lastClosedUtc).TotalMilliseconds > 300)
                    menu.ShowAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
            };
            TopBarActionsHost.Children.Add(more);
        }
        UpdateTopBarLayout();
    }

    private void BuildAppearanceToolbar(bool editor)
    {
        PlaceTopBarActions();
        LibraryTabStrip.SetTabs(editor ? Array.Empty<string>() : new[] { "ALL", "DEFAULT", "LIVE" });
        if (!editor)
            LibraryTabStrip.SelectedIndex = Math.Clamp(_appearanceCategoryIndex, 0, 2);
        TopBarActionsHost.Children.Clear();
        TopBarContextGrid.Visibility = Visibility.Collapsed;
        _topBarSearch = null;
        _topBarSearchHandler = null;
        _viewModeToggleButton = null;
        _viewModeToggleHandler = null;
        WindowTitleTitle.Text = editor ? "Theme Editor" : "Themes";
        WindowTitleTitle.FontSize = 22;
        WindowTitleTitle.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        TitleHeaderGrid.Margin = new Thickness(24, 0, 12, 0);
        WindowTitleSubtitle.Text = string.Empty;
        GoBackButton.IsEnabled = true;
        GoBackButton.Visibility = Visibility.Visible;

        if (!editor)
        {
            var accent = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 245, 192, 38)),
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 255, 255, 255)),
                BorderThickness = new Thickness(1.5),
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(accent, "Current Accent Color");
            TopBarActionsHost.Children.Add(accent);
            AddAppearanceIcon("M39,22.75 C38.17,22.75 37.5,23.42 37.5,24.25 L37.5,37.47 C37.5,37.76 37.26,38 37,38 L10.53,38 C10.24,38 10,37.76 10,37.47 L10,11 C10,10.71 10.24,10.47 10.53,10.47 L23.75,10.47 C24.58,10.47 25.25,9.8 25.25,8.97 C25.25,8.14 24.58,7.47 23.75,7.47 L10.53,7.47 C8.58,7.47 7,9.05 7,11 L7,37.47 C7,39.42 8.58,41 10.53,41 L37,41 C38.95,41 40.53,39.42 40.53,37.47 L40.53,24.25 C40.53,23.42 39.86,22.75 39,22.75 Z M40.56,7.44 C39.97,6.85 39.03,6.85 38.44,7.44 L22.44,23.44 C21.85,24.03 21.85,24.97 22.44,25.56 C23.03,26.15 23.97,26.15 24.56,25.56 L40.56,9.56 C41.15,8.97 41.15,8.03 40.56,7.44 Z", "Custom Wallpaper & Theme Editor", EditWallpaper_Click);
        }
        else
        {
            AddAppearanceIcon("M17.65,6.35 C16.2,4.9 14.21,4 12,4 C7.58,4 4.01,7.58 4.01,12 C4.01,16.42 7.58,20 12,20 C15.73,20 18.84,17.45 19.73,14 L17.65,14 C16.83,16.33 14.61,18 12,18 C8.69,18 6,15.31 6,12 C6,8.69 8.69,6 12,6 C13.66,6 15.14,6.69 16.22,7.78 L13,11 L20,11 L20,4 L17.65,6.35 Z", "Reset Default", Reset_Click);
            AddAppearanceIcon("M9,16.2 L4.8,12 C4.41,11.61 3.78,11.61 3.39,12 C3,12.39 3,13.02 3.39,13.41 L8.29,18.31 C8.68,18.7 9.31,18.7 9.7,18.31 L20.61,7.4 C21,7.01 21,6.38 20.61,5.99 C20.22,5.6 19.59,5.6 19.2,5.99 Z", "Save & Apply Theme", Save_Click, active: true);
        }
        UpdateTopBarLayout();
    }

    private void AddAppearanceIcon(string geometry, string tooltip, RoutedEventHandler handler, bool active = false)
    {
        var button = new Button
        {
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Content = CreateWpfPathIcon(geometry, 18, GetBrush(active ? "AccentBrush" : "APK.ToolbarForeground")!),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Style = (Style)Application.Current.Resources["WpfIconButtonStyle"]
        };
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += handler;
        TopBarActionsHost.Children.Add(button);
    }

    private void AddToolbarButton(string label, RoutedEventHandler handler)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8
        };
        content.Children.Add(new FontIcon
        {
            Glyph = "\uE710",
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 124, 196, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0)
        });
        content.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            // Optical centering: Segoe UI Variable's line box sits ~1.5px low
            // relative to the '+' crossbar; nudge the cap-height up to match.
            Margin = new Thickness(0, 0, 0, 1.5)
        });
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["AddActionPillButtonStyle"],
            Content = content
        };
        AddActionPillButtonBehavior.Attach(button);
        button.Click += handler;
        TopBarActionsHost.Children.Add(button);
    }

    private UIElement CreateViewModeIcon(bool currentlyGrid)
    {
        Brush accent = GetBrush("APK.ToolbarActiveAccent")!;
        if (currentlyGrid)
        {
            var lines = new Grid { Width = 16, Height = 13 };
            foreach (VerticalAlignment alignment in new[] { VerticalAlignment.Top, VerticalAlignment.Center, VerticalAlignment.Bottom })
                lines.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Height = 2, RadiusX = 1, RadiusY = 1, Fill = accent, VerticalAlignment = alignment });
            return lines;
        }
        var tiles = new Grid { Width = 16, Height = 16 };
        tiles.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 6, Height = 6, RadiusX = 1, RadiusY = 1, Fill = accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top });
        tiles.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 6, Height = 6, RadiusX = 1, RadiusY = 1, Fill = accent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top });
        tiles.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 6, Height = 6, RadiusX = 1, RadiusY = 1, Fill = accent, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom });
        tiles.Children.Add(new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 6, Height = 6, RadiusX = 1, RadiusY = 1, Fill = accent, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
        return tiles;
    }

    private void AddViewModeToggle(bool currentlyGrid, Action action)
    {
        var button = new Button
        {
            Width = 36,
            Height = 36,
            Padding = new Thickness(0),
            Content = CreateViewModeIcon(currentlyGrid),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Style = (Style)Application.Current.Resources["WpfIconButtonStyle"]
        };
        ToolTipService.SetToolTip(button, currentlyGrid ? "List view" : "Grid view");
        _viewModeToggleHandler = (_, _) => action();
        button.Click += _viewModeToggleHandler;
        _viewModeToggleButton = button;
        TopBarActionsHost.Children.Add(button);
    }

    /// <summary>Refresh the mounted toggle's icon/tooltip/action in place.
    /// In-tab folder transitions keep the toolbar mounted (no chrome
    /// rebuild), so without this the build-time closure would keep
    /// navigating to the pre-flip layout and the icon would lie.</summary>
    private void UpdateViewModeToggle(bool currentlyGrid)
    {
        if (_viewModeToggleButton is not { } button) return;
        button.Content = CreateViewModeIcon(currentlyGrid);
        ToolTipService.SetToolTip(button, currentlyGrid ? "List view" : "Grid view");
        if (_viewModeToggleHandler is not null)
            button.Click -= _viewModeToggleHandler;
        _viewModeToggleHandler = (_, _) => _ = NavigateAsync(
            _currentRoute with { TrackLayout = currentlyGrid ? "list" : "grid" }, pushHistory: false);
        button.Click += _viewModeToggleHandler;
    }

    private void AddSearchToolbar(NavigationState state)
    {
        string searchTarget = state.Page == "library" ? LibraryTabTitle(state.Tab).ToLowerInvariant() : state.Page switch
        {
            "favorites" => "favorites",
            "recent" => "recent plays",
            "recent_add" => "recently added",
            "most_played" => "most played",
            _ => state.Page.Replace('_', ' ')
        };
        var searchButton = new Button { Width = 36, Height = 36, Padding = new Thickness(0), Content = CreateWpfPathIcon("M10.5,3 C6.36,3 3,6.36 3,10.5 C3,14.64 6.36,18 10.5,18 C12.28,18 13.91,17.38 15.2,16.34 L19.43,20.57 C19.82,20.96 20.45,20.96 20.84,20.57 C21.23,20.18 21.23,19.55 20.84,19.16 L16.61,14.93 C17.48,13.68 18,12.16 18,10.5 C18,6.36 14.64,3 10.5,3 Z M5,10.5 C5,7.46 7.46,5 10.5,5 C13.54,5 16,7.46 16,10.5 C16,13.54 13.54,16 10.5,16 C7.46,16 5,13.54 5,10.5 Z", 15, GetBrush("APK.ToolbarForeground")!), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Style = (Style)Application.Current.Resources["WpfIconButtonStyle"] };
        ToolTipService.SetToolTip(searchButton, "Search");
        var search = new TextBox { Width = 180, Height = 32, PlaceholderText = $"Search {searchTarget}â€¦", Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        string key = RouteKey(state);
        if (_routeSearch.TryGetValue(key, out var query)) search.Text = query;
        _topBarSearchHandler = (_, _) => _routeSearchApply.GetValueOrDefault(key)?.Invoke(search.Text);
        search.TextChanged += _topBarSearchHandler;
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Escape) return;
            // Escape clears the query and closes the box; empty query shows all.
            e.Handled = true;
            search.Text = string.Empty;
            search.Visibility = Visibility.Collapsed;
        };
        searchButton.Click += (_, _) =>
        {
            search.Visibility = search.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            if (search.Visibility == Visibility.Visible) search.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
            else search.Text = string.Empty;
        };
        _topBarSearch = search;
        TopBarActionsHost.Children.Add(searchButton);
        TopBarActionsHost.Children.Add(search);
    }

    private void AddSortToolbar(NavigationState state)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var sortForeground = GetBrush("APK.ToolbarActiveAccent");
        content.Children.Add(CreateWpfPathIcon("M4,3 C4.55,3 5,3.45 5,4 L5,6 C6.16,6.42 7,7.51 7,8.8 C7,10.09 6.16,11.18 5,11.6 L5,20 C5,20.55 4.55,21 4,21 C3.45,21 3,20.55 3,20 L3,11.6 C1.84,11.18 1,10.09 1,8.8 C1,7.51 1.84,6.42 3,6 L3,4 C3,3.45 3.45,3 4,3 Z M12,3 C12.55,3 13,3.45 13,4 L13,13 C14.16,13.42 15,14.51 15,15.8 C15,17.09 14.16,18.18 13,18.6 L13,20 C13,20.55 12.55,21 12,21 C11.45,21 11,20.55 11,20 L11,18.6 C9.84,18.18 9,17.09 9,15.8 C9,14.51 9.84,13.42 11,13 L11,4 C11,3.45 11.45,3 12,3 Z M20,3 C20.55,3 21,3.45 21,4 L21,9 C22.16,9.42 23,10.51 23,11.8 C23,13.09 22.16,14.18 21,14.6 L21,20 C21,20.55 20.55,21 20,21 C19.45,21 19,20.55 19,20 L19,14.6 C17.84,14.18 17,13.09 17,11.8 C17,10.51 17.84,9.42 19,9 L19,4 C19,3.45 19.45,3 20,3 Z", 14, GetBrush("APK.ToolbarActiveAccent")!));
        content.Children.Add(new TextBlock { Text = "Sort", Foreground = sortForeground, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var button = new Button { Content = content, Height = 34, Padding = new Thickness(12, 0, 12, 0), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Style = (Style)Application.Current.Resources["WpfIconButtonStyle"] };
        var menu = new MenuFlyout
        {
            MenuFlyoutPresenterStyle = (Style)Application.Current.Resources["FluentMenuFlyoutPresenterStyle"]
        };
        var collection = GetSortCollection(state);
        var header = new MenuFlyoutItem
        {
            Icon = MenuIcon("\uE8CB"),
            IsEnabled = false,
            FontSize = 14,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = GetBrush("APK.ToolbarActiveAccent")
        };
        var subtitle = new MenuFlyoutItem
        {
            Icon = MenuIcon("\uE946"),
            Text = "Pick a criterion - pick it again to reverse",
            IsEnabled = false,
            FontSize = 11,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x88, 255, 255, 255))
        };
        menu.Items.Add(header);
        menu.Items.Add(subtitle);
        menu.Items.Add(new MenuFlyoutSeparator());

        var criterionItems = new Dictionary<string, MenuFlyoutItem>(StringComparer.OrdinalIgnoreCase);
        void UpdateSortMenuHeader()
        {
            string effective = LibrarySortHelper.EffectiveSortCriterion(_librarySortOrder, collection);
            string label = LibrarySortHelper.SortCriterionDisplayName(effective);
            bool descending = LibrarySortHelper.ResolveDirection(_librarySortDirections, effective);
            header.Text = $"Sort by Â· {label} {(descending ? "â–¼" : "â–²")}";
            foreach (var pair in criterionItems)
            {
                pair.Value.Icon = new FontIcon
                {
                    Glyph = "\uE73E",
                    FontSize = 14,
                    Foreground = string.Equals(pair.Key, effective, StringComparison.OrdinalIgnoreCase)
                        ? GetBrush("APK.ToolbarActiveAccent")
                        : new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255)),
                };
            }
        }

        foreach (string key in LibrarySortHelper.SortCriteriaForCollection(collection).Split('|'))
        {
            var item = new MenuFlyoutItem { Text = LibrarySortHelper.SortCriterionDisplayName(key), FontSize = 13, Icon = new FontIcon { Glyph = "\uE73E", FontSize = 14, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255)) } };
            criterionItems[key] = item;
            item.Click += (_, _) =>
            {
                SelectLibrarySortCriterion(key);
                UpdateSortMenuHeader();
                _routeRefresh.GetValueOrDefault(RouteKey(state))?.Invoke();
            };
            menu.Items.Add(item);
        }
        UpdateSortMenuHeader();
        button.Flyout = menu;
        TopBarActionsHost.Children.Add(button);
    }

    private static LibrarySortCollection GetSortCollection(NavigationState state)
    {
        // The in-tab drill shares the standalone explorer's track sorting.
        if (IsFoldersTabDrill(state)) return LibrarySortCollection.Tracks;
        if (state.Page == "folders") return LibrarySortCollection.Folders;
        if (state.Page != "library") return LibrarySortCollection.Tracks;
        return state.Tab switch
        {
            "artists" => LibrarySortCollection.Artists,
            "albums" => LibrarySortCollection.Albums,
            "genres" => LibrarySortCollection.Genres,
            "folders" => LibrarySortCollection.Folders,
            _ => LibrarySortCollection.Tracks
        };
    }

    private void SelectLibrarySortCriterion(string criterion)
    {
        string key = LibrarySortHelper.NormalizeSortCriterion(criterion);
        if (string.Equals(_librarySortOrder, key, StringComparison.OrdinalIgnoreCase))
            _librarySortDirections[key] = !LibrarySortHelper.ResolveDirection(_librarySortDirections, key);
        else
        {
            _librarySortOrder = key;
            if (!_librarySortDirections.ContainsKey(key))
                _librarySortDirections[key] = LibrarySortHelper.DefaultSortDirection(key);
        }

        _settingsService.LibraryOrder = _librarySortOrder;
        _navigation.Database.SetSetting("pref_library_sort_model", "v2");
        _navigation.Database.SetSetting("pref_library_sort_descending",
            LibrarySortHelper.ResolveDirection(_librarySortDirections, _librarySortOrder).ToString());
        _navigation.Database.SetSetting("pref_library_sort_directions", JsonSerializer.Serialize(_librarySortDirections));
    }

    private void LoadLibrarySortState()
    {
        string savedOrder = _settingsService.LibraryOrder;
        string normalized = LibrarySortHelper.NormalizeSortCriterion(savedOrder);
        if (string.Equals(savedOrder, "title_za", StringComparison.OrdinalIgnoreCase))
            _librarySortDirections["title"] = true;
        else if (string.Equals(savedOrder, "title_az", StringComparison.OrdinalIgnoreCase))
            _librarySortDirections["title"] = false;
        _librarySortOrder = normalized;

        try
        {
            var savedDirections = JsonSerializer.Deserialize<Dictionary<string, bool>>(
                _navigation.Database.GetSetting("pref_library_sort_directions", string.Empty));
            if (savedDirections is not null)
            {
                foreach (var pair in savedDirections)
                    _librarySortDirections[LibrarySortHelper.NormalizeSortCriterion(pair.Key)] = pair.Value;
            }
        }
        catch (JsonException) { }

        bool storedDirection = bool.TryParse(_navigation.Database.GetSetting("pref_library_sort_descending", "false"), out bool parsedLegacy)
            && parsedLegacy;
        if (!string.Equals(_navigation.Database.GetSetting("pref_library_sort_model"), "v2", StringComparison.Ordinal))
        {
            bool migratedDirection = savedOrder.Trim().ToLowerInvariant() switch
            {
                "title_za" => true,
                "title_az" => false,
                "date_added" or "duration" or "size" or "year" => !storedDirection,
                _ => storedDirection
            };
            _librarySortDirections[_librarySortOrder] = migratedDirection;
            _navigation.Database.SetSetting("pref_library_sort_model", "v2");
        }
        else if (!_librarySortDirections.ContainsKey(_librarySortOrder))
            _librarySortDirections[_librarySortOrder] = storedDirection;

        _navigation.Database.SetSetting("pref_library_sort_descending", _librarySortDirections[_librarySortOrder].ToString());
        _navigation.Database.SetSetting("pref_library_sort_directions", JsonSerializer.Serialize(_librarySortDirections));
    }

    private static UIElement CreateWpfPathIcon(string data, double size, Brush fill)
    {
        var path = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load($"<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"{data}\" Stretch=\"Uniform\" Width=\"{size}\" Height=\"{size}\" />");
        path.Fill = fill;
        return path;
    }

    private void SetMultiSelectMode(bool enabled)
    {
        _multiSelectMode = enabled;
        if (RouteContentHost.Content is not UIElement root) return;
        foreach (var list in FindDescendants<ListView>(root))
        {
            list.SelectionMode = enabled ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
            list.IsItemClickEnabled = !enabled && list.Tag is NavigationState route && (route.TrackLayout == "grid" || route.Page is "library" && route.Tab is "artists" or "albums" || route.Page == "artist_detail" && route.DetailTab == "albums");
        }
    }

    private async Task RefreshMediaAsync()
    {
        if (_scanner.IsScanning) { await Dialogs.ShowMessageAsync("Refresh media", "A media scan is already running."); return; }
        try
        {
            // Explicit user action: re-read tags even when timestamp/size look unchanged.
            await _scanner.RefreshAndSyncLibraryAsync(forceMetadataRefresh: true);
            await RefreshCurrentRouteInPlaceAsync();
        }
        catch (Exception ex) { await Dialogs.ShowMessageAsync("Refresh media", ex.Message); }
    }

    /// <summary>Updates the current page after a data-affecting action (eye
    /// toggle, Hide/Restore, metadata refresh) WITHOUT a full route reload:
    /// cached views are invalidated, but only the current route is rendered,
    /// with no entrance replay and no ProgressRing placeholder swap. The old
    /// page stays on screen until the new one is ready (no flash).</summary>
    private async Task RefreshCurrentRouteInPlaceAsync()
    {
        _navigation.InvalidateCache();
        _routeViews.Clear();
        _cachedLibraryTrackCount = null;
        _heroSourceContexts.Clear();
        _routeRefresh.Clear();
        _routeSearchApply.Clear();
        await RenderRouteAsync(_currentRoute, pushHistory: false, replayEntrance: false, showLoading: false);
    }

    private async void AddManagedFolder_Click(object sender, RoutedEventArgs e)
    {
        string? path = await Dialogs.PickFolderAsync("Select music folder");
        if (string.IsNullOrWhiteSpace(path)) return;
        if (_navigation.Database.GetManagedFolder(path) is not null) { await Dialogs.ShowMessageAsync("Add folder", "This folder is already in the library."); return; }
        var folder = new ManagedMusicFolder { Path = path, Name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), Enabled = true, AddedDate = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        if (string.IsNullOrWhiteSpace(folder.Name)) folder.Name = path;
        _navigation.Database.AddManagedFolder(folder);
        _shell.ShowStatusBarLoading("Scanning folder...");
        try
        {
            await _scanner.ScanFolderAsync(path);
            _shell.ShowStatusBar("Folder added and scanned", 2400);
        }
        catch (Exception ex) { await Dialogs.ShowMessageAsync("Scan folder", ex.Message); }
        _navigation.InvalidateCache();
        _routeViews.Clear();
        _cachedLibraryTrackCount = null;
        _heroSourceContexts.Clear();
        _routeRefresh.Clear();
        _routeSearchApply.Clear();
        await RebuildLibraryTabViewsAsync(_startupCancellation.Token);
    }

    private async void AddHiddenFiles_Click(object sender, RoutedEventArgs e)
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.MusicLibrary };
        foreach (string extension in new[] { ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".wma", ".opus", ".aiff", ".ape", ".ac3" }) picker.FileTypeFilter.Add(extension);
        InitializeWithWindow.Initialize(picker, _platform.WindowHandle);
        var files = await picker.PickMultipleFilesAsync();
        if (files is null || files.Count == 0) return;
        int hidden = 0;
        foreach (var file in files)
        {
            // Canonical hide-by-path: updates the existing row (normalized
            // path match) instead of ever inserting a duplicate; files
            // outside the library are ignored without creating a row.
            if (!_navigation.Database.HideTrackByPath(file.Path)) continue;
            var track = _navigation.Database.GetTrackByPath(file.Path);
            if (track is null) continue;
            hidden++;
            try
            {
                var queue = _audioEngine.Queue.ToList();
                int qi = queue.FindIndex(t => t.Id == track.Id);
                if (qi >= 0) _audioEngine.RemoveFromQueue(qi);
            }
            catch { }
            if (_player.CurrentTrack?.Id == track.Id)
            {
                try { _audioEngine.Pause(); } catch { }
            }
        }
        if (hidden > 0)
        {
            await _shell.Library.RefreshCountsAndHomeAsync();
            await _shell.Library.LoadSettingsCollectionsAsync();
            await RefreshCurrentRouteInPlaceAsync();
        }
        if (hidden > 0)
            _shell.ShowStatusBarWithHiddenAction($"{hidden} file(s) hidden", 4000);
        else
            _shell.ShowStatusBar("No files hidden", 2400);
    }

    private void ResizeCurrentRouteList(bool fromResize = false, bool fromDrawerSettle = false, bool exactColumns = false)
    {
        if (_isDrawerTransitionActive) return;
        if (CurrentRouteRootForLayout() is not FrameworkElement content || RouteContentHost.ActualHeight <= 0) return;
        var list = FindDescendants<ListView>(content).FirstOrDefault();
        if (list is null) return;
        if (content is Grid)
        {
            list.Height = double.NaN;
            list.VerticalAlignment = VerticalAlignment.Stretch;
            if (_trackHeaderSyncs.TryGetValue(list, out var syncHeader))
                syncHeader();
            if (list.Tag is NavigationState gridState)
            {
                if (fromResize && IsFlipGrid(gridState))
                    ScheduleTrackGridResizeFlip(list, exactColumns);
                else
                    SettleCollectionGrid(list, gridState, animateSettle: fromDrawerSettle);
            }
            return;
        }
        if (content is not StackPanel page) return;
        page.Height = Math.Max(100, RouteContentHost.ActualHeight);
        double fixedHeight = page.Children.Where(x => !ReferenceEquals(x, list)).Sum(x => x.DesiredSize.Height) + Math.Max(0, page.Children.Count - 1) * page.Spacing;
        list.Height = Math.Max(100, page.Height - fixedHeight);
        if (list.Tag is NavigationState state)
        {
            if (fromResize && IsFlipGrid(state))
                ScheduleTrackGridResizeFlip(list);
            else
                SettleCollectionGrid(list, state, animateSettle: fromDrawerSettle);
        }
    }

    /// <summary>One unified settling pass when the drawer transition ends:
    /// force a layout so the container width is exact, refresh the panel
    /// metrics, then apply card sizes cleanly.</summary>
    private void SettleCollectionGrid(ListView list, NavigationState state, bool animateSettle = false)
    {
        if (IsFlipGrid(state))
        {
            if (_activeFlipContainers.Count > 0 || _activeFlipList is not null)
                ResetActiveTrackGridFlip();
            if (!double.IsNaN(list.Width))
                list.Width = double.NaN;
            list.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        try { list.UpdateLayout(); } catch (Exception) { }
        UpdateCollectionGridLayout(list, state, forceExact: true);
        var panel = FindDescendants<ItemsWrapGrid>(list).FirstOrDefault();
        (int start, int end) = GetVisibleIndexRange(list, panel);
        for (int i = start; i <= end; i++)
        {
            if (list.ContainerFromIndex(i) is ListViewItem container)
                ApplyCollectionGridCardSize(list, container, state, forceExact: true);
        }
    }

    private static (int Start, int End) GetVisibleIndexRange(ListView list, ItemsWrapGrid? panel)
    {
        if (list.Items.Count == 0) return (0, -1);
        int start = panel is { FirstVisibleIndex: >= 0 } ? panel.FirstVisibleIndex : 0;
        int end = panel is { LastVisibleIndex: >= 0 } ? Math.Min(list.Items.Count - 1, panel.LastVisibleIndex) : list.Items.Count - 1;
        return (start, end);
    }

    private void RefreshVisibleTrackRowArtworks(ListView list)
    {
        if (list.Items.Count == 0) return;
        list.UpdateLayout();
        int count = list.Items.Count;
        for (int index = 0; index < count; index++)
        {
            if (list.ContainerFromIndex(index) is not ListViewItem container
                || container.ContentTemplateRoot is not TrackTableRow row)
                continue;
            if (list.Items[index] is not ArtworkNavigationItem) continue; // artwork row chrome already realized at phase 0
            row.SetArtworkLoader(LoadTrackTableRowArtworkAsync);
            row.RefreshArtwork();
        }
    }

    private static void SetElementOpacityImmediate(UIElement view, float opacity, bool stopAnimation = true)
    {
        view.Opacity = opacity;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(view);
            if (stopAnimation) visual.StopAnimation("Opacity");
            visual.Opacity = opacity; // base value; an in-flight fade to 0 still completes naturally
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static void RestoreElementOpacity(UIElement view)
    {
        view.IsHitTestVisible = true;
        SetElementOpacityImmediate(view, 1f); // cancel fade-out and restore cached/grid/detail root
        // reverse GoBack reveal can start from clean Opacity=1 or own its own fade
    }

    private void ResetDetailViewInteractionState(UIElement view)
    {
        RestoreElementOpacity(view); // root + hit testing restored for cached/detail/grid reuse

        if (FindNamedDescendant<FrameworkElement>(view, "DetailHeroMetadataPanel") is not { } metadata) return;
        metadata.IsHitTestVisible = true;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(metadata, true);
            var visual = ElementCompositionPreview.GetElementVisual(metadata);
            visual.StopAnimation("Offset");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        try { metadata.InvalidateArrange(); metadata.UpdateLayout(); } catch { }
    }

    /// <summary>Root that should receive route-level layout when the reversible
    /// artist-detail underlay is mounted. The hidden cached grid stays in the
    /// visual tree but must not win FirstOrDefault scans.</summary>
    private UIElement? CurrentRouteRootForLayout()
    {
        if (_routeLayerHost is { } layer && ReferenceEquals(RouteContentHost.Content, layer))
            return _routeOverlayView ?? _routeUnderlayView;
        return RouteContentHost.Content as UIElement;
    }

    private void ScheduleCollectionGridLayout(ListView list, NavigationState state)
    {
        if (list is null || list.Visibility != Visibility.Visible) return;
        var metrics = _collectionGridLayouts.GetValue(list, _ => new CollectionGridLayoutMetrics());
        if (metrics.UpdateQueued) return;
        metrics.UpdateQueued = true;
        if (!_uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            metrics.UpdateQueued = false;
            UpdateCollectionGridLayout(list, state);
        }))
            metrics.UpdateQueued = false;
    }

    private void UpdateCollectionGridLayout(ListView list, NavigationState state, bool forceExact = false)
    {
        if (list is null || list.Visibility != Visibility.Visible) return;

        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool albumGrid = state.Page == "library" && state.Tab == "albums";
        bool iconGrid = state.Page == "library" && state.Tab == "genres";
        bool artistAlbumGrid = state.Page == "artist_detail" && state.DetailTab == "albums";
        if (!songGrid && !artistGrid && !albumGrid && !iconGrid && !artistAlbumGrid) return;
        var panel = FindDescendants<ItemsWrapGrid>(list).FirstOrDefault();
        if (panel is null) return;
        var metrics = _collectionGridLayouts.GetValue(list, _ => new CollectionGridLayoutMetrics());
        if (artistAlbumGrid)
        {
            double availableWidth = ResolveGridAvailableWidth(list, panel);
            if (!double.IsFinite(availableWidth) || availableWidth <= 32
                || !double.IsNaN(metrics.LastSlotWidth)
                    && Math.Abs(availableWidth - metrics.LastSlotWidth) < 1)
                return;
            metrics.LastSlotWidth = availableWidth;
            SetGridPanelSize(panel, 164, 204);
            return;
        }
        double width = ResolveGridAvailableWidth(list, panel);
        if (!double.IsFinite(width) || width <= 32) return;

        GridCardKind kind = songGrid
            ? GridCardKind.Track
            : artistGrid
                ? GridCardKind.Artist
                : iconGrid
                    ? GridCardKind.Genre
                    : GridCardKind.Album;
        if (_isDrawerTransitionActive && !forceExact)
            return;
        if (!forceExact && metrics.LastColumns > 0 && IsFlipGrid(state))
        {
            ScheduleTrackGridResizeFlip(list);
            return;
        }
        // forceExact (drawer settle / explicit refresh) bypasses hysteresis
        // for the same latch reason as the drawer flip: the settled width is
        // exact, so columns must be the exact raw count for that width.
        GridMetrics computed = ComputeGridMetrics(kind, width, forceExact ? 0 : metrics.LastColumns);
        if (!double.IsFinite(computed.ItemWidth) || computed.ItemWidth <= 0
            || (!forceExact && !double.IsNaN(metrics.LastSlotWidth) && Math.Abs(computed.ItemWidth - metrics.LastSlotWidth) < 1
                && panel.MaximumRowsOrColumns == computed.Columns))
            return;

        if (!double.IsFinite(computed.ArtworkSize) || computed.ArtworkSize <= 0
            || (songGrid && (!double.IsFinite(computed.ItemHeight) || computed.ItemHeight <= 0)))
            return;

        metrics.LastColumns = computed.Columns;
        metrics.LastSlotWidth = computed.ItemWidth;
        metrics.ArtworkSize = computed.ArtworkSize;
        metrics.ItemHeight = computed.ItemHeight;
        SetGridPanelSize(panel, computed.ItemWidth, computed.ItemHeight, computed.Columns);
        if (_isDrawerTransitionActive && !forceExact) return;
        (int start, int end) = GetVisibleIndexRange(list, panel);
        for (int i = start; i <= end; i++)
        {
            if (list.ContainerFromIndex(i) is ListViewItem container)
                ScheduleCollectionGridCardSize(list, container, state);
        }
    }

    private static GridMetrics ComputeGridMetrics(GridCardKind kind, double availableWidth, int previousColumns)
    {
        const double hysteresisPx = 12.0;
        double minWidth = kind switch
        {
            GridCardKind.Track => 310.0,
            GridCardKind.Artist => 232.0,
            _ => 185.0
        };
        double maxWidth = kind switch
        {
            GridCardKind.Track => double.PositiveInfinity,
            GridCardKind.Artist => 290.0,
            _ => 235.0
        };

        int rawColumns = Math.Max(1, (int)Math.Floor(availableWidth / minWidth));
        while (double.IsFinite(maxWidth) && rawColumns < 8 && (availableWidth / rawColumns) > maxWidth)
            rawColumns++;

        int columns = rawColumns;
        if (previousColumns > 0 && rawColumns != previousColumns)
        {
            if (rawColumns > previousColumns)
            {
                double upThreshold = Math.Min((previousColumns + 1) * minWidth, previousColumns * maxWidth) + hysteresisPx;
                if (availableWidth < upThreshold)
                    columns = previousColumns;
            }
            else
            {
                double downThreshold = (previousColumns * minWidth) - hysteresisPx;
                if (availableWidth >= downThreshold)
                    columns = previousColumns;
            }
        }

        if (kind is GridCardKind.Album or GridCardKind.Genre && availableWidth >= 900.0)
            columns = Math.Max(columns, 5);

        double itemWidth = Math.Max(1.0, Math.Floor((availableWidth - 2.0) / columns));
        double artworkSize = kind == GridCardKind.Track ? 90.0 : Math.Max(1.0, itemWidth - 16.0);
        double itemHeight = kind == GridCardKind.Track ? 102.0 : double.NaN;
        return new GridMetrics(columns, itemWidth, itemHeight, artworkSize);
    }

    private static double ResolveGridAvailableWidth(ListView list, ItemsWrapGrid panel)
    {
        double width = list.ActualWidth
            - list.Padding.Left - list.Padding.Right
            - list.BorderThickness.Left - list.BorderThickness.Right;
        var scrollViewer = FindDescendants<ScrollViewer>(list).FirstOrDefault();
        if (scrollViewer is { ViewportWidth: > 0 } && double.IsFinite(scrollViewer.ViewportWidth))
            width = width > 0 ? Math.Min(width, scrollViewer.ViewportWidth) : scrollViewer.ViewportWidth;
        if (double.IsFinite(width) && width > 0)
            width -= panel.Margin.Left + panel.Margin.Right;
        if ((!double.IsFinite(width) || width <= 0) && double.IsFinite(panel.ActualWidth))
            width = panel.ActualWidth;
        return width;
    }

    private static void SetGridPanelSize(ItemsWrapGrid panel, double itemWidth, double itemHeight, int columns = -1)
    {
        if (!double.IsFinite(itemWidth) || itemWidth <= 0)
            return;
        if (panel.HorizontalAlignment != HorizontalAlignment.Stretch)
            panel.HorizontalAlignment = HorizontalAlignment.Stretch;

        bool columnsChanged = columns > 0 && panel.MaximumRowsOrColumns != columns;
        bool widthChanged = !double.IsFinite(panel.ItemWidth) || panel.ItemWidth <= 0 || Math.Abs(panel.ItemWidth - itemWidth) > 0.5;
        if (columnsChanged && panel.MaximumRowsOrColumns > 0 && columns < panel.MaximumRowsOrColumns)
        {
            if (widthChanged) panel.ItemWidth = itemWidth;
            panel.MaximumRowsOrColumns = columns;
        }
        else
        {
            if (columnsChanged) panel.MaximumRowsOrColumns = columns;
            if (widthChanged) panel.ItemWidth = itemWidth;
        }

        if (double.IsNaN(itemHeight))
        {
            if (!double.IsNaN(panel.ItemHeight))
                panel.ItemHeight = double.NaN;
        }
        else if (double.IsFinite(itemHeight) && itemHeight > 0
            && (!double.IsFinite(panel.ItemHeight) || panel.ItemHeight <= 0 || Math.Abs(panel.ItemHeight - itemHeight) > 0.5))
        {
            panel.ItemHeight = itemHeight;
        }
    }

    private void ScheduleCollectionGridCardSize(ListView list, ListViewItem container, NavigationState state)
    {
        var sizing = _gridCardSizing.GetValue(container, _ => new GridCardSizingState());
        if (sizing.UpdateQueued) return;
        sizing.UpdateQueued = true;
        if (!_uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            sizing.UpdateQueued = false;
            ApplyCollectionGridCardSize(list, container, state);
        }))
            sizing.UpdateQueued = false;
    }

    /// <summary>Applies the current slot metrics to one realized card. Direct
    /// property writes only (no artwork brush recreation); the reflow
    /// storyboard is skipped while the drawer transition owns the layout.</summary>
    private void ApplyCollectionGridCardSize(ListView list, ListViewItem container, NavigationState state, bool forceExact = false)
    {
        var sizing = _gridCardSizing.GetValue(container, _ => new GridCardSizingState());
        if (list.Visibility != Visibility.Visible
            || !_collectionGridLayouts.TryGetValue(list, out var metrics)
            || metrics.LastSlotWidth <= 0
            || metrics.ArtworkSize <= 0)
            return;

        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool iconGrid = state.Page == "library" && state.Tab == "genres";
        if (!songGrid && !artistGrid && !iconGrid && !(state.Page == "library" && state.Tab == "albums"))
            return;

        double cardHeight = double.IsFinite(metrics.ItemHeight) && metrics.ItemHeight > 0
            ? Math.Max(1, metrics.ItemHeight - 12)
            : 90;
        if (songGrid)
        {
            var card = FindNamedDescendant<Border>(container, "TrackCard");
            ResetCardReflowAnimation(card); // an in-flight reflow must never fight the new size
            StretchGridCardWidth(card);
            bool resized = SetElementHeight(card, cardHeight, forceExact);
            double artworkSize = Math.Max(1, cardHeight); // strict 1:1 with the card height
            SetElementSize(FindNamedDescendant<Grid>(container, "TrackArtwork"), artworkSize, artworkSize);
            if (resized && card is not null && !_isDrawerTransitionActive)
                AnimateGridCardReflow(card, sizing.IsHovered);
            return;
        }

        if (artistGrid)
        {
            var card = FindNamedDescendant<FrameworkElement>(container, "ArtistCardRoot");
            ResetCardReflowAnimation(card);
            StretchGridCardWidth(card);
            if (card is not null && !double.IsNaN(card.Height))
                card.Height = double.NaN;
            return;
        }

        string rootName = iconGrid ? "GenreCardRoot" : "CollectionCardRoot";
        var collectionCard = FindNamedDescendant<FrameworkElement>(container, rootName);
        ResetCardReflowAnimation(collectionCard);
        StretchGridCardWidth(collectionCard);
        if (collectionCard is not null && !double.IsNaN(collectionCard.Height))
            collectionCard.Height = double.NaN;
    }

    /// <summary>Card roots are ALWAYS stretch with Width = Auto: the
    /// ItemsWrapGrid cell (panel.ItemWidth) owns the width, so mid-toggle
    /// shrinkage is seamless with no clipping and no end-of-animation snap.</summary>
    private static void StretchGridCardWidth(FrameworkElement? card)
    {
        if (card is null) return;
        if (!double.IsNaN(card.Width)) card.Width = double.NaN;
        card.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    private static bool SetElementHeight(FrameworkElement? element, double height, bool forceExact = false)
    {
        if (element is null || !double.IsFinite(height) || height <= 0) return false;
        bool meaningfulChange = !double.IsFinite(element.Height) || Math.Abs(element.Height - height) >= 1;
        if (meaningfulChange || (forceExact && Math.Abs(element.Height - height) > 0.01))
        {
            element.Height = height;
            return meaningfulChange;
        }
        return false;
    }

    /// <summary>Stops any in-flight reflow/resize scale animation on a card so
    /// an old animation can never fight a newly written size.</summary>
    private static void ResetCardReflowAnimation(FrameworkElement? card)
    {
        if (card is null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(card);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static bool SetElementSize(FrameworkElement? element, double width, double height)
    {
        if (element is null || !double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
            return false;
        bool changed = false;
        if (!double.IsFinite(element.Width) || Math.Abs(element.Width - width) >= 1)
        {
            element.Width = width;
            changed = true;
        }
        if (!double.IsFinite(element.Height) || Math.Abs(element.Height - height) >= 1)
        {
            element.Height = height;
            changed = true;
        }
        return changed;
    }

    private void UpdatePlaybackArtworkSize()
    {
        double size = PlaybackBar.ActualHeight - PlaybackBar.BorderThickness.Top - PlaybackBar.BorderThickness.Bottom;
        if (size > 0 && Math.Abs(PlaybackArtworkFrame.Width - size) > 0.5)
            PlaybackArtworkFrame.Width = size;
    }

    private void SidebarToggle_Click(object sender, RoutedEventArgs e)
    {
        // Silent rapid-click guard: ignore extra toggles while a toggle is in
        // flight - never disable the button, change the cursor, or block.
        if (_isSidebarToggleBusy) return;
        _isSidebarToggleBusy = true;
        // Arm the one-shot unlock BEFORE starting the transition so it always
        // releases (~260ms, after drawer + FLIP settle) even if canceled.
        var unlockTimer = EnsureSidebarToggleUnlockTimer();
        unlockTimer.Stop();
        unlockTimer.Start();
        NavigationSidebar.TogglePane();
        AbortActiveFlightForSidebarToggle();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer EnsureSidebarToggleUnlockTimer()
    {
        if (_sidebarToggleUnlockTimer is not null) return _sidebarToggleUnlockTimer;
        var timer = _uiDispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(260);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _isSidebarToggleBusy = false;
        };
        _sidebarToggleUnlockTimer = timer;
        return timer;
    }
    private void Playlists_Click(object sender, RoutedEventArgs e) => _ = ShowPlaylistsPopupAsync();
    private void HomeShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string target }) _ = NavigateHomeTargetAsync(target);
    }

    private Task NavigateHomeTargetAsync(string target)
    {
        if (IsAlreadyOnSidebarTarget(target)) return Task.CompletedTask;
        return target switch
        {
            "songs" => NavigateAsync(new NavigationState("library", "songs", TrackLayout: _trackLayout)),
            "folders" => NavigateAsync(new NavigationState("folders", TrackLayout: _trackLayout)),
            _ => NavigateAsync(new NavigationState(target))
        };
    }

    // Immediate clean cut for departing detail views on hero returns: once
    // the hero rect is captured, the departing container is collapsed at
    // frame 0 so its text/tracklist can never bleed over the returning
    // grid. Visibility is binding-driven and re-applied on next entry;
    // FinishDetailContentExit/ResetDetailViewInteractionState restore
    // opacity/hit-testing for reuse.
    private static void CollapseDepartingDetailView(FrameworkElement? view)
    {
        if (view == null) return;
        try
        {
            view.Visibility = Visibility.Collapsed;
            view.Opacity = 0;
            view.IsHitTestVisible = false;
        }
        catch { }
    }

    private void CollapseInactiveDetailViews()
    {
        try
        {
            string page = _currentRoute.Page;
            foreach (var (key, cachedView) in _routeViews)
            {
                bool isArtistDetail = key.StartsWith("artist_detail", StringComparison.OrdinalIgnoreCase);
                bool isAlbumDetail = key.StartsWith("album_detail", StringComparison.OrdinalIgnoreCase);
                if (!isArtistDetail && !isAlbumDetail) continue;
                if (isArtistDetail && string.Equals(page, "artist_detail", StringComparison.OrdinalIgnoreCase)) continue;
                if (isAlbumDetail && string.Equals(page, "album_detail", StringComparison.OrdinalIgnoreCase)) continue;
                CollapseDepartingDetailView(cachedView as FrameworkElement);
            }
        }
        catch { }
    }

    private async void GoBack_Click(object sender, RoutedEventArgs e)
    {
        if (_heroIsReverse && (_heroTransitionPending || _heroAnimationStarted))
            return;
        if (_detailExitInProgress)
            return; // ignore rapid repeated GoBack while reverse detail exit is active
        if (AppearancePanel.Visibility == Visibility.Visible)
        {
            if (ShellContent.Appearance.IsEditorVisible) Cancel_Click(sender, e);
            else CancelEditor();
            return;
        }
        if (string.Equals(_currentRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase) && _playlistHeroEntered)
        {
            await ExecutePlaylistReverseHeroBackAsync();
            return;
        }

        if (_navigationHistory.Count > 0)
        {
            var target = _navigationHistory.Pop();
            // Header back is PAGE back: while inside the folder system, never
            // land on another folder route (bounces to Added Folders or back
            // into a subfolder). The breadcrumb up-arrow is the folder step.
            if (IsFolderRoute(_currentRoute))
            {
                while (IsFolderRoute(target) && _navigationHistory.Count > 0)
                    target = _navigationHistory.Pop();
                if (IsFolderRoute(target))
                    target = new NavigationState(); // history exhausted inside folders â†’ Home
            }

            bool nestedDetailReturn = _currentRoute.Page is "album_detail" or "artist_detail"
                && target.Page is "album_detail" or "artist_detail"
                && _currentRoute != target;
            if (nestedDetailReturn)
            {
                PrepareDetailReturnTransition(target);
                await ReplaceDetailViewWithExitAsync(target, pushHistory: false, isBackNavigation: true);
                return;
            }

            FrameworkElement? departingDetailView = null;
            bool shouldAnimateDetailExit = _currentRoute.Page is "album_detail" or "artist_detail";
            if (shouldAnimateDetailExit)
            {
                departingDetailView = _routeOverlayView as FrameworkElement
                    ?? RouteContentHost.Content as FrameworkElement;
                if (departingDetailView is null
                    || FindNamedDescendant<FrameworkElement>(departingDetailView, "DetailHeroMetadataPanel") is null)
                    departingDetailView = null;
            }

            bool detailExitStarted = departingDetailView is not null;
            if (detailExitStarted)
            {
                _detailExitInProgress = true;
                departingDetailView!.IsHitTestVisible = false;
            }

            try
            {
                PrepareDetailReturnTransition(target); // start reverse Hero independently/concurrently
                if (!detailExitStarted)
                {
                    await NavigateAsync(target, pushHistory: false, isBackNavigation: true);
                }
                else
                {
                    // Immediate clean cut: PrepareDetailReturnTransition has
                    // already captured the hero rect, so collapse the
                    // departing detail NOW (no cross-fade over the grid).
                    CollapseDepartingDetailView(departingDetailView);
                    await NavigateAsync(target, pushHistory: false, isBackNavigation: true); // Hero + destination mount

                    if (_detailExitInProgress)
                    {
                        RemoveDetailOverlayForReveal(departingDetailView); // no overlap begins only here
                        if (_routeUnderlayView is { } returningUnderlay)
                            await PlayUnderlayRevealAsync(returningUnderlay); // Phase 2 (suppressed for hero returns)
                    }
                }
            }
            finally
            {
                if (_detailExitInProgress)
                {
                    FinishDetailContentExit(departingDetailView);
                    _detailExitInProgress = false;
                }
            }
        }
        else if (_currentRoute.Page != "home")
        {
            await NavigateAsync(new NavigationState(), pushHistory: false, isBackNavigation: true);
        }
    }

    /// <summary>Single-layer nested-detail replacement: phased departing exit,
    /// complete removal, then incoming reset + entrance. Never stages two detail
    /// views in _routeLayerHost. _routeViews caches are preserved.</summary>
    private async Task ReplaceDetailViewWithExitAsync(NavigationState target, bool pushHistory, bool isBackNavigation)
    {
        FrameworkElement? departingView = _routeOverlayView as FrameworkElement
            ?? RouteContentHost.Content as FrameworkElement;
        if (_routeLayerHost is { } activeLayer && ReferenceEquals(RouteContentHost.Content, activeLayer))
        {
            // _routeOverlayView is authoritative inside _routeLayerHost.
            departingView = _routeOverlayView as FrameworkElement;
        }

        bool hasDetailContent = departingView is not null
            && FindNamedDescendant<FrameworkElement>(departingView, "DetailHeroMetadataPanel") is not null;
        if (!hasDetailContent)
        {
            await NavigateAsync(target, pushHistory, isBackNavigation);
            return;
        }

        _detailExitInProgress = true; // reject repeated replacement/GoBack while exiting
        departingView!.IsHitTestVisible = false;
        try
        {
            if (_heroIsReverse || _heroTransitionPending)
            {
                // Immediate clean cut (hero rect already captured): the
                // departing detail never cross-fades over the incoming one.
                // Forward ArtistDetail->AlbumDetail included: the metadata-
                // only exit fade would strand the large artist portrait
                // (outside the metadata panel) on screen during the flight.
                CollapseDepartingDetailView(departingView);
            }
            else
            {
                await PlayDetailContentExitAsync(departingView); // Phase 1, 120ms
            }

            ResetDetailViewInteractionState(departingView); // reset cached view before reuse
            ReleaseRouteLayerForReplacement();               // removes hidden cached grid + _routeOverlayView
            RouteContentHost.Content = null;                 // release departing view / empty _routeLayerHost
            _detailExitInProgress = false;                   // incoming receives normal PresentRouteView entrance

            await NavigateAsync(target, pushHistory, isBackNavigation); // Phase 2 incoming scale + fade + Hero
        }
        finally
        {
            ResetDetailViewInteractionState(departingView);
            if (_detailExitInProgress)
            {
                ReleaseRouteLayerForReplacement();
                RouteContentHost.Content = null;
                _detailExitInProgress = false;
            }
        }
    }

    private void CancelActiveTabTransition()
    {
        if (_activeTabTransitionTarget is not { } previous) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(previous, true);
            var previousVisual = ElementCompositionPreview.GetElementVisual(previous);
            previousVisual.StopAnimation("Translation");
            previousVisual.StopAnimation("Opacity");
            previousVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            previousVisual.Opacity = 1f; // snap currently exiting tab back before latest navigation
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        _activeTabTransitionTarget = null;
    }

    /// <summary>Drilling deeper inside the folder explorer must not stack one
    /// page-history entry per subfolder: the header back button is page back
    /// (returns to the previous distinct page), while the breadcrumb up-arrow
    /// is the only folder-level step-up.</summary>
    /// <summary>Folder drill-down kept INSIDE the All Songs â†’ Folders tab:
    /// the library route carries the folder path in Key, so the sidebar stays
    /// on All Songs and the header/tab strip never switch to the standalone
    /// Folders page.</summary>
    private static bool IsFoldersTabDrill(NavigationState state) =>
        string.Equals(state.Page, "library", StringComparison.OrdinalIgnoreCase)
        && string.Equals(state.Tab, "folders", StringComparison.OrdinalIgnoreCase)
        && !string.IsNullOrEmpty(state.Key);

    /// <summary>Rootâ†”drill transitions inside All Songs â†’ Folders keep the
    /// exact same header, tab strip and toolbar, so the shell-chrome sync
    /// (which rebuilds the toolbar and re-queries folder counts, twice per
    /// navigation) is skipped: only the content host below swaps. The
    /// top-bar search box is re-keyed to the incoming route, not rebuilt.</summary>
    private static bool IsSameFoldersTabSurface(NavigationState from, NavigationState to) =>
        string.Equals(from.Page, "library", StringComparison.OrdinalIgnoreCase)
        && string.Equals(to.Page, "library", StringComparison.OrdinalIgnoreCase)
        && string.Equals(from.Tab, "folders", StringComparison.OrdinalIgnoreCase)
        && string.Equals(to.Tab, "folders", StringComparison.OrdinalIgnoreCase);

    private void RebindTopBarSearch(NavigationState state)
    {
        if (_topBarSearch is not { } search) return;
        if (_topBarSearchHandler is not null)
            search.TextChanged -= _topBarSearchHandler;
        string key = RouteKey(state);
        _topBarSearchHandler = (_, _) => _routeSearchApply.GetValueOrDefault(key)?.Invoke(search.Text);
        search.TextChanged += _topBarSearchHandler;
        search.Text = _routeSearch.GetValueOrDefault(key, string.Empty);
    }

    private static bool IsFolderRoute(NavigationState state) =>
        string.Equals(state.Page, "folder_detail", StringComparison.OrdinalIgnoreCase)
        || string.Equals(state.Page, "folders", StringComparison.OrdinalIgnoreCase)
        || (string.Equals(state.Page, "library", StringComparison.OrdinalIgnoreCase)
            && string.Equals(state.Tab, "folders", StringComparison.OrdinalIgnoreCase));

    private static bool IsFolderDrill(NavigationState from, NavigationState to) =>
        IsFolderRoute(from) && IsFolderRoute(to);

    private async Task NavigateAsync(NavigationState state, bool pushHistory = true, bool isBackNavigation = false)
    {
        // Instant visual feedback + latest-wins: chrome + cancellation happen before any await.
        var previousRoute = _currentRoute;
        _currentRoute = state;
        CancelActiveTabTransition();
        if (!_heroTransitionPreparedForNavigation)
            CancelHeroTransition(force: true);
        _heroTransitionPreparedForNavigation = false;
        if (AppearancePanel.Visibility == Visibility.Visible) ReturnFromAppearance();
        if (pushHistory && previousRoute != state)
        {
            bool playlistSwitch = string.Equals(previousRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase)
                && string.Equals(state.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase)
                && previousRoute.Id != state.Id;
            if (!playlistSwitch && !IsFolderDrill(previousRoute, state))
                _navigationHistory.Push(previousRoute);
        }

        int tabTransitionDirection = previousRoute.Page == "library"
            && state.Page == "library"
            && !string.Equals(previousRoute.Tab, state.Tab, StringComparison.OrdinalIgnoreCase)
                ? Array.IndexOf(new[] { "songs", "artists", "albums", "genres", "folders" }, state.Tab)
                    .CompareTo(Array.IndexOf(new[] { "songs", "artists", "albums", "genres", "folders" }, previousRoute.Tab))
                : previousRoute.Page == "artist_detail"
                    && state.Page == "artist_detail"
                    && !string.Equals(previousRoute.DetailTab, state.DetailTab, StringComparison.OrdinalIgnoreCase)
                        ? Array.IndexOf(new[] { "tracks", "albums" }, state.DetailTab)
                            .CompareTo(Array.IndexOf(new[] { "tracks", "albums" }, previousRoute.DetailTab))
                        : 0;

        if (!IsPendingForwardHero(state))
        {
            // In-tab folder drill: header/tabs/toolbar stay mounted untouched;
            // only the content host below the breadcrumb swaps.
            if (IsSameFoldersTabSurface(previousRoute, state))
            {
                RebindTopBarSearch(state);
                UpdateViewModeToggle(state.TrackLayout == "grid");
            }
            else
                SynchronizeShellChrome(state); // synchronously acknowledge click before any awaited loading/layout
        }

        // Same-surface swaps (List/Grid toggle, folder drill) replace only
        // the content host: never flash the loading ring over the mounted
        // header/tabs on a cache miss (first visit to the other layout).
        bool sameSurfaceSwap =
            string.Equals(previousRoute.Page, state.Page, StringComparison.OrdinalIgnoreCase)
            && string.Equals(previousRoute.Tab, state.Tab, StringComparison.OrdinalIgnoreCase)
            && (state.Page == "library" || state.Page is "folders" or "folder_detail");
        // Folder-surface transitions (in-tab drill, and folders â†”
        // folder_detail on the standalone page) never show the loading
        // placeholder or replay the entrance fade: on a first-time
        // _routeViews miss the previous view stays mounted until the new
        // page's data is ready, then swaps in seamlessly (no first-open
        // flash). Cached revisits skip the entrance too.
        bool folderDrillTransition =
            IsSameFoldersTabSurface(previousRoute, state) || IsFolderDrill(previousRoute, state);
        await RenderRouteAsync(state, pushHistory: false, tabTransitionDirection: tabTransitionDirection,
            replayEntrance: !isBackNavigation && !folderDrillTransition,
            showLoading: !sameSurfaceSwap && !folderDrillTransition);
    }

    private async Task RenderRouteAsync(
        NavigationState state,
        bool pushHistory = false,
        int tabTransitionDirection = 0,
        bool replayEntrance = true,
        bool dismissStartupSplash = false,
        bool animateStartupSplash = false,
        bool showLoading = true)
    {
        if (pushHistory && _currentRoute != state)
        {
            bool playlistSwitch = string.Equals(_currentRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase)
                && string.Equals(state.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase)
                && _currentRoute.Id != state.Id;
            if (!playlistSwitch && !IsFolderDrill(_currentRoute, state))
                _navigationHistory.Push(_currentRoute);
        }
        var chromePreviousRoute = _currentRoute;
        _currentRoute = state;
        string layout = state.TrackLayout == "grid" ? "grid" : "list";
        if (state.Page is "folders" or "folder_detail" || (state.Page == "library" && state.Tab == "folders"))
            _trackLayout = layout;
        else if (state.Page == "library" && state.Tab == "songs")
            _trackLayout = layout;
        if (!IsPendingForwardHero(state))
        {
            // Same in-tab drill fast path as NavigateAsync: never rebuild the
            // All Songs header/tab strip for a simple folder-level change
            // (this also covers in-place refreshes of the current drill).
            if (IsSameFoldersTabSurface(chromePreviousRoute, state))
            {
                RebindTopBarSearch(state);
                UpdateViewModeToggle(state.TrackLayout == "grid");
            }
            else
                SynchronizeShellChrome(state);
        }
        CancelRouteLoad();
        if (_activeFlipContainers.Count > 0 || _activeFlipList is not null)
            ResetActiveTrackGridFlip();
        var previousRoot = RouteContentHost.Content as DependencyObject;
        if (previousRoot is not null)
        {
            foreach (var prevList in FindDescendants<ListView>(previousRoot))
                ResetCollectionGridFadeVisual(prevList);
        }
        CancelPendingTabArtworkLoads(previousRoot); // cancel obsolete departing-tab decodes; caches stay intact
        _artworkRouteCancellation = new CancellationTokenSource();
        _routeNavigationCts = new CancellationTokenSource(); // latest-wins per-navigation token
        var cancellation = _routeNavigationCts;
        long generation = ++_routeLoadGeneration;
        bool isHome = state.Page == "home";
        AppearancePanel.Visibility = Visibility.Collapsed;
        if (isHome)
        {
            ShellGrid.ColumnDefinitions[0].Width = GridLength.Auto;
            ShellGrid.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            // Respect the user's current rail state: never force-collapse on
            // navigation, or the content column (and any in-flight hero
            // measurement) shifts sideways mid-transition.
            ShellRailSpacer.Width = NavigationSidebar.IsExpanded ? 232d : 68d;
            RightContentGrid.HorizontalAlignment = HorizontalAlignment.Stretch;
            RightContentGrid.VerticalAlignment = VerticalAlignment.Stretch;
            RightContentGrid.Width = double.NaN;
            RightContentGrid.Margin = new Thickness(0);
            ContentFrame.HorizontalAlignment = HorizontalAlignment.Stretch;
            ContentFrame.VerticalAlignment = VerticalAlignment.Stretch;
            ContentFrame.Width = double.NaN;
            ContentFrame.Margin = new Thickness(0);
            ShellContent.ShowHome();
        }
        else
        {
            ShellContent.ShowRoute();
        }
        if (isHome)
        {
            try
            {
                var homeData = await _navigation.LoadAsync(state, cancellation.Token);
                if (generation != _routeLoadGeneration || cancellation.IsCancellationRequested) return;
                if (homeData.Home is { } home) PopulateHome(home); // shortcuts + playlists synchronously populated
                ShellContent.Home.UpdateLayout();
                ShellContent.Home.Transitions.Clear(); // no built-in WinUI entrance on Home children

                Task homeEntrance = replayEntrance
                    ? PlayHomeEntrance(ShellContent.Home) // stage + run scale/fade; no blank/pop-in frame
                    : RestoreHomeContent(ShellContent.Home); // cached/return Home remains visible
                if (dismissStartupSplash)
                {
                    // NOVA: the reveal is gated on the ring's deceleration
                    // completing (LoadingAnimationStopped latches the task)
                    // AND the Home entrance - splash fade starts only when
                    // both are done, so the shell never shows a blank frame.
                    await Task.WhenAll(_novaRingStopped.Task, homeEntrance);
                    await DismissNovaSplashAsync(animateStartupSplash);
                }
                else
                {
                    await homeEntrance;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[WinUI navigation] Failed to load Home: {ex}");
                App.WriteStartupTrace($"Navigation route 'home' failed: {ex}");
                WindowStatusText.Text = $"Home could not load: {ex.Message}";
                WindowStatusText.Visibility = Visibility.Visible;
            }
            return;
        }

        string routeKey = RouteKey(state);
        if (_routeViews.TryGetValue(routeKey, out var cachedView))
        {
            if (state.Page is "artist_detail" or "album_detail")
            {
                var cachedArtwork = FindDescendants<Border>(cachedView)
                    .FirstOrDefault(candidate => Equals(candidate.Tag, "detail-hero-artwork"));
                _activeDetailArtworkTarget = cachedArtwork;
                if (cachedArtwork is not null && IsPendingForwardHero(state))
                {
                    if (cachedArtwork.Background is Microsoft.UI.Xaml.Media.ImageBrush { ImageSource: { } existingSource })
                    {
                        SetHeroFloatingImageSource(existingSource);
                        SetDetailHeroPlaceholderVisibility(cachedArtwork, false);
                    }
                    else if (_heroImageSource is { } cachedSource)
                    {
                        cachedArtwork.Background = new Microsoft.UI.Xaml.Media.ImageBrush
                        {
                            ImageSource = cachedSource,
                            Stretch = Stretch.Fill
                        };
                        SetDetailHeroPlaceholderVisibility(cachedArtwork, false);
                    }
                    else
                    {
                        cachedArtwork.Background = CreateHeroPlaceholderBackground();
                        SetDetailHeroPlaceholderVisibility(cachedArtwork, true);
                    }
                    HideHeroElement(cachedArtwork, restoreOpacity: 1, hiddenOpacity: 0.01);
                }
            }
            if (state.Page == "artist_detail")
                SetArtistDetailContentState(cachedView, state.DetailTab == "albums" ? 1 : 0, animate: false);
            if (state.Page == "library")
                UpdateLibrarySubtitle(state.Tab, FindDescendants<ListView>(cachedView).FirstOrDefault()?.Items.Count ?? 0);
            else if (state.Page == "folder_detail")
                WindowTitleSubtitle.Text = CountLabel(FindDescendants<ListView>(cachedView).FirstOrDefault()?.Items.Count ?? 0, "track");
            PresentRouteView(cachedView, tabTransitionDirection, replayEntrance);
            if (_multiSelectMode) SetMultiSelectMode(true);
            ResizeCurrentRouteList();
            // Cached pages keep their data objects, but navigation cancels the
            // previous route's artwork tokens. Resolved artist portraits are
            // applied from the in-memory cache first so reattaching the grid
            // never rebinds or re-decodes an image that was already on screen.
            foreach (var list in FindDescendants<ListView>(cachedView))
            {
                for (int i = 0; i < list.Items.Count; i++)
                {
                    if (list.ContainerFromIndex(i) is not ListViewItem) continue;
                    if (list.Items[i] is not ArtworkNavigationItem item) continue;
                    SeedCachedArtistArtwork(item);
                    StartArtworkLoad(item);
                }
                if (!_heroTransitionPending && !_heroAnimationStarted)
                    RestoreGridCardArtworkHosts(list);
            }
            return;
        }

        if (showLoading && !IsPendingForwardHero(state) && !ShouldPreserveRouteUnderlay(state))
        {
            var loading = new ProgressRing { IsActive = true, Width = 38, Height = 38, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RouteContentHost.Content = loading;
        }
        try
        {
            // In-tab folder drill: load the folder's contents, but keep the
            // library route/state so All Songs chrome stays put.
            var loadState = IsFoldersTabDrill(state)
                ? new NavigationState("folder_detail", Key: state.Key, Label: state.Label, TrackLayout: state.TrackLayout)
                : state;
            var data = await _navigation.LoadAsync(loadState, cancellation.Token);
            if (generation != _routeLoadGeneration || cancellation.IsCancellationRequested) return;
            if (state.Page == "library")
                UpdateLibrarySubtitle(state.Tab, data.Items.Count);
            else if (state.Page == "folder_detail")
            {
                int immediate = state.Key is { Length: > 0 } directory
                    ? data.Items.Count(item => item.Track?.FilePath is { } filePath && IsImmediateChildOf(directory, filePath))
                    : data.Items.Count;
                WindowTitleSubtitle.Text = CountLabel(immediate, "track");
            }
            var view = BuildNavigationPage(state, data);
            _routeViews[routeKey] = view;
            PresentRouteView(view, tabTransitionDirection, replayEntrance);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[WinUI navigation] Failed to build route '{routeKey}': {ex}");
            App.WriteStartupTrace($"Navigation route '{routeKey}' failed: {ex}");
            var errorView = new StackPanel
            {
                Margin = new Thickness(20),
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "This page could not be loaded.", Foreground = GetBrush("PrimaryTextBrush"), FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold },
                    new TextBlock { Text = ex.Message, Foreground = GetBrush("SecondaryTextBrush"), FontSize = 12, TextWrapping = TextWrapping.Wrap }
                }
            };
            MountRouteView(errorView);
        }
    }

    private void CancelRouteLoad()
    {
        _routeNavigationCts?.Cancel();
        _routeNavigationCts?.Dispose();
        _routeNavigationCts = null;
    }

    private bool ShouldPreserveRouteUnderlay(NavigationState state)
    {
        bool isArtistDetail = string.Equals(state.Page, "artist_detail", StringComparison.OrdinalIgnoreCase);
        bool isAlbumDetail = string.Equals(state.Page, "album_detail", StringComparison.OrdinalIgnoreCase);
        if (!isArtistDetail && !isAlbumDetail)
            return false;
        if (_routeLayerHost is not null && ReferenceEquals(RouteContentHost.Content, _routeLayerHost))
            return true;
        var currentRoot = RouteContentHost.Content as UIElement;
        return isArtistDetail ? IsArtistsGridRoot(currentRoot) : IsAlbumsGridRoot(currentRoot);
    }

    private bool IsArtistsGridRoot(UIElement? view)
    {
        if (view is null) return false;
        return FindRouteViewKey(view)?.StartsWith("library|artists|", StringComparison.OrdinalIgnoreCase) == true;
    }

    private bool IsAlbumsGridRoot(UIElement? view)
    {
        if (view is null) return false;
        return FindRouteViewKey(view)?.StartsWith("library|albums|", StringComparison.OrdinalIgnoreCase) == true;
    }

    private string? FindRouteViewKey(UIElement view)
    {
        foreach (var (key, cachedView) in _routeViews)
            if (ReferenceEquals(cachedView, view)) return key;
        return null;
    }

    private void MountRouteView(UIElement view)
    {
        // Entering-view reset for EVERY route: a previous exit/fade may
        // have collapsed or opacity-poisoned the cached view (or an
        // interrupted fade-in left composition opacity at 0). Stop any
        // entrance/fade animations and pin neutral state so a cached
        // collection/detail view can never stay invisible. Visual.Offset
        // is intentionally untouched (layout-owned); Translation is the
        // composition entrance offset and is zeroed instead.
        try
        {
            if (view is FrameworkElement enteringView)
            {
                enteringView.Visibility = Visibility.Visible;
                enteringView.Opacity = 1;
                enteringView.IsHitTestVisible = true;
                try
                {
                    var visual = ElementCompositionPreview.GetElementVisual(enteringView);
                    visual.StopAnimation("Scale");
                    visual.StopAnimation("Translation");
                    visual.StopAnimation("Opacity");
                    visual.Scale = Vector3.One;
                    visual.Properties.InsertVector3("Translation", Vector3.Zero);
                    visual.Opacity = 1f;
                }
                catch { }
                if (_currentRoute.Page is "artist_detail" or "album_detail" or "playlist_detail")
                {
                    ResetDetailViewInteractionState(enteringView);
                    ResetDetailScrollAndTransforms(enteringView);
                }
                if (string.Equals(_currentRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase)
                    && !IsPendingForwardHero(_currentRoute))
                {
                    var heroArt = FindDescendantByName(enteringView, "PlaylistDetailHeroArtBorder") as FrameworkElement
                        ?? _activeDetailArtworkTarget as FrameworkElement;
                    if (heroArt != null)
                    {
                        _activeDetailArtworkTarget = heroArt;
                        ShowLivePlaylistDestArt(heroArt);
                        heroArt.Visibility = Visibility.Visible;
                    }
                }
            }
            try
            {
                var hostVisual = ElementCompositionPreview.GetElementVisual(RouteContentHost);
                hostVisual.StopAnimation("Opacity");
                hostVisual.Opacity = 1f;
            }
            catch { }
        }
        catch { }

        var currentRoot = RouteContentHost.Content as UIElement;

        if (_routeLayerHost is { } layer && ReferenceEquals(currentRoot, layer))
        {
            var underlay = _routeUnderlayView;
            if (underlay is not null && ReferenceEquals(view, underlay))
            {
                if (_detailExitInProgress)
                {
                    // Keep the departing detail mounted/visible-in-animation while
                    // returning; FinishDetailContentExit removes it after 180ms.
                    // Hidden underlay stays at Opacity=0 + no hit testing meanwhile.
                    if (_routeOverlayView is not null)
                        _routeOverlayView.IsHitTestVisible = false;
                    underlay.Opacity = 0;
                    underlay.IsHitTestVisible = false;
                    Canvas.SetZIndex(underlay, 0);
                    return;
                }

                // GoBack returns to the already-mounted cached grid. Remove only
                // the transient detail; do not reattach or rebind the underlay.
                RemoveRouteOverlay(layer);
                RestoreElementOpacity(underlay); // cached grid back at Composition Opacity=1 + hit testing
                Canvas.SetZIndex(underlay, 0);
                _routeOverlayView = null;
                return;
            }

            if (_currentRoute.Page is "artist_detail" or "album_detail"
                && underlay is not null)
            {
                if (!_detailExitInProgress
                    && _routeOverlayView is not null
                    && !ReferenceEquals(_routeOverlayView, underlay)
                    && !ReferenceEquals(view, _routeOverlayView))
                {
                    // Nested detail->detail (e.g. ArtistDetail->AlbumDetail):
                    // no cached library grid stays mounted; return to single-layer content.
                    ReleaseRouteLayerForReplacement();
                    RouteContentHost.Content = null;
                    RouteContentHost.Content = view;
                    return;
                }

                ReplaceRouteOverlay(layer, view); // retain hidden cached underlay
                return;
            }

            // Leaving the artist-detail underlay for an unrelated route.
            RemoveRouteOverlay(layer);
            if (underlay is not null)
            {
                if (layer.Children.Contains(underlay)) layer.Children.Remove(underlay);
                underlay.Opacity = 1;
                underlay.IsHitTestVisible = true;
                Canvas.SetZIndex(underlay, 0);
            }
            RouteContentHost.Content = null;
            _routeUnderlayView = null;
            _routeOverlayView = null;
            RouteContentHost.Content = view;
            return;
        }

        bool preserveRouteUnderlay =
            (string.Equals(_currentRoute.Page, "artist_detail", StringComparison.OrdinalIgnoreCase)
                && IsArtistsGridRoot(currentRoot)
                || string.Equals(_currentRoute.Page, "album_detail", StringComparison.OrdinalIgnoreCase)
                && IsAlbumsGridRoot(currentRoot))
            && !ReferenceEquals(view, currentRoot);

        if (!preserveRouteUnderlay)
        {
            ReleaseRouteLayerForReplacement();
            RouteContentHost.Content = view;
            return;
        }

        var underlayRoot = currentRoot!;
        RouteContentHost.Content = null; // release ContentControl's parent hold
        _routeUnderlayView = underlayRoot;
        _routeOverlayView = null;

        _routeLayerHost ??= new Grid();
        if (_routeLayerHost.Children.Contains(underlayRoot)) _routeLayerHost.Children.Remove(underlayRoot);
        _routeLayerHost.Children.Insert(0, underlayRoot); // full-size, still laid out; always below overlay
        ReplaceRouteOverlay(_routeLayerHost, view); // applies conceal + Z-order + overlay invariants
        RouteContentHost.Content = _routeLayerHost;
    }

    private void ReplaceRouteOverlay(Grid layer, UIElement view)
    {
        if (_routeOverlayView is { } previousOverlay && layer.Children.Contains(previousOverlay))
            layer.Children.Remove(previousOverlay);
        // Defensive: `view` may be a cached artist-detail view from an earlier
        // round trip. Never let a stale parent/child or visual state leak in.
        if (layer.Children.Contains(view)) layer.Children.Remove(view);

        if (_routeUnderlayView is { } underlay)
        {
            underlay.Opacity = 0; // concealed only visually; layout remains measurable
            underlay.IsHitTestVisible = false; // every click belongs to the overlay
            Canvas.SetZIndex(underlay, 0);
            SetElementOpacityImmediate(underlay, 0f, stopAnimation: false); // pin Opacity=0 without truncating 90ms fade

            int underlayIndex = -1;
            for (int i = 0; i < layer.Children.Count; i++)
                if (ReferenceEquals(layer.Children[i], underlay)) { underlayIndex = i; break; }
            if (underlayIndex < 0)
                layer.Children.Insert(0, underlay);
            else if (underlayIndex != 0)
            {
                layer.Children.Remove(underlay);
                layer.Children.Insert(0, underlay);
            }
        }

        view.Opacity = 1;
        view.IsHitTestVisible = true;
        Canvas.SetZIndex(view, 1); // explicitly above the cached grid on every entry
        layer.Children.Add(view); // rendered last as a second ordering safeguard
        _routeOverlayView = view;
    }

    /// <summary>Phase 2 after overlay removal: returning grid does micro-scale +
    /// fade. Card artwork (CardArtworkHost) remains hidden until reverse Hero
    /// restores that endpoint at CompleteHeroTransition.</summary>
    private async Task PlayUnderlayRevealAsync(UIElement underlay)
    {
        if (_heroIsReverse && _heroTransitionPending)
        {
            // Hero return: the destination must sit at its exact resting
            // rect from frame 0 - no entrance scale/fade under the flight.
            try
            {
                var v = ElementCompositionPreview.GetElementVisual(underlay);
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");
                v.Scale = Vector3.One;
                v.Opacity = 1f;
            }
            catch { }
            underlay.Opacity = 1;
            underlay.IsHitTestVisible = true;
            return;
        }
        var visual = ElementCompositionPreview.GetElementVisual(underlay);
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = new Vector3(0.985f, 0.985f, 1f);
            visual.Opacity = 0f;
            visual.CenterPoint = new Vector3(
                (float)((underlay as FrameworkElement)?.ActualWidth ?? 0.0) * 0.5f,
                (float)((underlay as FrameworkElement)?.ActualHeight ?? 0.0) * 0.5f,
                0f);

            var easing = visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(130);

            var scale = visual.Compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.InsertKeyFrame(0f, new Vector3(0.985f, 0.985f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, easing);

            var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, easing);

            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => completion.TrySetResult(true);
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();

            // Safe timeout; FinishDetailContentExit always restores final state.
            _ = await Task.WhenAny(completion.Task, Task.Delay(250));
        }
        catch (ArgumentException) { /* early unload; final reset below */ }
        catch (InvalidOperationException) { /* early unload; final reset below */ }
        finally
        {
            try
            {
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
    }

    private void RemoveDetailOverlayForReveal(UIElement? departingView)
    {
        CollapseDepartingDetailView(departingView as FrameworkElement);
        if (_routeLayerHost is not { } layer || !ReferenceEquals(RouteContentHost.Content, layer)) return;

        if (_routeOverlayView is not null && ReferenceEquals(_routeOverlayView, departingView))
            RemoveRouteOverlay(layer); // Phase 1 complete; no transparent overlay remains during reveal

        if (_routeUnderlayView is { } underlay)
        {
            underlay.Opacity = 0; // PlayUnderlayRevealAsync starts from here
            underlay.IsHitTestVisible = !_heroTransitionPending; // hero return: scrolling stays live
            Canvas.SetZIndex(underlay, 0);
        }
    }

    private void FinishDetailContentExit(UIElement? departingView)
    {
        if (departingView is not null)
            ResetDetailViewInteractionState(departingView); // reset cached view regardless of mounting branch

        if (_routeLayerHost is not { } layer || !ReferenceEquals(RouteContentHost.Content, layer)) return;

        bool returnSingleLayerDetail =
            _currentRoute.Page is "artist_detail" or "album_detail"
            && _routeUnderlayView is not null
            && _routeOverlayView is null
            && FindNamedDescendant<FrameworkElement>(_routeUnderlayView, "DetailHeroMetadataPanel") is not null;
        if (returnSingleLayerDetail)
        {
            var returningView = _routeUnderlayView!;
            if (layer.Children.Contains(returningView)) layer.Children.Remove(returningView);
            RouteContentHost.Content = null;
            _routeUnderlayView = null;
            _routeOverlayView = null;
            returningView.Opacity = 1;
            returningView.IsHitTestVisible = true;
            Canvas.SetZIndex(returningView, 0);
            ResetDetailViewInteractionState(returningView);
            RouteContentHost.Content = returningView; // no empty layer / hidden cached grid left behind
            return;
        }

        if (_routeOverlayView is not null
            && (departingView is null || ReferenceEquals(_routeOverlayView, departingView)))
            RemoveRouteOverlay(layer);

        if (_routeUnderlayView is { } underlay)
        {
            if (_routeOverlayView is null)
            {
                // Overlay has been removed; return grid can receive input and render.
                try
                {
                    var underlayVisual = ElementCompositionPreview.GetElementVisual(underlay);
                    underlayVisual.StopAnimation("Scale");
                    underlayVisual.Scale = Vector3.One;
                }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }

                RestoreElementOpacity(underlay); // Composition + XAML Opacity=1, hit testing on
                Canvas.SetZIndex(underlay, 0);
                if (!layer.Children.Contains(underlay))
                    layer.Children.Insert(0, underlay);
            }
            else
            {
                // Another detail view is still active; preserve layer invariants.
                underlay.Opacity = 0;
                underlay.IsHitTestVisible = false;
                Canvas.SetZIndex(underlay, 0);
                ResetDetailViewInteractionState(_routeOverlayView);
                Canvas.SetZIndex(_routeOverlayView, 1);
            }
        }
    }

    private void ReleaseRouteLayerForReplacement()
    {
        if (_routeLayerHost is { } layer)
        {
            if (_routeOverlayView is { } overlay && layer.Children.Contains(overlay))
                layer.Children.Remove(overlay);
            if (_routeUnderlayView is { } underlay && layer.Children.Contains(underlay))
                layer.Children.Remove(underlay);
        }
        if (_routeUnderlayView is { } underlayToRestore)
        {
            RestoreElementOpacity(underlayToRestore); // don't leak frame-0 fade-out into later navigation
            Canvas.SetZIndex(underlayToRestore, 0);
        }
        _routeUnderlayView = null;
        _routeOverlayView = null;
    }

    private void RemoveRouteOverlay(Grid layer)
    {
        if (_routeOverlayView is { } overlay && layer.Children.Contains(overlay))
            layer.Children.Remove(overlay);
        _routeOverlayView = null;
    }

    private void PresentRouteView(UIElement view, int tabTransitionDirection, bool replayEntrance = true)
    {
        string? incomingEntranceKey = GetListEntranceKey(_currentRoute);
        if (RouteContentHost.Content is DependencyObject previousRoot)
        {
            foreach (var list in FindDescendants<ListView>(previousRoot))
            {
                string? previousKey = list.Tag is NavigationState previousState
                    ? GetListEntranceKey(previousState)
                    : null;
                if (previousKey is not null
                    && !string.Equals(previousKey, incomingEntranceKey, StringComparison.OrdinalIgnoreCase))
                    ClearListThemeTransitions(list);
            }
        }
        var trackRowLists = incomingEntranceKey is null
            ? new List<ListView>()
            : FindDescendants<ListView>(view)
                .Where(list => list.Tag is NavigationState listState
                    && string.Equals(GetListEntranceKey(listState), incomingEntranceKey, StringComparison.OrdinalIgnoreCase))
                .ToList();
        // Playlist Details has ONE owner of entrance motion (the morph hero
        // flight + panel-in on forward enter, PlayPlaylistDetailSwitchEntrance
        // on detail->detail switch). The generic track-list scale/fade must
        // never run alongside them â€” that competing animation (plus its
        // overlap on switch, via the independent else-if below) was the
        // enter/back jitter. The list itself is still collected above for
        // artwork refresh; only its entrance animation is suppressed here.
        bool playTrackEntrance = replayEntrance
            && incomingEntranceKey is not null
            && trackRowLists.Count > 0
            && _currentRoute.Page != "playlist_detail";

        bool isDetailPage = _currentRoute.Page is "album_detail" or "artist_detail";
        bool playDetailEntrance = replayEntrance && isDetailPage && !_detailExitInProgress;
        bool isDetailRoute = _currentRoute.Page is "artist_detail" or "album_detail" or "playlist_detail" or "folder_detail" or "genre_detail";
        bool canTabSlide = replayEntrance
            && tabTransitionDirection != 0
            && !_heroTransitionPending
            && !_heroAnimationStarted
            && !_detailExitInProgress
            && !isDetailRoute
            && !playDetailEntrance;

        foreach (var list in trackRowLists)
            ClearListThemeTransitions(list); // WinUI built-ins can't replay; explicit Play* handles visuals

        CancelActiveTabTransition(); // snap any earlier slide before starting latest one

        if (_heroTransitionPending || _heroAnimationStarted || canTabSlide)
        {
            if (RouteContentHost.ContentTransitions is { Count: > 0 })
                RouteContentHost.ContentTransitions.Clear(); // custom tab slide only; built-in route transitions can't compete
        }
        if (IsPendingForwardHero(_currentRoute))
            SynchronizeShellChrome(_currentRoute);
        if (_currentRoute.Page is "artist_detail" or "album_detail" or "playlist_detail")
            ResetDetailViewInteractionState(view); // cached/forward/return views can never retain hidden state
        MountRouteView(view);
        bool playlistHeroEntrance = _playlistHeroEntrancePending;
        _playlistHeroEntrancePending = false; // consumed by this presentation, whatever it is
        if (_playlistDetailSwitchPending)
        {
            _playlistDetailSwitchPending = false;
            if (view is FrameworkElement switchView)
                PlayPlaylistDetailSwitchEntrance(switchView);
        }
        else if (playDetailEntrance && view is FrameworkElement detailView)
            PlayDetailContentEntrance(detailView); // cohesive non-Hero content; hero remains static
        else if (playlistHeroEntrance && _currentRoute.Page == "playlist_detail" && view is FrameworkElement playlistView)
            // Stage the panel hidden+offset in this same synchronous mount
            // (after MountRouteView's reset) so it can never flash one frame
            // at its final position before AnimatePlaylistDetailPanelIn runs
            // after the hero destination is measured. No layout animates here:
            // Composition Translation/Opacity only, no Margin/Width/Height.
            StagePlaylistDetailPanel(playlistView);
        if (_pendingFullPlayerDetailEntrance)
        {
            _pendingFullPlayerDetailEntrance = false;
            if (isDetailPage && !_heroTransitionPending && !_heroAnimationStarted
                && view is FrameworkElement fullPlayerDetailView)
                PlayFullPlayerDetailEntrance(fullPlayerDetailView);
        }
        else if (playTrackEntrance && !canTabSlide)
        {
            foreach (var list in trackRowLists)
                PlayTrackRowListEntrance(list);
        }
        if (IsTrackRowList(_currentRoute))
        {
            // Immediate realized-viewport refresh + one post-layout refresh;
            // no mouse-wheel nudge. First mount and cached returns both run.
            foreach (var list in trackRowLists) RefreshVisibleTrackRowArtworks(list);
            _ = _uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                foreach (var list in trackRowLists)
                {
                    if (RouteContentHost.Content is not DependencyObject currentRoot
                        || !FindDescendants<ListView>(currentRoot).Contains(list)) continue; // stale route no longer mounted
                    RefreshVisibleTrackRowArtworks(list);
                }
            });
        }
        if (_heroTransitionPending)
            RootGrid.UpdateLayout();
        foreach (var list in FindDescendants<ListView>(view))
        {
            if (list.Tag is NavigationState state)
                ScheduleCollectionGridLayout(list, state);
        }
        if (_activeDetailArtworkTarget is FrameworkElement destination)
            TryStartPendingDetailTransition(destination);
        if (_heroIsReverse && string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase) && _heroOpenedFromPopup)
        {
            // Reopen the popup first so its cards exist for return resolution.
            EnsurePlaylistsOverlayGrid();
            PlaylistsOverlayGrid.Visibility = Visibility.Visible;
            PlaylistsOverlayGrid.UpdateLayout();
            PlaylistsPopupHost.UpdateLayout();
        }
        TryStartReturnTransition(view);
        if (!canTabSlide) return; // preserve Hero/detail; restore clean library + navigation tab slide only

        UIElement transitionTarget = view; // no route-layer/detail target for ordinary tab switches
        ElementCompositionPreview.SetIsTranslationEnabled(transitionTarget, true);
        var visual = ElementCompositionPreview.GetElementVisual(transitionTarget);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Opacity");
        var initialTranslation = new Vector3(tabTransitionDirection * 24, 0, 0); // Â±24px horizontal slide
        visual.Properties.InsertVector3("Translation", initialTranslation);
        visual.Opacity = 0.25f; // subtle cross-fade; no blank/black flash
        _activeTabTransitionTarget = transitionTarget;

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
        var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Duration = TimeSpan.FromMilliseconds(170); // agile rapid-click Fluent 2 slide
        translation.InsertKeyFrame(0f, initialTranslation);
        translation.InsertKeyFrame(1f, Vector3.Zero, easing);
        visual.StartAnimation("Translation", translation);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(170);
        opacity.InsertKeyFrame(0f, 0.25f);
        opacity.InsertKeyFrame(1f, 1f, easing);
        visual.StartAnimation("Opacity", opacity);
    }

    /// <summary>Track list pages (All Songs â€º Tracks and the four track pages)
    /// rendered as a card grid instead of the row table.</summary>
    private static bool IsTrackGrid(NavigationState state) =>
        ((state.Page == "library" && (state.Tab == "songs" || state.Tab == "folders"))
         || state.Page is "favorites" or "recent" or "recent_add" or "most_played" or "folder_detail" or "folders")
        && state.TrackLayout == "grid";

    private static bool IsFlipGrid(NavigationState state) =>
        IsTrackGrid(state)
        || (state.Page == "library" && (state.Tab == "artists" || state.Tab == "albums" || state.Tab == "genres"));

    private static bool IsTrackRowList(NavigationState state)
    {
        bool trackPage = state.Page is "favorites" or "recent" or "recent_add" or "most_played";
        bool songList = (state.Page == "library" && state.Tab == "songs" && state.TrackLayout == "list")
            || (trackPage && state.TrackLayout != "grid");
        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool genreFolderGrid = (state.Page == "library" && (state.Tab is "genres" or "folders")) || state.Page == "folders";
        bool albumGrid = state.Page == "library" && state.Tab == "albums";
        bool artistAlbums = state.Page == "artist_detail" && state.DetailTab == "albums";
        bool cardGrid = songGrid || albumGrid || artistGrid || artistAlbums || genreFolderGrid;
        return !cardGrid && (songList
            || state.Page is "album_detail" or "artist_detail" or "favorites" or "recent" or "recent_add" or "most_played" or "folder_detail" or "genre_detail" or "playlist_detail");
    }

    private static string? GetListEntranceKey(NavigationState state) =>
        (IsTrackRowList(state) || string.Equals(state.Page, "playlists", StringComparison.OrdinalIgnoreCase)) ? RouteKey(state) : null;

    private static void ClearListThemeTransitions(ListView list)
    {
        list.ItemContainerTransitions?.Clear();
        list.Transitions?.Clear();
    }

    /// <summary>Subtle Fluent 2 Home entrance for shortcuts + playlists.
    /// Built-in Scale + Opacity only; no Translation and no Hero/collection changes.</summary>
    private async Task PlayHomeEntrance(FrameworkElement homeView)
    {
        var shortcuts = FindNamedDescendant<FrameworkElement>(homeView, "HomeShortcutsHost");
        var playlists = FindNamedDescendant<FrameworkElement>(homeView, "HomePlaylistsSection");
        var panels = new List<(FrameworkElement Element, int DelayMilliseconds)>();
        if (shortcuts is not null) panels.Add((shortcuts, 0));
        if (playlists is not null) panels.Add((playlists, 35));
        if (panels.Count == 0) return;

        homeView.Transitions.Clear();
        homeView.UpdateLayout();
        foreach (var (element, _) in panels)
        {
            StageHomePanel(element); // hidden before any visible frame; inside Populate + before reveal
            element.UpdateLayout();
        }

        var running = panels
            .Select(panel => PlayHomePanelEntrance(panel.Element, panel.DelayMilliseconds))
            .ToArray();
        await Task.WhenAll(running);
    }

    private static void StageHomePanel(FrameworkElement element)
    {
        try
        {
            element.Transitions.Clear(); // never let WinUI built-ins defer/duplicate Home entrance
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = new Vector3(0.985f, 0.985f, 1f);
            visual.Opacity = 0f;
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static Task RestoreHomeContent(FrameworkElement homeView)
    {
        foreach (string name in new[] { "HomeShortcutsHost", "HomePlaylistsSection" })
        {
            if (FindNamedDescendant<FrameworkElement>(homeView, name) is not { } element) continue;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return Task.CompletedTask;
    }

    private async Task PlayHomePanelEntrance(FrameworkElement element, int delayMilliseconds)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);

        void RestoreVisual()
        {
            try
            {
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        try
        {
            if (element.ActualWidth > 0 && element.ActualHeight > 0)
            {
                visual.CenterPoint = new Vector3(
                    (float)(element.ActualWidth * 0.5),
                    (float)(element.ActualHeight * 0.5),
                    0f);
            }

            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(250);

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.DelayTime = TimeSpan.FromMilliseconds(delayMilliseconds);
            scale.InsertKeyFrame(0f, new Vector3(0.985f, 0.985f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, easing);

            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.DelayTime = TimeSpan.FromMilliseconds(delayMilliseconds);
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, easing);

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                RestoreVisual();
                completion.TrySetResult(true);
            };
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();

            // Safe timeout; cancellation/completion always restores neutral state.
            if (await Task.WhenAny(completion.Task, Task.Delay(500 + delayMilliseconds)) != completion.Task)
                RestoreVisual();
        }
        catch (ArgumentException) { RestoreVisual(); }
        catch (InvalidOperationException) { RestoreVisual(); }
    }

    /// <summary>Symmetric reverse for non-Hero detail content: subtle scale-down +
    /// fade-out. Hero artwork is independently returned by _heroFloatingCard.</summary>
    private async Task PlayDetailContentExitAsync(FrameworkElement detailView)
    {
        var metadata = FindNamedDescendant<FrameworkElement>(detailView, "DetailHeroMetadataPanel");
        if (metadata is null || !metadata.IsLoaded) return;

        var visual = ElementCompositionPreview.GetElementVisual(metadata);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.CenterPoint = new Vector3(
            (float)(metadata.ActualWidth * 0.5),
            (float)(metadata.ActualHeight * 0.5),
            0f);
        visual.Scale = Vector3.One;
        visual.Opacity = 1f;

        void RestoreVisual()
        {
            try
            {
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
            }
            catch (ArgumentException) { /* element already unloaded; removed views need no reset */ }
            catch (InvalidOperationException) { /* element already unloaded; removed views need no reset */ }
        }

        try
        {
            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0.0f), new Vector2(1.0f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(120);

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.InsertKeyFrame(0f, Vector3.One);
            scale.InsertKeyFrame(1f, new Vector3(0.975f, 0.975f, 1f), easing);

            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.InsertKeyFrame(0f, 1f);
            opacity.InsertKeyFrame(1f, 0f, easing);

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => completion.TrySetResult(true); // Phase 1 ends at Opacity=0/Scale=.975
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();

            // Safe timeout: navigation can never hang if the element unloads early.
            if (await Task.WhenAny(completion.Task, Task.Delay(250)) != completion.Task)
                RestoreVisual();
        }
        catch (ArgumentException) { RestoreVisual(); }
        catch (InvalidOperationException) { RestoreVisual(); }
    }

    /// <summary>One unified entrance for all non-Hero content on every forward
    /// detail-page presentation. DetailHeroMetadataPanel contains header + content;
    /// hero artwork is a separate, untouched sibling. Hero bounds are never animated.</summary>
    private void PlayDetailContentEntrance(FrameworkElement detailView)
    {
        if (_playlistHeroEntered)
        {
            ResetPlaylistDetailVisuals(detailView);
            return;
        }
        var metadata = FindNamedDescendant<FrameworkElement>(detailView, "DetailHeroMetadataPanel");
        if (metadata is null) return;

        var visual = ElementCompositionPreview.GetElementVisual(metadata);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.Scale = new Vector3(0.975f, 0.975f, 1f);
        visual.Opacity = 0f;

        string detailPage = _currentRoute.Page;
        string originalKey = _currentRoute.Key ?? _currentRoute.Label ?? string.Empty;
        int originalId = _currentRoute.Id;

        void RestoreVisual()
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
        }

        bool CanStart()
        {
            string currentKey = _currentRoute.Key ?? _currentRoute.Label ?? string.Empty;
            return detailView.IsLoaded
                && metadata.IsLoaded
                && string.Equals(_currentRoute.Page, detailPage, StringComparison.OrdinalIgnoreCase)
                && string.Equals(currentKey, originalKey, StringComparison.OrdinalIgnoreCase)
                && _currentRoute.Id == originalId;
        }

        bool enqueued = _uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!CanStart())
            {
                RestoreVisual();
                return;
            }

            metadata.UpdateLayout();
            visual.CenterPoint = new Vector3(
                (float)(metadata.ActualWidth * 0.5),
                (float)(metadata.ActualHeight * 0.5),
                0f);

            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(280);

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.InsertKeyFrame(0f, new Vector3(0.975f, 0.975f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, easing);

            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, easing);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => RestoreVisual();
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();
        });
        if (!enqueued) RestoreVisual();
    }

    /// <summary>Non-hero (FullPlayer/menu) detail entrance: whole-view +28px
    /// drill-in with fade over 280ms, synchronized with the FullPlayer
    /// slide-down. Card-hero navigation never takes this path (flag is only
    /// set by FullPlayer menu actions). Artwork fades in over 180ms only
    /// when no decoded image is already applied. Completion/cancellation
    /// always restores neutral Translation/Opacity state.</summary>
    private void PlayFullPlayerDetailEntrance(FrameworkElement detailView)
    {
        int generation = ++_fullPlayerEntranceGeneration;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(detailView, true);
            var visual = ElementCompositionPreview.GetElementVisual(detailView);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.CenterPoint = new Vector3(
                (float)(detailView.ActualWidth * 0.5),
                (float)(detailView.ActualHeight * 0.5),
                0f);
            visual.Properties.InsertVector3("Translation", new Vector3(0f, 28f, 0f));
            visual.Opacity = 0f;

            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(280);

            var translation = compositor.CreateVector3KeyFrameAnimation();
            translation.Duration = duration;
            translation.InsertKeyFrame(0f, new Vector3(0f, 28f, 0f));
            translation.InsertKeyFrame(1f, Vector3.Zero, easing);

            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, easing);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                if (generation != _fullPlayerEntranceGeneration) return;
                visual.StopAnimation("Translation");
                visual.StopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Opacity = 1f;
            };
            visual.StartAnimation("Translation", translation);
            visual.StartAnimation("Opacity", opacity);
            batch.End();

            // Artwork fade-in, skipped when a decoded image is already applied.
            bool hasDecodedArtwork = _activeDetailArtworkTarget is Border
            {
                Background: Microsoft.UI.Xaml.Media.ImageBrush { ImageSource: Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 } }
            };
            if (_activeDetailArtworkTarget is FrameworkElement artwork && !hasDecodedArtwork)
            {
                var artworkVisual = ElementCompositionPreview.GetElementVisual(artwork);
                artworkVisual.StopAnimation("Opacity");
                artworkVisual.Opacity = 0f;
                var artworkFade = compositor.CreateScalarKeyFrameAnimation();
                artworkFade.Duration = TimeSpan.FromMilliseconds(180);
                artworkFade.InsertKeyFrame(0f, 0f);
                artworkFade.InsertKeyFrame(1f, 1f, easing);
                var artworkBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
                artworkBatch.Completed += (_, _) =>
                {
                    if (generation != _fullPlayerEntranceGeneration) return;
                    artworkVisual.StopAnimation("Opacity");
                    artworkVisual.Opacity = 1f;
                };
                artworkVisual.StartAnimation("Opacity", artworkFade);
                artworkBatch.End();
            }
        }
        catch (ArgumentException) { /* element unloaded; ResetDetailViewInteractionState restores */ }
        catch (InvalidOperationException) { /* element unloaded; ResetDetailViewInteractionState restores */ }
    }

    /// <summary>Whole-list scale + fade entrance for track tables whose containers
    /// may already have been realized by startup prewarming. No per-row transitions
    /// are added. State is staged immediately; the clock starts only after a
    /// Low-priority layout/frame commit, guarded against early navigation.</summary>
    private void PlayTrackRowListEntrance(ListView list)
    {
        var visual = ElementCompositionPreview.GetElementVisual(list);
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        visual.Scale = new Vector3(0.985f, 0.985f, 1f);
        visual.Opacity = 0f;

        bool routeBound = list.Tag is NavigationState;
        string? entranceKey = list.Tag is NavigationState listState
            ? GetListEntranceKey(listState)
            : null;

        void RestoreVisual()
        {
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
        }

        bool CanStart()
        {
            if (!list.IsLoaded) return false;
            if (!routeBound) return true; // standalone Queue/row list; caller controls dismissal
            string? incomingKey = GetListEntranceKey(_currentRoute);
            return entranceKey is not null
                && string.Equals(entranceKey, incomingKey, StringComparison.OrdinalIgnoreCase);
        }

        bool enqueued = _uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!CanStart())
            {
                RestoreVisual();
                return;
            }

            list.UpdateLayout(); // ensure cold route measuring has completed before the clock starts
            visual.CenterPoint = new Vector3(
                (float)(list.ActualWidth * 0.5),
                (float)Math.Min(list.ActualHeight * 0.25, 140.0),
                0f);

            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(240);

            var scale = compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = duration;
            scale.InsertKeyFrame(0f, new Vector3(0.985f, 0.985f, 1f));
            scale.InsertKeyFrame(1f, Vector3.One, easing);

            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, easing);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => RestoreVisual();
            visual.StartAnimation("Scale", scale);
            visual.StartAnimation("Opacity", opacity);
            batch.End();
        });
        if (!enqueued) RestoreVisual();
    }

    private void CancelArtworkLoads()
    {
        _artworkRouteCancellation?.Cancel();
        _artworkRouteCancellation?.Dispose();
        _artworkRouteCancellation = null;
    }

    private void CancelPendingTabArtworkLoads(DependencyObject? previousRoot)
    {
        CancelArtworkLoads(); // cancel shared per-route token; don't touch memory/disk/resolved artwork
        if (previousRoot is null) return;

        var lists = FindDescendants<ListView>(previousRoot).ToList();
        if (previousRoot is ListView rootList) lists.Insert(0, rootList);
        foreach (var list in lists)
        {
            foreach (var item in list.Items.OfType<ArtworkNavigationItem>())
            {
                if (!IsArtistItem(item)) // artists deliberately continue using permanent window-lifetime cached portraits
                    item.CancelLoad(); // cancel obsolete non-artist async work; stale completions are rejected
            }
        }

        var rows = FindDescendants<TrackTableRow>(previousRoot).ToList();
        if (previousRoot is TrackTableRow rootRow) rows.Insert(0, rootRow);
        foreach (var row in rows)
            row.CancelPendingArtwork(); // stop off-screen track thumbnail reads/decodes from departing route
    }

    private void PopulateHome(HomeNavigationData data)
    {
        var shortcuts = new[]
        {
            new HomeShortcut("All Songs", "songs", $"{data.Songs} tracks"),
            new HomeShortcut("Folders", "folders", $"{data.Folders} folders"),
            new HomeShortcut("Favorites", "favorites", $"{data.Favorites} favorites"),
            new HomeShortcut("Recent Play", "recent", $"{data.RecentPlay} tracks"),
            new HomeShortcut("Recent Add", "recent_add", $"{data.RecentAdd} tracks"),
            new HomeShortcut("Most Play", "most_played", $"{data.MostPlayed} tracks")
        };
        HomeShortcutsHost.Children.Clear();
        HomeShortcutsHost.ColumnDefinitions.Clear();
        HomeShortcutsHost.RowDefinitions.Clear();
        HomeShortcutsHost.MinWidth = 0;
        HomeShortcutsHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        for (int column = 0; column < 3; column++)
            HomeShortcutsHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        for (int row = 0; row < 2; row++)
            HomeShortcutsHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (int index = 0; index < shortcuts.Length; index++)
        {
            var shortcut = shortcuts[index];
            var icon = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(12),
                Background = GetBrush(shortcut.IconBrushKey),
                VerticalAlignment = VerticalAlignment.Center,
                Child = CreateHomeGeometryIcon(shortcut.IconData, 20)
            };
            var content = new Grid();
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            content.Children.Add(icon);
            var text = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            text.Margin = new Thickness(14, 0, 0, 0);
            text.Children.Add(new TextBlock { Text = shortcut.Title, FontSize = 14.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = GetBrush("PrimaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            text.Children.Add(new TextBlock { Text = shortcut.Count, FontSize = 12, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xB8, 0xC4, 0xD8)), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(text, 1);
            content.Children.Add(text);
            // Sibling layers: animated glass background behind static content.
            content.Margin = new Thickness(16, 12, 16, 12);
            var cardBackground = new Border
            {
                CornerRadius = new CornerRadius(16),
                Background = GetBrush("Home.GlassCardBackground"),
                BorderBrush = GetBrush("Home.GlassCardBorder"),
                BorderThickness = new Thickness(1),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var cardSurface = new Grid();
            cardSurface.Children.Add(cardBackground);
            cardSurface.Children.Add(content);
            var card = new Button
            {
                Style = (Style)Application.Current.Resources["HomeChromeFreeButtonStyle"],
                Tag = shortcut.Target,
                Content = cardSurface,
                Height = 84,
                Margin = new Thickness(0, 0, 0, index < 3 ? 12 : 0),
                Padding = new Thickness(0),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                MinWidth = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            card.Click += HomeShortcut_Click;
            card.PointerEntered += (_, _) => AnimateHomeCardScale(card, 1.03f);
            card.PointerExited += (_, _) => AnimateHomeCardScale(card, 1f);
            card.PointerPressed += (_, _) => AnimateHomeCardScale(card, 0.985f);
            card.PointerReleased += (_, _) => AnimateHomeCardScale(card, card.IsPointerOver ? 1.03f : 1f);
            Grid.SetColumn(card, index % 3);
            Grid.SetRow(card, index / 3);
            HomeShortcutsHost.Children.Add(card);
        }
        bool noMusic = data.Songs == 0;
        if (FindNamedDescendant<FrameworkElement>(ShellContent.Home, "NewPlaylistButton") is { } newPlaylistHeader)
            newPlaylistHeader.Visibility = data.Playlists.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        // Empty library: hide the PLAYLISTS header entirely and show the
        // "No music found" card in the playlists area (never above it).
        ShellContent.Home.EmptyLibraryState.Visibility = noMusic ? Visibility.Visible : Visibility.Collapsed;
        if (FindNamedDescendant<FrameworkElement>(ShellContent.Home, "HomePlaylistsHeader") is { } playlistsHeader)
            playlistsHeader.Visibility = noMusic ? Visibility.Collapsed : Visibility.Visible;
        HomePlaylistsHost.Items.Clear();
        if (noMusic)
        {
            ShellContent.Home.EmptyPlaylistsState.Visibility = Visibility.Collapsed;
            ShellContent.Home.PlaylistsScrollSurface.Visibility = Visibility.Collapsed;
        }
        else if (data.Playlists.Count == 0)
        {
            ShellContent.Home.EmptyPlaylistsState.Visibility = Visibility.Visible;
            ShellContent.Home.PlaylistsScrollSurface.Visibility = Visibility.Collapsed;
        }
        else
        {
            ShellContent.Home.EmptyPlaylistsState.Visibility = Visibility.Collapsed;
            ShellContent.Home.PlaylistsScrollSurface.Visibility = Visibility.Visible;
        }
        // The empty-state scroll surface only exists when an empty card does,
        // so it never intercepts input over the playlist list.
        ShellContent.Home.EmptyStatesScrollSurface.Visibility =
            noMusic || data.Playlists.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in data.Playlists)
        {
            var icon = new Border
            {
                Width = 42,
                Height = 42,
                CornerRadius = new CornerRadius(10),
                Background = GetBrush("Home.IconPlaylist"),
                VerticalAlignment = VerticalAlignment.Center,
                Child = CreateHomeGeometryIcon(HomeShortcut.PlaylistIconData, 18)
            };
            var layout = new Grid();
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            layout.Children.Add(icon);
            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 3, Margin = new Thickness(10, 0, 0, 0) };
            labels.Children.Add(new TextBlock { Text = item.Title, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = GetBrush("PrimaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis });
            labels.Children.Add(new TextBlock { Text = item.Subtitle, FontSize = 11.5, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xB0, 0xBC, 0xD0)), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(labels, 1);
            layout.Children.Add(labels);
            // Sibling layers: animated glass background behind static content.
            layout.Margin = new Thickness(12);
            var cardBackground = new Border
            {
                CornerRadius = new CornerRadius(16),
                Background = GetBrush("Home.GlassCardBackground"),
                BorderBrush = GetBrush("Home.GlassCardBorder"),
                BorderThickness = new Thickness(1),
                RenderTransformOrigin = new Point(0.5, 0.5)
            };
            var surface = new Grid();
            surface.Children.Add(cardBackground);
            surface.Children.Add(layout);
            var button = new Button
            {
                Style = (Style)Application.Current.Resources["HomeChromeFreeButtonStyle"],
                Content = surface,
                Tag = item,
                Width = 215,
                Height = 74,
                Margin = new Thickness(0, 0, 14, 14),
                Padding = new Thickness(0),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            button.Click += HomePlaylist_Click;
            button.PointerEntered += (_, _) => AnimateHomeCardScale(button, 1.03f);
            button.PointerExited += (_, _) => AnimateHomeCardScale(button, 1f);
            button.PointerPressed += (_, _) => AnimateHomeCardScale(button, 0.985f);
            button.PointerReleased += (_, _) => AnimateHomeCardScale(button, button.IsPointerOver ? 1.03f : 1f);
            AddPlaylistContextMenu(button, item);
            HomePlaylistsHost.Items.Add(button);
        }
        ShellContent.Home.UpdatePlaylistCardLayout();
        // The host is often measured before its shortcut children are added;
        // size them here as well as on later window-resize notifications.
        ShellContent.Home.UpdateShortcutLayout();
        StageHomePanel(HomeShortcutsHost); // pre-render concealed + micro-scaled
        if (FindNamedDescendant<FrameworkElement>(ShellContent.Home, "HomePlaylistsSection") is { } playlistsSection)
            StageHomePanel(playlistsSection);
    }

    private void HomePlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: LibraryNavigationItem item })
        {
            var route = new NavigationState("playlist_detail", Id: item.Id, Label: item.Title);
            var tile = FindHomePlaylistTile(item);
            _ = ExecutePlaylistForwardHeroAsync(tile, item, route, fromPopup: false, clickedElement: sender as DependencyObject);
        }
    }

    private FrameworkElement? FindHomePlaylistTileById(int playlistId)
    {
        var host = ShellContent.Home?.PlaylistsHost;
        if (host == null) return null;
        foreach (var button in host.Items.OfType<Button>())
        {
            if (button.Tag is LibraryNavigationItem tagged && tagged.Id == playlistId)
            {
                var tile = FindDescendantByPredicate(button, e => e is Border b && b.ActualWidth > 5 && Math.Abs(b.ActualWidth - b.ActualHeight) < 1 && b.Background == GetBrush("Home.IconPlaylist"));
                tile ??= ResolvePlaylistCardArtwork(button);
                if (tile != null) return tile;
            }
        }
        return null;
    }

    private FrameworkElement? FindHomePlaylistTile(LibraryNavigationItem item)
    {
        var host = ShellContent.Home?.PlaylistsHost;
        if (host == null) return null;
        object? containerObj = host.Items is IEnumerable<object> items
            ? host.ContainerFromIndex(host.Items.IndexOf(host.Items.Cast<object>().FirstOrDefault(x => x is Button b && ReferenceEquals(b.Tag, item))))
            : null;
        if (containerObj is FrameworkElement container)
        {
            var byName = FindDescendantByName(container, "CardArtworkHost") as FrameworkElement;
            if (byName != null) return byName;
            var byPredicate = FindDescendantByPredicate(container, e => e is Border b && b.ActualWidth > 5 && Math.Abs(b.ActualWidth - b.ActualHeight) < 1 && b.Background == GetBrush("Home.IconPlaylist"));
            return byPredicate ?? ResolvePlaylistCardArtwork(container);
        }
        return null;
    }

    private static FrameworkElement? FindDescendantByPredicate(DependencyObject root, Func<FrameworkElement, bool> predicate)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && predicate(fe)) return fe;
            var found = FindDescendantByPredicate(child, predicate);
            if (found != null) return found;
        }
        return null;
    }

    private sealed class PopupPlaylistCardState(FrameworkElement element, Border? surface, Brush? originalBackground, Brush? originalBorderBrush, Microsoft.UI.Composition.Visual visual)
    {
        public FrameworkElement Element { get; } = element;
        public Border? Surface { get; } = surface;
        public Brush? OriginalBackground { get; } = originalBackground;
        public Brush? OriginalBorderBrush { get; } = originalBorderBrush;
        public Microsoft.UI.Composition.Visual Visual { get; } = visual;
        public bool IsHovered { get; set; }
        public SolidColorBrush? BackgroundBrush { get; set; }
        public SolidColorBrush? BorderBrush { get; set; }
        public Storyboard? BackgroundAnimation { get; set; }
        public Storyboard? BorderAnimation { get; set; }
    }

    private void AttachPopupPlaylistCardHover(ListViewItem card)
    {
        if (_popupCardHoverStates.ContainsKey(card)) return;
        var visual = ElementCompositionPreview.GetElementVisual(card);
        Border? surface = null;
        foreach (var candidate in FindDescendants<Border>(card))
        {
            if (surface == null || candidate.CornerRadius.TopLeft > surface.CornerRadius.TopLeft)
                surface = candidate;
        }
        var state = new PopupPlaylistCardState(card, surface, surface?.Background, surface?.BorderBrush, visual);
        _popupCardHoverStates.Add(card, state);
        card.PointerEntered += (_, _) =>
        {
            state.IsHovered = true;
            Canvas.SetZIndex(card, 10);
            AnimatePopupCardScale(state, 1.03f);
            AnimatePopupCardGlow(state, hovered: true);
        };
        card.PointerExited += (_, _) =>
        {
            state.IsHovered = false;
            Canvas.SetZIndex(card, 0);
            AnimatePopupCardScale(state, 1f);
            AnimatePopupCardGlow(state, hovered: false);
        };
        card.PointerPressed += (_, _) =>
        {
            Canvas.SetZIndex(card, 10);
            AnimatePopupCardScale(state, 0.985f);
        };
        card.PointerReleased += (_, _) => AnimatePopupCardScale(state, state.IsHovered ? 1.03f : 1f);
        card.PointerCanceled += (_, _) => AnimatePopupCardScale(state, state.IsHovered ? 1.03f : 1f);
    }

    private void AnimatePopupCardScale(PopupPlaylistCardState state, float scale)
        => StartUnifiedScale(state.Element, scale, TimeSpan.FromMilliseconds(200));

    private static void AnimatePopupCardGlow(PopupPlaylistCardState state, bool hovered)
    {
        if (state.Surface is null) return;
        AnimatePopupCardBrush(state.Surface, state, isBackground: true, hovered);
        AnimatePopupCardBrush(state.Surface, state, isBackground: false, hovered);
    }

    private static void AnimatePopupCardBrush(Border surface, PopupPlaylistCardState state, bool isBackground, bool hovered)
    {
        var originalBrush = isBackground ? state.OriginalBackground : state.OriginalBorderBrush;
        var brush = isBackground ? state.BackgroundBrush : state.BorderBrush;
        var previousAnimation = isBackground ? state.BackgroundAnimation : state.BorderAnimation;
        previousAnimation?.Stop();

        if (brush is null)
        {
            var fallback = isBackground
                ? Windows.UI.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
            var startColor = originalBrush is SolidColorBrush originalSolid ? originalSolid.Color : fallback;
            brush = new SolidColorBrush(startColor);
            if (isBackground)
            {
                state.BackgroundBrush = brush;
                surface.Background = brush;
            }
            else
            {
                state.BorderBrush = brush;
                surface.BorderBrush = brush;
            }
        }

        var target = hovered
            ? Windows.UI.Color.FromArgb(isBackground ? (byte)0x2A : (byte)0x66, 0xFF, 0xFF, 0xFF)
            : originalBrush is SolidColorBrush solid
                ? solid.Color
                : Windows.UI.Color.FromArgb(0, 0xFF, 0xFF, 0xFF);
        var storyboard = new Storyboard();
        var animation = new ColorAnimation
        {
            From = brush.Color,
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, brush);
        Storyboard.SetTargetProperty(animation, "Color");
        storyboard.Children.Add(animation);

        if (isBackground)
            state.BackgroundAnimation = storyboard;
        else
            state.BorderAnimation = storyboard;

        storyboard.Completed += (_, _) =>
        {
            if (hovered || state.IsHovered) return;
            if (isBackground && ReferenceEquals(state.BackgroundAnimation, storyboard))
            {
                surface.Background = state.OriginalBackground;
                state.BackgroundBrush = null;
                state.BackgroundAnimation = null;
            }
            else if (!isBackground && ReferenceEquals(state.BorderAnimation, storyboard))
            {
                surface.BorderBrush = state.OriginalBorderBrush;
                state.BorderBrush = null;
                state.BorderAnimation = null;
            }
        };
        storyboard.Begin();
    }

    private async Task ShowPlaylistsPopupAsync()
    {
        EnsurePlaylistsOverlayGrid();
        PlaylistsOverlayGrid.Visibility = Visibility.Visible;
        if (!_playlistsPopupBuilt)
        {
            var list = new ListView
            {
                SelectionMode = ListViewSelectionMode.None,
                IsItemClickEnabled = true,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0),
                ItemTemplate = (DataTemplate)RootGrid.Resources["PlaylistPopupCardTemplate"],
                ItemsPanel = (ItemsPanelTemplate)RootGrid.Resources["PlaylistPopupItemsPanel"]
            };
            var popupContainerStyle = new Style(typeof(ListViewItem)) { BasedOn = (Style)RootGrid.Resources["MinimalCardContainerStyle"] };
            popupContainerStyle.Setters.Add(new Setter(ListViewItem.WidthProperty, 215.0));
            popupContainerStyle.Setters.Add(new Setter(ListViewItem.MinWidthProperty, 0.0));
            popupContainerStyle.Setters.Add(new Setter(ListViewItem.MarginProperty, new Thickness(4)));
            list.ItemContainerStyle = popupContainerStyle;
            list.ContainerContentChanging += (_, args) =>
            {
                if (!args.InRecycleQueue && args.ItemContainer is ListViewItem itemContainer)
                    AttachPopupPlaylistCardHover(itemContainer);
            };
            list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
            list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
            list.ShowsScrollingPlaceholders = false;
            list.IsDoubleTapEnabled = false;
            list.ItemContainerTransitions = new TransitionCollection();
            list.ItemClick += PlaylistsPopupItemClick;
            _playlistsPopupList = list;
            PlaylistsPopupHost.Content = list;
            AddPlaylistContextMenu(list);
            _playlistsPopupBuilt = true;
        }
        await RefreshPlaylistsPopupItemsAsync();
    }

    // Live-refresh the popup collection after create/rename/delete so the
    // change appears immediately inside the still-open PlaylistsOverlayGrid
    // (no close/reopen needed). No-op until the popup has been built once.
    private async Task RefreshPlaylistsPopupItemsAsync()
    {
        if (_playlistsPopupList == null) return;
        try
        {
            var data = await _navigation.LoadAsync(new NavigationState("playlists"), CancellationToken.None);
            _playlistsPopupList.ItemsSource = data.Items.Select(x => new ArtworkNavigationItem(x, null)).ToList();
            bool empty = data.Items.Count == 0;
            // The Create First Playlist card replaces the empty list, and the
            // header's + New Playlist is hidden while there is nothing yet.
            PlaylistsPopupNewPlaylistButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            PlaylistsPopupEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            PlaylistsPopupHost.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }
        catch { }
    }

    private void HidePlaylistsPopup()
    {
        PlaylistsOverlayGrid.Visibility = Visibility.Collapsed;
        RestoreRouteSidebarSelection();
    }

    private void PlaylistsBackdrop_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => HidePlaylistsPopup();

    private void PlaylistsPanel_Tapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e) => e.Handled = true;

    private void PlaylistsClose_Click(object sender, RoutedEventArgs e) => HidePlaylistsPopup();

    private void PlaylistsPopupItemClick(object sender, ItemClickEventArgs e)
    {
        NavigationItem_Click(sender, e);
    }

    // Lightweight detail->detail switch (different playlist via popup): no
    // hero flight; 200ms fade + 14px micro-slide on the metadata panel.
    private void PlayPlaylistDetailSwitchEntrance(FrameworkElement detailView)
    {
        var panel = FindNamedDescendant<FrameworkElement>(detailView, "DetailHeroMetadataPanel");
        if (panel == null) return;
        int generation = ++_fullPlayerEntranceGeneration;
        int transitionGeneration = ++_transitionGen;
        try
        {
            // Supersede any in-flight panel-enter/exit Storyboard so its
            // element Opacity/RenderTransform can't fight (or multiply-hide)
            // this switch entrance, then neutralize the render transform.
            try { _activePageTransition?.Stop(); } catch { }
            _activePageTransition = null;
            if (panel.RenderTransform is CompositeTransform existingTransform) existingTransform.TranslateX = 0;
            panel.Opacity = 1;
            ElementCompositionPreview.SetIsTranslationEnabled(panel, true);
            var visual = ElementCompositionPreview.GetElementVisual(panel);
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", new Vector3(14f, 0f, 0f));
            visual.Opacity = 0f;
            if (_activeDetailArtworkTarget is FrameworkElement artwork)
            {
                var artworkVisual = ElementCompositionPreview.GetElementVisual(artwork);
                artworkVisual.StopAnimation("Opacity");
                artworkVisual.Opacity = 1f;
                artwork.Visibility = Visibility.Visible;
                artwork.Opacity = 1;
            }
            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(200);
            var translation = compositor.CreateVector3KeyFrameAnimation();
            translation.Duration = duration;
            translation.InsertKeyFrame(0f, new Vector3(14f, 0f, 0f));
            translation.InsertKeyFrame(1f, Vector3.Zero, easing);
            var opacity = compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = duration;
            opacity.InsertKeyFrame(0f, 0f);
            opacity.InsertKeyFrame(1f, 1f, easing);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                if (generation != _fullPlayerEntranceGeneration || transitionGeneration != _transitionGen) return;
                visual.StopAnimation("Translation");
                visual.StopAnimation("Opacity");
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                visual.Opacity = 1f;
            };
            visual.StartAnimation("Translation", translation);
            visual.StartAnimation("Opacity", opacity);
            batch.End();
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }

    private static UIElement CreateHomeGeometryIcon(string data, double size)
        => (UIElement)XamlReader.Load($"<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"{data}\" Fill=\"#FFFFFFFF\" Stretch=\"Uniform\" Width=\"{size}\" Height=\"{size}\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" />");

    private UIElement BuildSettingsPage()
    {
        var root = new Grid { MaxWidth = 1100, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(24, 0, 24, 0) };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var navigation = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        var search = new TextBox { Height = 36, PlaceholderText = "Search settings", Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x1E, 255, 255, 255)), BorderThickness = new Thickness(0), Foreground = GetBrush("PrimaryTextBrush"), Margin = new Thickness(0, 0, 0, 8) };
        navigation.Children.Add(search);
        var content = new StackPanel { Spacing = 0 };
        Grid.SetColumn(content, 1);
        root.Children.Add(navigation);
        root.Children.Add(content);

        string selectedSection = "All";
        string filterText = string.Empty;
        var sectionButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
        void Render()
        {
            foreach (var pair in sectionButtons)
            {
                bool selected = pair.Key == selectedSection;
                pair.Value.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(selected ? Windows.UI.Color.FromArgb(0x22, 255, 255, 255) : Colors.Transparent);
                pair.Value.Foreground = GetBrush(selected ? "PrimaryTextBrush" : "SecondaryTextBrush");
            }
            content.Children.Clear();
            bool Includes(string section, string title, IEnumerable<string> labels)
            {
                if (selectedSection != "All" && !string.Equals(selectedSection, section, StringComparison.OrdinalIgnoreCase)) return false;
                if (string.IsNullOrWhiteSpace(filterText)) return true;
                return title.Contains(filterText, StringComparison.OrdinalIgnoreCase) || labels.Any(x => x.Contains(filterText, StringComparison.OrdinalIgnoreCase));
            }
            void AddCard(string heading, string section, params (string Label, bool Value, Action<bool> Set)[] rows)
            {
                if (!Includes(section, heading, rows.Select(x => x.Label))) return;
                var body = new StackPanel();
                body.Children.Add(new TextBlock { Text = heading.ToUpperInvariant(), Foreground = GetBrush("AccentBrush"), FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontSize = 14, Margin = new Thickness(0, 0, 0, 12) });
                foreach (var row in rows)
                {
                    var line = new Grid { Margin = new Thickness(0, 6, 0, 6) };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.Children.Add(new TextBlock { Text = row.Label, Foreground = GetBrush("PrimaryTextBrush"), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) });
                    var toggle = new ToggleSwitch { IsOn = row.Value, OnContent = string.Empty, OffContent = string.Empty, MinWidth = 48, VerticalAlignment = VerticalAlignment.Center };
                    toggle.Toggled += (_, _) => row.Set(toggle.IsOn);
                    Grid.SetColumn(toggle, 1);
                    line.Children.Add(toggle);
                    body.Children.Add(line);
                }
                content.Children.Add(new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x26, 255, 255, 255)), CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 16), Child = body });
            }

            AddCard("Playback", "Playback",
                ("Equalizer", _shell.Equalizer.EqEnabled, value => _shell.Equalizer.EqEnabled = value),
                ("Bass Boost", _shell.Equalizer.BassBoostEnabled, value => _shell.Equalizer.BassBoostEnabled = value),
                ("Virtualizer", _shell.Equalizer.VirtualizerEnabled, value => _shell.Equalizer.VirtualizerEnabled = value),
                ("Volume Fade In / Fade Out", _settingsService.VolumeFade, value => _settingsService.VolumeFade = value),
                ("Gapless Playback", _settingsService.GaplessPlayback, value => _settingsService.GaplessPlayback = value));
            AddCard("Library", "Library",
                ("Show Hidden Folders", _settingsService.ShowHiddenFolders, value => _settingsService.ShowHiddenFolders = value),
                ("Ignore Short Tracks", _settingsService.IgnoreShortTracks, value => _settingsService.IgnoreShortTracks = value));
            AddCard("Lyrics", "Lyrics", ("Show Lyrics Panel", _settingsService.ShowLyrics, value => _settingsService.ShowLyrics = value));
            if (Includes("About", "About", Array.Empty<string>()))
            {
                var about = new StackPanel();
                about.Children.Add(new TextBlock { Text = "ABOUT", Foreground = GetBrush("AccentBrush"), FontWeight = Microsoft.UI.Text.FontWeights.Bold, FontSize = 14, Margin = new Thickness(0, 0, 0, 12) });
                about.Children.Add(new TextBlock { Text = "NOVA", Foreground = GetBrush("PrimaryTextBrush"), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 0) });
                about.Children.Add(new TextBlock { Text = $"Version {typeof(App).Assembly.GetName().Version}", Foreground = GetBrush("SecondaryTextBrush"), Margin = new Thickness(0, 2, 0, 0) });
                content.Children.Add(new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x26, 255, 255, 255)), CornerRadius = new CornerRadius(12), Padding = new Thickness(16), Margin = new Thickness(0, 0, 0, 16), Child = about });
            }
        }

        foreach (string section in new[] { "All", "Playback", "Library", "Lyrics", "About" })
        {
            var button = new Button { Content = section, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 0, 0, 4), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Style = (Style)Application.Current.Resources["WpfIconButtonStyle"] };
            button.Click += (_, _) => { selectedSection = section; Render(); };
            sectionButtons[section] = button;
            navigation.Children.Add(button);
        }
        search.TextChanged += (_, _) => { filterText = search.Text.Trim(); Render(); };
        Render();
        return root;
    }

    private UIElement BuildSleepTimerPage()
    {
        var root = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(0) };
        var content = new StackPanel { Margin = new Thickness(24, 16, 24, 16), HorizontalAlignment = HorizontalAlignment.Stretch };
        var cardBorderBrush = new Microsoft.UI.Xaml.Media.LinearGradientBrush
        {
            StartPoint = new Windows.Foundation.Point(0, 0),
            EndPoint = new Windows.Foundation.Point(0, 1),
            GradientStops =
            {
                new Microsoft.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(0x33, 255, 255, 255), Offset = 0 },
                new Microsoft.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(0x0D, 255, 255, 255), Offset = 1 }
            }
        };
        var presets = new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 46, 51, 62)), CornerRadius = new CornerRadius(14), Padding = new Thickness(0, 8, 0, 8), BorderBrush = cardBorderBrush, BorderThickness = new Thickness(1) };
        var rows = new StackPanel();
        presets.Child = rows;
        content.Children.Add(presets);
        var indicators = new Dictionary<int, (Border Ring, Microsoft.UI.Xaml.Shapes.Ellipse Dot)>();
        void AddPreset(string label, int minutes)
        {
            var button = new Button { Height = 48, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(16, 0, 16, 0), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(0), Style = (Style)Application.Current.Resources["WpfIconButtonStyle"] };
            var line = new Grid();
            line.Children.Add(new TextBlock { Text = label, Foreground = GetBrush("PrimaryTextBrush"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 0, 0) });
            var ring = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1.5), BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x4D, 255, 255, 255)), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 22, 0) };
            var dot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 12, Height = 12, Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 59, 130, 246)), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            ring.Child = dot;
            line.Children.Add(ring);
            button.Content = line;
            button.Click += (_, _) => _shell.Settings.SetSleepTimerCommand.Execute(minutes.ToString(System.Globalization.CultureInfo.InvariantCulture));
            button.PointerEntered += (_, _) => button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255));
            button.PointerExited += (_, _) => button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
            indicators[minutes] = (ring, dot);
            rows.Children.Add(button);
            if (minutes != 90) rows.Children.Add(new Border { Height = 1, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x0F, 255, 255, 255)), Margin = new Thickness(22, 0, 22, 0), Opacity = .7 });
        }
        AddPreset("Close sleep mode", 0);
        foreach (int minutes in new[] { 10, 20, 30, 60, 90 }) AddPreset($"{minutes} mins", minutes);

        var manual = new Grid { Height = 48, Padding = new Thickness(16, 0, 16, 0) };
        manual.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        manual.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        manual.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        manual.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        manual.Children.Add(new TextBlock { Text = "Manual input", Foreground = GetBrush("PrimaryTextBrush"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(22, 0, 12, 0) });
        var minutesInput = new TextBox { Width = 48, MinWidth = 0, Height = 28, MinHeight = 0, MaxLength = 3, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), Foreground = GetBrush("PrimaryTextBrush"), BorderThickness = new Thickness(0, 0, 0, 1.5), CornerRadius = new CornerRadius(0), FontSize = 14, Padding = new Thickness(0, 0, 0, 2), Margin = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center, Text = _shell.Settings.SleepTimerManualMinutes.ToString() };
        // Single underline only: the TextBox's own bottom border (driven by
        // the TextControl border resources below) is the one visible line â€”
        // no wrapper Border, no double blue/black lines, no rounded chrome.
        minutesInput.Resources["TextControlBackground"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
        minutesInput.Resources["TextControlBackgroundPointerOver"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
        minutesInput.Resources["TextControlBackgroundFocused"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
        minutesInput.Resources["TextControlBorderThickness"] = new Thickness(0, 0, 0, 1.5);
        minutesInput.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0, 0, 0, 1.5);
        minutesInput.Resources["TextControlBorderBrush"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 255, 255, 255));
        minutesInput.Resources["TextControlBorderBrushPointerOver"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x66, 255, 255, 255));
        minutesInput.Resources["TextControlBorderBrushFocused"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 59, 130, 246));
        minutesInput.TextChanged += (_, _) => { if (int.TryParse(minutesInput.Text, out int minutes)) _shell.Settings.SleepTimerManualMinutes = Math.Clamp(minutes, 1, 999); };
        minutesInput.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) _shell.Settings.SetSleepTimerCommand.Execute("manual"); };
        minutesInput.LostFocus += (_, _) => { if (int.TryParse(minutesInput.Text, out int minutes) && minutes >= 1 && minutes <= 999) { _shell.Settings.SleepTimerManualMinutes = minutes; _shell.Settings.SetSleepTimerCommand.Execute("manual"); } };
        Grid.SetColumn(minutesInput, 1); manual.Children.Add(minutesInput);
        manual.Tapped += (_, args) =>
        {
            for (var src = args.OriginalSource as DependencyObject; src != null && !ReferenceEquals(src, manual); src = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(src))
            {
                if (src is TextBox || src is Button) return;
            }
            _shell.Settings.SetSleepTimerCommand.Execute("manual");
            minutesInput.Focus(FocusState.Programmatic);
        };
        manual.PointerEntered += (_, _) => manual.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255));
        manual.PointerExited += (_, _) => manual.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
        var minsLabel = new TextBlock { Text = "mins", Foreground = GetBrush("PrimaryTextBrush"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(minsLabel, 2); manual.Children.Add(minsLabel);
        var manualRing = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1.5), BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x4D, 255, 255, 255)), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 22, 0) };
        var manualDot = new Microsoft.UI.Xaml.Shapes.Ellipse { Width = 12, Height = 12, Fill = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 59, 130, 246)), Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        manualRing.Child = manualDot;
        Grid.SetColumn(manualRing, 3); manual.Children.Add(manualRing);
        rows.Children.Add(new Border { Height = 1, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x0F, 255, 255, 255)), Margin = new Thickness(22, 0, 22, 0), Opacity = .7 });
        rows.Children.Add(manual);

        var behavior = new StackPanel { Spacing = 8 };
        var afterCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, MinWidth = 156 };
        afterCombo.Items.Add("Pause Playback");
        afterCombo.Items.Add("Exit Player");
        afterCombo.SelectedItem = string.Equals(_shell.Settings.SleepTimerAfterAction, "Exit", StringComparison.OrdinalIgnoreCase) ? "Exit Player" : "Pause Playback";
        afterCombo.SelectionChanged += (_, _) => _shell.Settings.SleepTimerAfterAction = string.Equals(afterCombo.SelectedItem as string, "Exit Player", StringComparison.Ordinal) ? "Exit" : "Pause";
        behavior.Children.Add(new Grid { Height = 36, Children = { new TextBlock { Text = "After the sleep timer end", Foreground = GetBrush("PrimaryTextBrush"), FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center }, afterCombo } });
        behavior.Children.Add(new Border { Height = 1, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x0F, 255, 255, 255)), Margin = new Thickness(0, 6, 0, 4), Opacity = .7 });
        var playToEnd = new ToggleSwitch { IsOn = _shell.Settings.SleepTimerPlayToEnd, OnContent = string.Empty, OffContent = string.Empty, MinWidth = 48, VerticalAlignment = VerticalAlignment.Center };
        playToEnd.Toggled += (_, _) => _shell.Settings.SleepTimerPlayToEnd = playToEnd.IsOn;
        behavior.Children.Add(new Grid { Height = 42, Children = { new TextBlock { Text = "Play to the end regardless of timer", Foreground = GetBrush("PrimaryTextBrush"), FontSize = 13.5, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 64, 0) }, new Border { Width = 48, Child = playToEnd, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center } } });
        content.Children.Add(new Border { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 46, 51, 62)), CornerRadius = new CornerRadius(14), Padding = new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 18, 0, 0), BorderBrush = cardBorderBrush, BorderThickness = new Thickness(1), Child = behavior });
        var status = new TextBlock { Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 126, 200, 227)), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 16, 0, 0) };
        status.SetBinding(TextBlock.TextProperty, new Microsoft.UI.Xaml.Data.Binding { Source = _shell.Settings, Path = new PropertyPath(nameof(SettingsViewModel.SleepTimerStatus)) });
        content.Children.Add(status);
        void UpdatePresetSelection(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is not (nameof(SettingsViewModel.SleepTimerPresetMinutes) or nameof(SettingsViewModel.SleepTimerSelectedMinutes) or nameof(SettingsViewModel.IsManualSleepTimerActive) or nameof(SettingsViewModel.SleepTimerRemainingText))) return;
            foreach (var pair in indicators)
            {
                bool selected = pair.Key == _shell.Settings.SleepTimerPresetMinutes;
                pair.Value.Ring.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(selected ? Windows.UI.Color.FromArgb(255, 59, 130, 246) : Windows.UI.Color.FromArgb(0x4D, 255, 255, 255));
                pair.Value.Dot.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            }
            minutesInput.Resources["TextControlBorderBrush"] = new Microsoft.UI.Xaml.Media.SolidColorBrush(_shell.Settings.IsManualSleepTimerActive
                ? Windows.UI.Color.FromArgb(255, 59, 130, 246)
                : Windows.UI.Color.FromArgb(0x66, 255, 255, 255));
            manualRing.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(_shell.Settings.IsManualSleepTimerActive
                ? Windows.UI.Color.FromArgb(255, 59, 130, 246)
                : Windows.UI.Color.FromArgb(0x4D, 255, 255, 255));
            manualDot.Visibility = _shell.Settings.IsManualSleepTimerActive ? Visibility.Visible : Visibility.Collapsed;
        }
        _shell.Settings.PropertyChanged += UpdatePresetSelection;
        UpdatePresetSelection(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SettingsViewModel.SleepTimerPresetMinutes)));
        root.Content = content;
        return root;
    }

    private UIElement BuildHiddenFilesPage()
    {
        var tracks = _navigation.Database.GetHiddenTracks()
            .OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Padding = new Thickness(24, 14, 24, 24) };
        var content = new StackPanel();
        scroll.Content = content;

        if (tracks.Count > 0)
        {
            var unhideAll = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 4, 8),
                Height = 32,
                Padding = new Thickness(14, 6, 14, 6),
                CornerRadius = new CornerRadius(8),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255)),
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x28, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new TextBlock { Text = "Unhide All", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = GetBrush("PrimaryTextBrush"), VerticalAlignment = VerticalAlignment.Center }
            };
            unhideAll.Click += async (_, _) =>
            {
                await _shell.Library.UnhideAllTracksAsync();
                await RefreshVisibleLibraryAsync();
                await RenderRouteAsync(_currentRoute, pushHistory: false);
            };
            content.Children.Add(unhideAll);
        }

        foreach (var track in tracks)
        {
            var capturedTrack = track;
            var row = new Border { Height = 64, Margin = new Thickness(0, 1, 0, 1), Padding = new Thickness(12, 8, 12, 8), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x0A, 255, 255, 255)), CornerRadius = new CornerRadius(0) };
            row.PointerEntered += (_, _) => row.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255));
            row.PointerExited += (_, _) => row.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x0A, 255, 255, 255));
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var artHost = new Grid { Width = 48, Height = 48, CornerRadius = new CornerRadius(6), Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center };
            var artImage = new Image { Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            artHost.Children.Add(artImage);
            grid.Children.Add(artHost);
            _ = LoadHiddenRowArtworkAsync(artImage, capturedTrack);
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };
            texts.Children.Add(new TextBlock { Text = capturedTrack.Title, Foreground = GetBrush("PrimaryTextBrush"), FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis });
            texts.Children.Add(new TextBlock { Text = capturedTrack.Artist, Foreground = GetBrush("SecondaryTextBrush"), FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis });
            texts.Children.Add(new TextBlock { Text = string.IsNullOrWhiteSpace(capturedTrack.Album) ? "Unknown Album" : capturedTrack.Album, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 138, 147, 165)), FontSize = 11, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
            Grid.SetColumn(texts, 1);
            grid.Children.Add(texts);
            var restore = new Button
            {
                Height = 32,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(14, 6, 14, 6),
                CornerRadius = new CornerRadius(8),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255)),
                BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x28, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Content = new TextBlock { Text = "Restore", FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 124, 196, 255)), VerticalAlignment = VerticalAlignment.Center }
            };
            restore.Click += async (_, _) =>
            {
                await _shell.Library.UnhideTrackAsync(capturedTrack);
                await RefreshVisibleLibraryAsync();
                await RenderRouteAsync(_currentRoute, pushHistory: false);
            };
            Grid.SetColumn(restore, 2);
            grid.Children.Add(restore);
            row.Child = grid;
            content.Children.Add(row);
        }

        // Empty state is the static HiddenFilesEmptyOverlay in MainWindow.xaml.

        return scroll;
    }

    private async Task LoadHiddenRowArtworkAsync(Image image, MusicTrack track)
    {
        try
        {
            var source = await _images.GetAlbumArtAsync(track, track.FilePath, ImageQuality.Thumbnail, ImagePriority.Visible, decodePixelWidth: 96);
            if (source != null && image.IsLoaded)
                image.Source = source;
        }
        catch { }
    }

    // ---- Unified toast stack (Sleep Timer is a normal queue item) ----
    // Each toast is a transparent clipping slot wrapper (Border) around ONE
    // solid card (Border): entrance/exit translate+fade animate the whole
    // card as a single unit, never just its inner content (which left an
    // empty shell behind). Exit (strictly sequential): Phase 1 the solid
    // card slides/fades right (+48, 150ms EaseIn, slot height untouched);
    // Phase 2 only if a toast sits above â€” the empty slot height collapses
    // (200ms EaseOut, dependent animation) so toasts above glide down; the
    // VM removes the item only from the final exit Storyboard.Completed.
    private sealed class ToastPillState
    {
        public required ToastItem Item;
        public required Border Wrapper;
        public required Border Pill;
        public required FontIcon InfoIcon;
        public required ProgressRing Ring;
        public required TextBlock MessageText;
        public required Button ActionButton;
        public System.ComponentModel.PropertyChangedEventHandler? Handler;
        public bool ExitStarted;
        public bool CompleteCalled;
        public Microsoft.UI.Xaml.Media.Animation.Storyboard? ExitStoryboard;
        public Microsoft.UI.Xaml.Media.Animation.Storyboard? CollapseStoryboard;
        public Microsoft.UI.Dispatching.DispatcherQueueTimer? FallbackTimer;
    }

    private readonly Dictionary<ToastItem, ToastPillState> _toastPills = new();

    private static void SlideToastIn(UIElement element)
    {
        if (element.RenderTransform is not TranslateTransform transform) return;
        transform.X = 48;
        element.Opacity = 0;
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 48,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, transform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "X");
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, element);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Begin();
    }

    private static Microsoft.UI.Xaml.Media.Animation.Storyboard? SlideToastOut(UIElement element, Action onCompleted)
    {
        if (element.RenderTransform is not TranslateTransform transform)
        {
            onCompleted();
            return null;
        }
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = transform.X,
            To = 48,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseIn }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, transform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "X");
        var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            From = element.Opacity,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseIn }
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, element);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(slide);
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) => onCompleted();
        storyboard.Begin();
        return storyboard;
    }

    // Every toast (Sleep Timer included) is a normal ToastItem in the VM's
    // collection; pills mirror collection order (newest at index 0 = top of
    // the bottom-aligned stack, oldest calm at the bottom). Dismissal is
    // two-phase sequential: IsDismissing plays the 150ms whole-card slide-out
    // first, then (only if a toast sits above) the 200ms empty-slot height
    // collapse here, and only then does the VM remove the item.
    private void ShellToasts_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        var added = e.NewItems?.OfType<ToastItem>().ToList();
        var removed = e.OldItems?.OfType<ToastItem>().ToList();
        bool isReset = e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset;
        int startIndex = e.NewStartingIndex;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => ProcessToastCollectionChange(added, removed, isReset, startIndex));
            return;
        }
        ProcessToastCollectionChange(added, removed, isReset, startIndex);
    }

    private void ProcessToastCollectionChange(List<ToastItem>? added, List<ToastItem>? removed, bool isReset = false, int startIndex = -1)
    {
        if (isReset)
        {
            foreach (var item in _toastPills.Keys.ToList()) DismissToastPill(item);
        }
        if (removed is not null)
        {
            foreach (var item in removed) DismissToastPill(item);
        }
        if (added is not null)
        {
            for (int i = 0; i < added.Count; i++)
                ShowToastPill(added[i], startIndex >= 0 ? startIndex + i : -1);
        }
    }

    private void ShowToastPill(ToastItem item, int index = -1)
    {
        if (_toastPills.ContainsKey(item)) return;

        var infoIcon = new FontIcon
        {
            Glyph = "\uE946",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 16,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 208, 215, 229)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0)
        };
        var ring = new ProgressRing
        {
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0)
        };
        var iconHost = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0) };
        iconHost.Children.Add(infoIcon);
        iconHost.Children.Add(ring);

        var messageText = new TextBlock
        {
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.White),
            FontSize = 13.5,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var capturedItem = item;
        var actionButton = new Button
        {
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        StyleToastActionButton(actionButton);
        actionButton.Click += (_, _) =>
        {
            if (capturedItem.IsSleepTimer)
            {
                _shell.Settings.CancelSleepTimerCommand.Execute(null);
                return;
            }
            if (string.Equals(capturedItem.ActionText, "Hidden files", StringComparison.Ordinal))
                _ = NavigateAsync(new NavigationState("hidden_files"));
            _shell.DismissToast(capturedItem);
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(iconHost);
        Grid.SetColumn(messageText, 1);
        grid.Children.Add(messageText);
        Grid.SetColumn(actionButton, 2);
        grid.Children.Add(actionButton);

        var pill = new Border
        {
            // Hug its own text width (no MinWidth/stretch to the widest toast).
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xE6, 0x1C, 0x22, 0x2E)),
            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x28, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 0, 14, 0),
            MaxWidth = 420,
            MinHeight = 44,
            Child = grid
        };
        pill.Shadow = new ThemeShadow();
        pill.RenderTransform = new TranslateTransform { X = 48 };

        // Transparent slot wrapper: Phase 2 collapses only this empty slot.
        // WinUI Border has no ClipToBounds property (WPF-only); it arranges
        // its child strictly inside its own bounds, and by Phase 2 the pill
        // has already slid out and faded to Opacity 0, so the collapsing
        // slot only ever shrinks empty space.
        var wrapper = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Child = pill
        };

        var state = new ToastPillState
        {
            Item = item,
            Wrapper = wrapper,
            Pill = pill,
            InfoIcon = infoIcon,
            Ring = ring,
            MessageText = messageText,
            ActionButton = actionButton
        };
        state.Handler = (_, args) =>
        {
            if (args.PropertyName is nameof(ToastItem.IsDismissing))
            {
                if (!DispatcherQueue.HasThreadAccess)
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        if (item.IsDismissing) BeginToastExit(state);
                        else if (state.ExitStarted) RestoreToastPill(state);
                    });
                    return;
                }
                if (item.IsDismissing) BeginToastExit(state);
                else if (state.ExitStarted) RestoreToastPill(state);
                return;
            }
            if (args.PropertyName is nameof(ToastItem.Message) or nameof(ToastItem.ActionText)
                or nameof(ToastItem.IsLoading) or nameof(ToastItem.HasAction) or nameof(ToastItem.IsSleepTimer))
            {
                if (!DispatcherQueue.HasThreadAccess)
                {
                    DispatcherQueue.TryEnqueue(() => UpdateToastPill(state));
                    return;
                }
                UpdateToastPill(state);
            }
        };
        item.PropertyChanged += state.Handler;
        _toastPills[item] = state;
        UpdateToastPill(state);

        int insertIndex = index >= 0 ? Math.Clamp(index, 0, ToastHost.Children.Count) : ToastHost.Children.Count;
        ToastHost.Children.Insert(insertIndex, wrapper);
        SlideToastIn(pill);
    }

    private static void UpdateToastPill(ToastPillState state)
    {
        var item = state.Item;
        state.MessageText.Text = item.Message;
        state.Ring.IsActive = item.IsLoading;
        state.Ring.Visibility = item.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        state.InfoIcon.Visibility = item.IsLoading ? Visibility.Collapsed : Visibility.Visible;
        state.InfoIcon.Glyph = item.IsSleepTimer ? "\uE916" : "\uE946";
        state.InfoIcon.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(item.IsSleepTimer
            ? Windows.UI.Color.FromArgb(255, 184, 192, 212)
            : Windows.UI.Color.FromArgb(255, 208, 215, 229));
        state.ActionButton.Content = item.IsSleepTimer ? "Cancel" : item.ActionText;
        state.ActionButton.Visibility = item.IsSleepTimer || item.HasAction ? Visibility.Visible : Visibility.Collapsed;
    }

    // Strictly sequential exit (never parallel â€” parallel made the toast
    // look like it shrinks/drops instead of sliding out):
    //   Phase 1: the ENTIRE solid card (pill Border) slides/fades right
    //            (+48, 150ms EaseIn) as one unit, slot Height unchanged.
    //   Phase 2: only after Phase 1 completes, and only if another toast
    //            sits above this one, the now-empty transparent slot's
    //            Height collapses (200ms EaseOut, dependent animation) so
    //            the toasts above glide down smoothly. Top/only toasts skip
    //            Phase 2 and complete right after Phase 1.
    // The item leaves the collection only from the final Completed callback
    // (CompleteDismissToast, exactly-once + UI-thread dispatched).
    // NOTE: Margin is a Thickness, not a double â€” never animate Margin.*; it
    // is reset plainly after the collapse completes instead.
    private void BeginToastExit(ToastPillState state)
    {
        if (state.ExitStarted) return;
        state.ExitStarted = true;
        state.ExitStoryboard = SlideToastOut(state.Pill, () =>
        {
            if (!state.ExitStarted) return; // restored meanwhile
            if (HasToastAbove(state))
                CollapseToastPill(state);
            else
                InvokeCompleteDismiss(state);
        });
        ScheduleExitFallback(state);
    }

    private bool HasToastAbove(ToastPillState state)
        => ToastHost?.Children.IndexOf(state.Wrapper) > 0;

    private void CollapseToastPill(ToastPillState state)
    {
        var wrapper = state.Wrapper;
        double actualHeight = wrapper.ActualHeight;
        if (actualHeight > 0 && !double.IsNaN(actualHeight))
        {
            wrapper.MinHeight = 0;
            wrapper.Height = actualHeight;

            var heightAnim = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = actualHeight,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(200),
                EnableDependentAnimation = true,
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(heightAnim, wrapper);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(heightAnim, "Height");

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            storyboard.Children.Add(heightAnim);
            storyboard.Completed += (_, _) =>
            {
                wrapper.Margin = new Thickness(0);
                InvokeCompleteDismiss(state);
            };
            state.CollapseStoryboard = storyboard;
            storyboard.Begin();
        }
        else
        {
            // Not measured yet (Height was Auto/NaN): nothing safe to animate.
            wrapper.Margin = new Thickness(0);
            InvokeCompleteDismiss(state);
        }
    }

    // Exactly-once, UI-thread dismissal completion. CompleteDismissToast in
    // the VM additionally enqueues onto the UI dispatcher and tolerates an
    // already-removed item, so double-completion (storyboard + fallback)
    // can never throw or corrupt the collection.
    private void InvokeCompleteDismiss(ToastPillState state)
    {
        if (state.CompleteCalled) return;
        state.CompleteCalled = true;
        StopExitFallback(state);
        if (DispatcherQueue.HasThreadAccess)
        {
            _shell.CompleteDismissToast(state.Item);
        }
        else
        {
            var item = state.Item;
            DispatcherQueue.TryEnqueue(() => _shell.CompleteDismissToast(item));
        }
    }

    // Safety net only: if an element unloads mid-exit so a Storyboard never
    // completes, force the same completion instead of stranding the item.
    private void ScheduleExitFallback(ToastPillState state)
    {
        StopExitFallback(state);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(600);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (_toastPills.ContainsKey(state.Item) && state.Item.IsDismissing)
                InvokeCompleteDismiss(state);
        };
        state.FallbackTimer = timer;
        timer.Start();
    }

    private static void StopExitFallback(ToastPillState state)
    {
        try { state.FallbackTimer?.Stop(); } catch { }
        state.FallbackTimer = null;
    }

    private void RestoreToastPill(ToastPillState state)
    {
        state.ExitStarted = false;
        state.CompleteCalled = false;
        StopExitFallback(state);
        try { state.ExitStoryboard?.Stop(); } catch { }
        try { state.CollapseStoryboard?.Stop(); } catch { }
        state.ExitStoryboard = null;
        state.CollapseStoryboard = null;
        state.Wrapper.Height = double.NaN;
        state.Wrapper.MinHeight = 0;
        state.Wrapper.Margin = new Thickness(0);
        if (state.Pill.RenderTransform is TranslateTransform pillTransform) pillTransform.X = 0;
        state.Pill.Opacity = 1;
        UpdateToastPill(state);
    }

    // Collection removal happens only via CompleteDismissToast from the
    // exit completion above, so detaching here never tears down a live
    // animation.
    private void DismissToastPill(ToastItem item)
    {
        if (!_toastPills.TryGetValue(item, out var state)) return;
        _toastPills.Remove(item);
        StopExitFallback(state);
        if (state.Handler is not null) item.PropertyChanged -= state.Handler;
        ToastHost?.Children.Remove(state.Wrapper);
    }

    private static void StyleToastActionButton(Button button)
    {
        button.VerticalAlignment = VerticalAlignment.Center;
        button.Margin = new Thickness(14, 0, 0, 0);
        button.Padding = new Thickness(10, 4, 10, 4);
        button.CornerRadius = new CornerRadius(8);
        button.FontSize = 12;
        button.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        button.BorderThickness = new Thickness(0);
        button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x1F, 255, 255, 255));
        button.PointerEntered += (_, _) => button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x2E, 255, 255, 255));
        button.PointerExited += (_, _) => button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x1F, 255, 255, 255));
    }

    /// <summary>Longest managed library root containing <paramref name="path"/>.</summary>
    private ManagedMusicFolder? FindManagedFolderFor(string path)
    {
        try
        {
            string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return _navigation.Database.GetManagedFolders()
                .Where(folder => !string.IsNullOrEmpty(folder.Path)
                    && (full.Equals(folder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                        || full.StartsWith(folder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(folder => folder.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length)
                .FirstOrDefault();
        }
        catch { return null; }
    }

    private static bool IsImmediateChildOf(string directory, string filePath)
    {
        try
        {
            string parent = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fileDirectory = Path.GetFullPath(Path.GetDirectoryName(filePath) ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(parent, fileDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void NavigateToFolderLevel(string path)
    {
        string label = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(label)) label = path;
        _ = NavigateAsync(new NavigationState("folder_detail", Key: path, Label: label, TrackLayout: _trackLayout), pushHistory: true);
    }

    /// <summary>Explorer breadcrumb: Folder Back + Added Folders â€º â€¦ â€º current folder + Eye toggle.</summary>
    private Grid BuildFolderBreadcrumb(NavigationState state)
    {
        var row = new Grid
        {
            // No outer top margin: the band's spacing lives in strictly
            // symmetric inner padding (10/10), so the toolbar stays visually
            // centered between the header divider and the content area both
            // before and after scrolling. The list below has no extra top
            // margin/padding, so nothing shifts the bar off-center.
            Margin = new Thickness(24, 0, 24, 0),
            Padding = new Thickness(0, 10, 0, 10),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var crumbTargets = new List<string?>();
        bool foldersTabDrill = IsFoldersTabDrill(state);
        bool canGoUp = state.Page == "folder_detail" || foldersTabDrill;
        var upButton = new Button
        {
            Content = new FontIcon { Glyph = "\uE72B", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 12 },
            Width = 28,
            Height = 28,
            VerticalAlignment = VerticalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            MinHeight = 0,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = canGoUp,
            Opacity = canGoUp ? 1.0 : 0.38,
            Style = (Style)Application.Current.Resources["WpfIconButtonStyle"]
        };
        ToolTipService.SetToolTip(upButton, "Up one folder level");
        upButton.Click += (_, _) =>
        {
            if (foldersTabDrill)
            {
                // Stay inside All Songs â†’ Folders while stepping up.
                if (crumbTargets.Count >= 2 && crumbTargets[^2] is { Length: > 0 } drillParent)
                    _ = NavigateAsync(new NavigationState("library", "folders", Key: drillParent, TrackLayout: state.TrackLayout), pushHistory: false);
                else
                    _ = NavigateAsync(new NavigationState("library", "folders", TrackLayout: state.TrackLayout), pushHistory: false);
                return;
            }
            if (state.Page != "folder_detail") return;
            if (crumbTargets.Count >= 2 && crumbTargets[^2] is { Length: > 0 } parentPath)
                NavigateToFolderLevel(parentPath);
            else
                _ = NavigateAsync(new NavigationState("folders", TrackLayout: _trackLayout), pushHistory: true);
        };
        bar.Children.Add(upButton);

        void AddChevron()
        {
            // Crisp vector chevron (the â€º text glyph sat low and tiny).
            var chevronFigure = new Microsoft.UI.Xaml.Media.PathFigure
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                IsClosed = false
            };
            chevronFigure.Segments.Add(new Microsoft.UI.Xaml.Media.LineSegment { Point = new Windows.Foundation.Point(5, 6) });
            chevronFigure.Segments.Add(new Microsoft.UI.Xaml.Media.LineSegment { Point = new Windows.Foundation.Point(0, 12) });
            var chevron = new Microsoft.UI.Xaml.Media.PathGeometry();
            chevron.Figures.Add(chevronFigure);
            bar.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
            {
                Data = chevron,
                Stroke = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 255, 255, 255)),
                StrokeThickness = 1.6,
                StrokeStartLineCap = Microsoft.UI.Xaml.Media.PenLineCap.Round,
                StrokeEndLineCap = Microsoft.UI.Xaml.Media.PenLineCap.Round,
                StrokeLineJoin = Microsoft.UI.Xaml.Media.PenLineJoin.Round,
                Width = 5,
                Height = 10,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0),
                Opacity = 0.6
            });
        }
        Button Pill(string label, string? target, bool isCurrent)
        {
            crumbTargets.Add(target);
            var text = new TextBlock
            {
                Text = label,
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 220,
                VerticalAlignment = VerticalAlignment.Center,
                // WinUI font metrics pad the line box above the glyphs (Segoe
                // UI Variable ascent), so geometric centering reads low.
                // Tight measures actual glyph bounds instead of the em-box.
                TextLineBounds = Microsoft.UI.Xaml.TextLineBounds.Tight,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(isCurrent
                    ? Colors.White
                    : Windows.UI.Color.FromArgb(0xD9, 255, 255, 255))
            };
            var button = new Button
            {
                Content = text,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                // Comfortable full-pill halo (TextLineBounds.Tight removed
                // the em-box padding, so the height now comes from the pill
                // itself); the tight glyph box stays optically dead-center.
                MinHeight = 28,
                Padding = new Thickness(12, 0, 12, 0),
                CornerRadius = new CornerRadius(14),
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(isCurrent
                    ? Windows.UI.Color.FromArgb(0x1E, 255, 255, 255)
                    : Colors.Transparent),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false
            };
            button.PointerEntered += (_, _) =>
            {
                text.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.White);
                if (!isCurrent) button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x14, 255, 255, 255));
            };
            button.PointerExited += (_, _) =>
            {
                text.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(isCurrent
                    ? Colors.White
                    : Windows.UI.Color.FromArgb(0xD9, 255, 255, 255));
                button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(isCurrent
                    ? Windows.UI.Color.FromArgb(0x1E, 255, 255, 255)
                    : Colors.Transparent);
            };
            button.Click += (_, _) =>
            {
                if (foldersTabDrill)
                {
                    // Stay inside All Songs â†’ Folders: crumbs only re-key the
                    // library route, never leave for the standalone page.
                    _ = target is null
                        ? NavigateAsync(new NavigationState("library", "folders", TrackLayout: state.TrackLayout), pushHistory: false)
                        : NavigateAsync(new NavigationState("library", "folders", Key: target, TrackLayout: state.TrackLayout), pushHistory: false);
                    return;
                }
                if (target is null) _ = NavigateAsync(new NavigationState("folders", TrackLayout: _trackLayout), pushHistory: true);
                else NavigateToFolderLevel(target);
            };
            return button;
        }

        bar.Children.Add(Pill("Added Folders", null, state.Page == "folders" || (state.Page == "library" && state.Tab == "folders" && string.IsNullOrEmpty(state.Key))));
        if ((state.Page == "folder_detail" || foldersTabDrill) && state.Key is { Length: > 0 } path)
        {
            var managed = FindManagedFolderFor(path);
            if (managed is not null)
            {
                string root = managed.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string trimmedPath = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string rootName = !string.IsNullOrWhiteSpace(managed.Name) ? managed.Name : Path.GetFileName(root);
                AddChevron();
                bar.Children.Add(Pill(string.IsNullOrEmpty(rootName) ? root : rootName, root,
                    string.Equals(root, trimmedPath, StringComparison.OrdinalIgnoreCase)));
                if (!string.Equals(root, trimmedPath, StringComparison.OrdinalIgnoreCase))
                {
                    string accum = root;
                    string[] parts = Path.GetRelativePath(root, path).Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        AddChevron();
                        accum = Path.Combine(accum, parts[i]);
                        bar.Children.Add(Pill(parts[i], accum, i == parts.Length - 1));
                    }
                }
            }
            else
            {
                AddChevron();
                bar.Children.Add(Pill(Path.GetFileName(path) is { Length: > 0 } name ? name : path, path, true));
            }
        }
        row.Children.Add(bar);

        bool showHidden = _navigation.IncludeHiddenInFolders;
        // Vector eye / eye-off (no font glyph dependency â€” ED1A does not exist
        // in Segoe MDL2 Assets and rendered as a missing-glyph box): an almond
        // outline + pupil, with a diagonal slash in the eye-off state.
        var eyeBrush = showHidden
            ? GetBrush("AccentBrush")
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xB3, 255, 255, 255));
        // Crisp Lucide/Feather stroke eye (24x24): wide almond outline + pupil
        // circle; eye-off uses the broken outline + pupil arc + diagonal slash.
        // Rendered stroked at 20px (a filled almond reads as a thick donut).
        static Microsoft.UI.Xaml.Media.PathFigure Fig(
            Windows.Foundation.Point start, bool closed,
            params Microsoft.UI.Xaml.Media.PathSegment[] segments)
        {
            var figure = new Microsoft.UI.Xaml.Media.PathFigure { StartPoint = start, IsClosed = closed };
            foreach (var segment in segments) figure.Segments.Add(segment);
            return figure;
        }
        static Microsoft.UI.Xaml.Media.BezierSegment Bez(double x1, double y1, double x2, double y2, double x3, double y3) =>
            new() { Point1 = new(x1, y1), Point2 = new(x2, y2), Point3 = new(x3, y3) };
        static Microsoft.UI.Xaml.Media.ArcSegment Arc(double x, double y, double w, double h, bool large,
            Microsoft.UI.Xaml.Media.SweepDirection sweep = Microsoft.UI.Xaml.Media.SweepDirection.Clockwise) =>
            new() { Point = new(x, y), Size = new(w, h), SweepDirection = sweep, IsLargeArc = large };

        var eyeGeo = new Microsoft.UI.Xaml.Media.PathGeometry
        {
            Figures = new Microsoft.UI.Xaml.Media.PathFigureCollection
            {
                Fig(new(21, 12), true,
                    Bez(18.6, 16, 15.6, 18, 12, 18), Bez(8.4, 18, 5.4, 16, 3, 12),
                    Bez(5.4, 8, 8.4, 6, 12, 6), Bez(15.6, 6, 18.6, 8, 21, 12)),
                Fig(new(10, 12), true,
                    Arc(14, 12, 2, 2, true, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise),
                    Arc(10, 12, 2, 2, false, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise))
            }
        };
        // Tabler eye-off: partial pupil arc (no full circle blob touching the
        // slash), broken outline, diagonal slash.
        var eyeOffGeo = new Microsoft.UI.Xaml.Media.PathGeometry
        {
            Figures = new Microsoft.UI.Xaml.Media.PathFigureCollection
            {
                Fig(new(10.585, 10.587), false,
                    Arc(13.414, 13.415, 2, 2, false, Microsoft.UI.Xaml.Media.SweepDirection.Counterclockwise)),
                Fig(new(16.681, 16.673), false,
                    Arc(12, 18, 8.717, 8.717, false), Bez(8.4, 18, 5.4, 16, 3, 12), Bez(4.272, 9.88, 5.712, 8.322, 7.32, 7.326)),
                Fig(new(10.18, 6.18), false,
                    Arc(12, 6, 9.055, 9.055, false), Bez(15.6, 6, 18.6, 8, 21, 12), Bez(20.334, 13.11, 19.621, 14.067, 18.862, 14.87)),
                Fig(new(3, 3), false,
                    new Microsoft.UI.Xaml.Media.LineSegment { Point = new(21, 21) })
            }
        };
        var eyeContent = new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = showHidden ? eyeGeo : eyeOffGeo,
            Fill = null,
            Stroke = eyeBrush,
            StrokeThickness = 1.8,
            StrokeStartLineCap = Microsoft.UI.Xaml.Media.PenLineCap.Round,
            StrokeEndLineCap = Microsoft.UI.Xaml.Media.PenLineCap.Round,
            StrokeLineJoin = Microsoft.UI.Xaml.Media.PenLineJoin.Round,
            Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
            Width = 20,
            Height = 20
        };
        var eyeButton = new Button
        {
            Content = eyeContent,
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Application.Current.Resources["WpfIconButtonStyle"]
        };
        ToolTipService.SetToolTip(eyeButton, showHidden ? "Hide hidden files" : "Show hidden files");
        eyeButton.Click += (_, _) =>
        {
            _navigation.IncludeHiddenInFolders = !_navigation.IncludeHiddenInFolders;
            // In-place: swap the eye icon and re-render the same route without
            // navigation, entrance replay or a loading placeholder.
            _ = RefreshCurrentRouteInPlaceAsync();
        };
        row.Children.Add(eyeButton);
        return row;
    }

    private static List<string> GetImmediateSubfolders(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path)
                .OrderBy(directory => Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch { return new List<string>(); }
    }

    /// <summary>Add Folder toolbar pill; when disabled it is muted, has no
    /// hover/press animation, and shows the guidance tooltip on its wrapper.</summary>
    private void AddAddFolderToolbarButton(bool enabled)
    {
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8
        };
        content.Children.Add(new FontIcon
        {
            Glyph = "\uE710",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 124, 196, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0)
        });
        content.Children.Add(new TextBlock
        {
            Text = "Add Folder",
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.White),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 1.5)
        });
        var button = new Button
        {
            Content = content,
            Style = (Style)Application.Current.Resources["AddActionPillButtonStyle"],
            IsEnabled = enabled,
            Opacity = enabled ? 1 : 0.45
        };
        if (enabled)
        {
            AddActionPillButtonBehavior.Attach(button);
            button.Click += AddManagedFolder_Click;
        }
        // Wrapper keeps the tooltip alive while the button is disabled.
        var wrapper = new Grid
        {
            VerticalAlignment = VerticalAlignment.Center,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent)
        };
        wrapper.Children.Add(button);
        ToolTipService.SetToolTip(wrapper, enabled
            ? "Add music folder"
            : "Return to Added Folders to add a folder");
        TopBarActionsHost.Children.Add(wrapper);
    }

    private UIElement BuildNavigationPage(
        NavigationState state,
        NavigationPageData data,
        bool buildArtistSubpage = false,
        bool loadArtistArtwork = true)
    {
        if (state.Page == "settings") return BuildSettingsPage();
        if (state.Page == "sleep_timer") return BuildSleepTimerPage();
        if (state.Page == "hidden_files") return BuildHiddenFilesPage();
        if (state.Page == "artist_detail" && !buildArtistSubpage)
            return BuildArtistDetailPage(state, data);
        // One shared folder explorer: the standalone folder detail page and
        // the All Songs â†’ Folders in-tab drill render through the exact same
        // breadcrumb + subfolders/tracks builder, differing only in chrome.
        bool foldersTabDrill = IsFoldersTabDrill(state);
        bool isFolderExplorer = state.Page == "folder_detail" || foldersTabDrill;
        bool foldersSurface = state.Page == "folders" || (state.Page == "library" && state.Tab == "folders");
        if (foldersSurface && !isFolderExplorer && data.Items.Count == 0
            && string.IsNullOrWhiteSpace(_routeSearch.GetValueOrDefault(RouteKey(state))))
        {
            // The empty card is a static XAML overlay (FoldersEmptyOverlay)
            // so its button is never built inside a dynamic, layered helper.
            return new Grid();
        }

        var page = new StackPanel { Spacing = 12, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0) };
        if (state.Page is "folders" or "folder_detail" || (state.Page == "library" && state.Tab == "folders"))
            page.Spacing = 0; // Folders pages: the breadcrumb's own bottom margin owns the gap above the list (no double gap at scroll=0)
        // The All Songs â†’ Folders tab drills in place with the same explorer
        // layout as the standalone folder detail (breadcrumb + folders/tracks).
        bool explorerGrid = isFolderExplorer && IsTrackGrid(state);
        bool explorerList = isFolderExplorer && !explorerGrid;
        // Immediate subfolders arrive with the async folder load
        // (NavigationService.LoadFolderDetailPage on Task.Run); the
        // synchronous UI-thread enumeration is only a fallback.
        List<string> folderDirectories = isFolderExplorer && state.Key is { Length: > 0 } explorerDir
            ? data.Subfolders?.ToList() ?? GetImmediateSubfolders(explorerDir)
            : new List<string>();
        bool hasSubfolders = folderDirectories.Count > 0;
        bool rootFolderList = (state.Page == "folders" || (state.Page == "library" && state.Tab == "folders"))
            && state.TrackLayout != "grid";
        if (state.Page is "folders" or "folder_detail" || (state.Page == "library" && state.Tab == "folders"))
        {
            page.Children.Add(BuildFolderBreadcrumb(state));
        }
        bool songList = state.Page == "library" && state.Tab == "songs" && state.TrackLayout == "list";
        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool playlistGrid = state.Page == "playlists";
        bool genreFolderGrid = (state.Page == "library" && (state.Tab is "genres" or "folders")) || state.Page == "folders";
        bool folderList = state.Page == "folders" || (state.Page == "library" && state.Tab == "folders");
        bool albumGrid = state.Page == "library" && state.Tab == "albums";
        bool artistAlbums = state.Page == "artist_detail" && state.DetailTab == "albums";
        bool cardGrid = songGrid || albumGrid || artistGrid || artistAlbums || genreFolderGrid;
        bool responsiveGrid = songGrid || artistGrid || albumGrid || (state.Page == "library" && state.Tab == "genres") || folderList;
        bool trackTable = IsTrackRowList(state);
        var tableState = trackTable ? GetTrackTableState(state) : null;
        // Added Folders root shares the exact subfolder table architecture:
        // same real header component and table state, just keyed to the root.
        var effectiveTableState = tableState ?? (rootFolderList ? GetTrackTableState(state) : null);
        if (state.Page == "album_detail")
            tableState?.SetColumnVisible("Album", false);

        Grid? detailPageRoot = null;
        Grid? detailContentHost = null;
        Grid? playlistDetailRoot = null;
        Grid? playlistDetailTrackHost = null;
        Grid? genreDetailRoot = null;
        Grid? genreDetailTrackHost = null;

        if (state.Page is "album_detail" or "artist_detail")
        {
            var hero = BuildDetailHero(state, data, includeArtistTabs: state.Page != "artist_detail" || loadArtistArtwork);
            detailPageRoot = hero.Root;
            detailContentHost = hero.ContentHost;
            if (state.Page != "artist_detail" || loadArtistArtwork)
            {
                _activeDetailArtworkTarget = hero.Artwork;
                bool matchingForwardSource = IsPendingForwardHero(state);
                if (matchingForwardSource)
                    HideHeroElement(hero.Artwork, restoreOpacity: 1, hiddenOpacity: 0.01);
                if (matchingForwardSource && _heroImageSource is { } cachedSource)
                {
                    hero.Artwork.Background = new Microsoft.UI.Xaml.Media.ImageBrush
                    {
                        ImageSource = cachedSource,
                        Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill
                    };
                    SetDetailHeroPlaceholderVisibility(hero.Artwork, false);
                }
                else
                {
                    hero.Artwork.Background = CreateHeroPlaceholderBackground();
                    SetDetailHeroPlaceholderVisibility(hero.Artwork, true);
                }
                hero.Artwork.Loaded += (_, _) => TryStartPendingDetailTransition(hero.Artwork);
                bool alreadySeededArtist = state.Page == "artist_detail"
                    && matchingForwardSource
                    && _heroImageSource is Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 };
                if (!alreadySeededArtist)
                    _ = LoadDetailHeroArtworkAsync(state, data, hero.Artwork);
            }
        }
        else if (state.Page == "playlist_detail")
        {
            var playlistHero = BuildPlaylistDetailHero(state.Id, data);
            playlistDetailRoot = playlistHero.Root;
            playlistDetailTrackHost = playlistHero.TrackHost;
            _activeDetailArtworkTarget = playlistHero.Artwork;
            if (IsPendingForwardHero(state))
                HideHeroElement(playlistHero.Artwork, restoreOpacity: 1, hiddenOpacity: 0.01);
            playlistHero.Artwork.Loaded += (_, _) => TryStartPendingDetailTransition(playlistHero.Artwork);
        }
        else if (state.Page == "genre_detail")
        {
            var genreHero = BuildGenreDetailHero(data);
            genreDetailRoot = genreHero.Root;
            genreDetailTrackHost = genreHero.TrackHost;
        }
        else if (state.Page is not ("library" or "folders" or "playlists" or "favorites" or "recent" or "recent_add" or "most_played" or "folder_detail"))
        {
            // Folder Details deliberately has no in-content heading: WPF keeps
            // the folder name (and track count) in the top bar only, so the
            // track table starts directly below it.
            var heading = new StackPanel { Spacing = 3 };
            heading.Children.Add(new TextBlock { Text = data.Title, FontSize = 28, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = GetBrush("PrimaryTextBrush") });
            if (!string.IsNullOrWhiteSpace(data.Subtitle)) heading.Children.Add(new TextBlock { Text = data.Subtitle, FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
            page.Children.Add(heading);
        }

        var filter = new TextBox { PlaceholderText = $"Filter {data.Title.ToLowerInvariant()}â€¦", Visibility = Visibility.Collapsed, MinWidth = 240 };
        if (detailPageRoot is null && playlistDetailRoot is null && genreDetailRoot is null)
            page.Children.Add(filter);

        IReadOnlyList<LibraryNavigationItem> items = artistAlbums ? data.RelatedItems : data.Items;
        if (isFolderExplorer && state.Key is { Length: > 0 } folderDirectory)
        {
            // Explorer semantics: this level only. Subfolders are listed in
            // their own section, not as recursively embedded tracks.
            items = items
                .Where(item => item.Track?.FilePath is { } filePath && IsImmediateChildOf(folderDirectory, filePath))
                .ToList();
        }
        var artworkItems = items.Select(x => new ArtworkNavigationItem(x, effectiveTableState)).ToList();
        if (isFolderExplorer && hasSubfolders)
        {
            // Unified explorer: subfolders first, audio files below them.
            // (Both the standalone detail and the All Songs drill prepend
            // them; gating on folder_detail alone left drill-only folders
            // with no immediate tracks showing "This folder is empty".)
            var folderItems = folderDirectories.Select(directory =>
            {
                string name = Path.GetFileName(directory);
                return new ArtworkNavigationItem(new LibraryNavigationItem(
                    "folder", name, string.Empty, directory,
                    Folder: new FolderItem { Name = name, Path = directory, IsManaged = false }),
                    // Same state as the header and track rows above:
                    // tableState is null on Folders-tab drills even though
                    // the header exists (effectiveTableState), so folder
                    // rows fell back to default star widths and every
                    // middle divider shifted.
                    effectiveTableState);
            }).ToList();
            artworkItems = folderItems.Concat(artworkItems).ToList();
        }
        if (artistGrid)
        {
            // Rebuilding an Artists view must reuse every previously resolved
            // portrait instead of asking the image service to decode it again.
            foreach (var artworkItem in artworkItems)
                SeedCachedArtistArtwork(artworkItem);
        }
        string searchKey = RouteKey(state);
        var emptyState = GetEmptyState(state);
        Border? emptyStateCard = emptyState is { } stateText
            ? CreateEmptyStateCard(stateText.Title, stateText.Subtitle, stateText.Glyph)
            : null;
        var searchEmptyStateCard = CreateEmptyStateCard(
            "No matching results",
            "Try a different search term.",
            "\uE721");
        var list = new ListView
        {
            Height = double.NaN,
            VerticalAlignment = VerticalAlignment.Stretch,
            SelectionMode = _multiSelectMode ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None,
            IsItemClickEnabled = !_multiSelectMode && (cardGrid || trackTable || playlistGrid),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            // Root List View uses the exact subfolder table padding (0): any
            // inset here opens a gap under the header and shifts every
            // column divider right by the padding amount.
            // No bottom slack on table surfaces: it made the frame's left and
            // right hairlines hang below the last row.
            // Card grids carry their 12px+ clearance in the scrollable
            // container's bottom padding (never on the last item, where it
            // clipped the card's bottom corners): responsive grids get
            // 24px; the zero-side-padding card grids (playlists, artist
            // albums) get a bottom-only 12px.
            Padding = (responsiveGrid || folderList) && !rootFolderList
                ? new Thickness(24, folderList || state.Page == "folder_detail" ? 0 : 8, 24, 24)
                : playlistGrid || artistAlbums
                    ? new Thickness(0, 0, 0, 12)
                    : new Thickness(0),
            ItemTemplate = trackTable
                ? (DataTemplate)RootGrid.Resources["TrackTableItemTemplate"]
                : CreateNavigationItemTemplate(cardGrid ? (songGrid ? "track-card" : "collection") : "compact"),
            Tag = state,
                Margin = new Thickness(0)
        };
        list.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        list.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
        list.SetValue(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Enabled);
        list.SetValue(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled);
        list.ShowsScrollingPlaceholders = false; // never expose blank virtualization placeholders during fast scroll
        list.IsDoubleTapEnabled = false; // card clicks dispatch immediately; no gesture disambiguation wait
        list.IsHoldingEnabled = false;
        list.IsRightTapEnabled = true;
        if (artistGrid)
            list.ItemTemplate = CreateNavigationItemTemplate("artist-collection");
        else if (artistAlbums)
            list.ItemTemplate = CreateNavigationItemTemplate("artist-album");
        else if (explorerList)
            list.ItemTemplate = (DataTemplate)RootGrid.Resources["TrackTableItemTemplate"];
        else if (genreFolderGrid)
            list.ItemTemplate = state.Tab == "genres"
                ? CreateNavigationItemTemplate("genre-grid")
                : state.TrackLayout == "grid"
                    ? CreateNavigationItemTemplate("folder-grid")
                    : (DataTemplate)RootGrid.Resources["TrackTableItemTemplate"];
        else if (playlistGrid)
            list.ItemTemplate = CreateNavigationItemTemplate("playlist-row");
        if (explorerGrid)
        {
            // One unified grid panel: folder cards first, then track cards.
            // A single visibility-switched template (not a selector) so folder
            // items can never render with the track artwork look.
            list.ItemTemplate = (DataTemplate)RootGrid.Resources["FolderExplorerCardTemplate"];
        }
        if (cardGrid)
            list.ItemsPanel = (ItemsPanelTemplate)RootGrid.Resources[folderList
                ? (state.TrackLayout == "grid" ? "VirtualizedFolderItemsPanel" : "VirtualizedFolderListPanel")
                : songGrid || playlistGrid
                    ? (songGrid ? "VirtualizedWideCardWrapPanel" : "VirtualizedWideRowWrapPanel")
                    : "VirtualizedCardWrapPanel"];
        else if (trackTable)
            list.ItemsPanel = (ItemsPanelTemplate)RootGrid.Resources["VirtualizedTrackItemsPanel"];
        if (string.Equals(state.Page, "playlists", StringComparison.OrdinalIgnoreCase))
        {
            list.ItemTemplate = CreateNavigationItemTemplate("library-card");
            list.ItemsPanel = (ItemsPanelTemplate)RootGrid.Resources["VirtualizedWideRowWrapPanel"];
        }
        if (cardGrid)
            list.ItemContainerTransitions = new TransitionCollection();
        if (responsiveGrid || artistAlbums)
            list.ItemContainerStyle = (Style)RootGrid.Resources["ResponsiveGridCardContainerStyle"];
        else if (folderList)
            // Zero-padding container: the default ListViewItem padding was
            // eating into the 148px folder square and clipping it.
            list.ItemContainerStyle = (Style)RootGrid.Resources["MinimalCardContainerStyle"];
        if (trackTable)
        {
            list.ItemContainerStyle = (Style)RootGrid.Resources["TrackTableRowContainerStyle"];
            list.ItemContainerTransitions = new TransitionCollection(); // no built-in staggered container transitions
            list.Transitions = new TransitionCollection();              // no list-level WinUI transitions on cached returns
        }
        Grid? trackHeader = null;
        Grid? trackTableHost = null;
        Grid? listHost = null;
        bool sortByTableColumn = false;
        IReadOnlyList<ArtworkNavigationItem> displayedItems = Array.Empty<ArtworkNavigationItem>();
        void UpdateEmptyState()
        {
            bool hasItems = displayedItems.Count > 0;
            bool hasSearch = !string.IsNullOrWhiteSpace(_routeSearch.GetValueOrDefault(searchKey));
            // In the explorer, subfolders count as content: the empty state
            // only shows when there are neither folders nor files.
            bool hasFolders = displayedItems.Any(item => item.IsFolder);
            bool hasAnyContent = hasItems || hasFolders;
            list.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
            if (hasItems && responsiveGrid)
                ScheduleCollectionGridLayout(list, state);
            if (trackHeader is not null)
                trackHeader.Visibility = hasAnyContent ? Visibility.Visible : Visibility.Collapsed;

            if (emptyStateCard is not null)
                emptyStateCard.Visibility = !hasAnyContent && !hasSearch ? Visibility.Visible : Visibility.Collapsed;
            searchEmptyStateCard.Visibility = !hasAnyContent && hasSearch ? Visibility.Visible : Visibility.Collapsed;
        }
        void RefreshCurrentRows()
        {
            string effective = LibrarySortHelper.EffectiveSortCriterion(_librarySortOrder, GetSortCollection(state));
            bool descending = LibrarySortHelper.ResolveDirection(_librarySortDirections, effective);
            displayedItems = RefreshTrackRows(
                _routeSearch.GetValueOrDefault(RouteKey(state), string.Empty),
                list,
                artworkItems,
                effectiveTableState,
                _librarySortOrder,
                descending,
                GetSortCollection(state),
                sortByTableColumn);
            if (explorerList || explorerGrid)
            {
                // Folders first (sorted by name), then tracks in their sorted
                // order: search/sort apply to both segments consistently.
                bool foldersDesc = sortByTableColumn ? (effectiveTableState?.Descending ?? descending) : descending;
                var folders = displayedItems.Where(item => item.IsFolder);
                var tracks = displayedItems.Where(item => !item.IsFolder);
                displayedItems = (foldersDesc
                    ? folders.OrderByDescending(item => item.Title, StringComparer.OrdinalIgnoreCase)
                    : folders.OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase))
                    .Concat(tracks).ToList();
                list.ItemsSource = displayedItems;
            }
            UpdateEmptyState();
        }
        void PrepareTrackRow(ListViewItem container, ArtworkNavigationItem item)
        {
            if (container.ContentTemplateRoot is not TrackTableRow row) return;

            // The header's live state is the fallback for rows whose model
            // carries none: a row under a header must never use defaults.
            row.BindItem(item, effectiveTableState);
            row.SetArtworkLoader(LoadTrackTableRowArtworkAsync);
            row.SetDrawerTransitionActive(_isDrawerTransitionActive);
            row.SetColumnResizeInProgress(effectiveTableState?.IsResizing == true);
            if (Equals(container.Tag, "track-row-interactions")) return;

            row.PlayRequested += (_, rowItem) => PlayTrackRow(list, rowItem);
            row.OptionsRequested += (optsSender, rowItem) =>
            {
                var anchor = optsSender as UIElement ?? row;
                if (rowItem.IsFolder)
                    ShowFolderMenuForItem(rowItem, anchor);
                else if (rowItem.Track is not null)
                    ShowTrackRowMenu(rowItem.Track, anchor);
            };
            container.Tag = "track-row-interactions";
            container.PointerEntered += (_, _) => SetTrackRowHover(container, true);
            container.PointerExited += (_, _) => SetTrackRowHover(container, false);
            // Right-click reliability: enable right-tap on container + row and give
            // the container a hit-testable background (a null background misses
            // empty row areas). RightTapped fires reliably inside rows/cards.
            container.IsRightTapEnabled = true;
            row.IsRightTapEnabled = true;
            if (container.Background == null)
                container.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
            // Right-click menu: handled at list level (OnTrackListRightTapped).
        }
        Border? tableFrame = null;
        if ((trackTable || rootFolderList) && effectiveTableState is not null && !(state.Page == "playlist_detail" && data.Items.Count == 0))
        {
            // Detail pages stay borderless like the standard library pages:
            // no outer frame around their tables at all.
            bool detailSurface = state.Page is "folder_detail" or "artist_detail" or "album_detail" or "genre_detail" or "playlist_detail";
            // Outer table frame: hairline border (0.14 * k) + rounded corners (12px)
            // Wraps header + list so the entire table has a clean boundary.
            double frameRadius = Controls.AdaptiveTableSurface.TableCornerRadius;
            // Deterministic corner mask: top-left always rounded, top-right
            // sharp on All Songs (flush against the scrollbar edge), bottom
            // always sharp with no bottom hairline.
            bool roundTopRight = state.Page != "library";
            var pageInset = folderList || explorerList ? new Thickness(24, 0, 24, 0) : new Thickness(0);
            if (!detailSurface)
            {
                tableFrame = new Border
                {
                    CornerRadius = new CornerRadius(frameRadius, roundTopRight ? frameRadius : 0, 0, 0),
                    // Rounding/clipping + scrim ONLY: side hairlines live on
                    // the header and rows, so they can never hang below the
                    // last row.
                    BorderThickness = new Thickness(0),
                    BorderBrush = Controls.AdaptiveTableSurface.CreateTableOuterBorderBrush(),
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    // Hugs header + rows on short lists; the inner Auto/* grid
                    // keeps the list bounded by the viewport, so virtualization
                    // and scrolling still work when rows overflow.
                    VerticalAlignment = VerticalAlignment.Top,
                    // Page inset lives OUTSIDE the frame: the header and rows
                    // start flush at x = 0 inside it, so the left hairline sits
                    // exactly on the artwork/folder-icon edge (it used to be on
                    // the inner host, leaving a 24px empty gap inside the frame).
                    // The gap above the MiniPlayer belongs to the route host, not
                    // here, so Folders keeps its exact page alignment.
                    Margin = pageInset,
                    Tag = "adaptive-table-frame"
                };
            }
            // Without the frame (detail pages) the page inset moves onto the
            // table host itself so the alignment is unchanged.
            trackTableHost = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = detailSurface ? pageInset : new Thickness(0), Padding = new Thickness(0) };
            trackTableHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            trackTableHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            trackHeader = CreateTrackTableHeader(effectiveTableState, () =>
            {
                sortByTableColumn = true;
                RefreshCurrentRows();
            }, list);
            // Above the list so the full-height drag preview (which overflows
            // the header's 38px downward) paints over the rows beneath it.
            Canvas.SetZIndex(trackHeader, 100);
            Grid.SetRow(trackHeader, 0);
            trackTableHost.Children.Add(trackHeader);
            // list (and the empty-state overlays) are added to trackTableHost
            // during the mount step below, then the whole grid is wrapped in
            // the adaptive frame exactly once.
            list.PointerPressed += (_, _) => effectiveTableState.ClearSelection();
        }
        displayedItems = SortArtworkItems(
            artworkItems,
            GetSortCollection(state),
            _librarySortOrder,
            LibrarySortHelper.ResolveDirection(
                _librarySortDirections,
                LibrarySortHelper.EffectiveSortCriterion(_librarySortOrder, GetSortCollection(state))))
            .ToList();
        if (explorerList || explorerGrid)
        {
            bool foldersDesc = LibrarySortHelper.ResolveDirection(
                _librarySortDirections,
                LibrarySortHelper.EffectiveSortCriterion(_librarySortOrder, GetSortCollection(state)));
            var folders = displayedItems.Where(item => item.IsFolder);
            var tracks = displayedItems.Where(item => !item.IsFolder);
            displayedItems = (foldersDesc
                ? folders.OrderByDescending(item => item.Title, StringComparer.OrdinalIgnoreCase)
                : folders.OrderBy(item => item.Title, StringComparer.OrdinalIgnoreCase))
                .Concat(tracks).ToList();
        }
        if (artistGrid && displayedItems.Count > 0)
            _ = PrefetchArtistArtworksAsync(displayedItems);
        list.ItemsSource = displayedItems;
        list.ItemClick += NavigationItem_Click;
        list.SelectionChanged += (_, _) => { };
        list.ContainerContentChanging += (sender, args) =>
        {
            if (responsiveGrid && args.ItemContainer is ListViewItem gridCard
                && !Equals(gridCard.Tag, "responsive-grid-hover"))
            {
                gridCard.Tag = "responsive-grid-hover";
                gridCard.IsRightTapEnabled = true;
                if (gridCard.Background == null)
                    gridCard.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
                var hoverState = _gridCardSizing.GetValue(gridCard, _ => new GridCardSizingState());
                gridCard.PointerEntered += (_, _) =>
                {
                    hoverState.IsHovered = true;
                    AnimateCollectionGridCard(gridCard, state, hovered: true);
                };
                gridCard.PointerExited += (_, _) =>
                {
                    hoverState.IsHovered = false;
                    AnimateCollectionGridCard(gridCard, state, hovered: false);
                };
                gridCard.PointerPressed += (_, _) => AnimateCollectionGridCardPress(gridCard, state, pressed: true);
                gridCard.PointerReleased += (_, _) => AnimateCollectionGridCardPress(gridCard, state, pressed: false);
                // Right-click menu: handled at list level (OnTrackListRightTapped).
            }
            if (args.InRecycleQueue)
            {
                // Recycled containers must never carry a previous seat's FLIP
                // transform into the next one.
                if (args.ItemContainer is ListViewItem recycledContainer)
                    ResetContainerFlipVisual(recycledContainer);
                if (args.ItemContainer is ListViewItem recycled && recycled.ContentTemplateRoot is TrackTableRow recycledRow)
                    recycledRow.BindItem(null); // cancels in-flight async; clears source; resets music-note; detaches old file
                // Artist portraits are deliberately allowed to finish while
                // their cached list is detached for a detail page. Cancelling
                // here is what forced the Artists grid to reload on GoBack.
                if (args.Item is ArtworkNavigationItem recycledItem && !IsArtistItem(recycledItem))
                    recycledItem.CancelLoad();
                return;
            }
            if (args.Item is not ArtworkNavigationItem item) return;
            if (args.Phase != 0) return; // nothing deferred: all lightweight chrome + artwork binding starts synchronously on phase 0
            // 12px clearance ONLY on the very last container of TABLE rows:
            // a bottom-only outer margin (outside the 48px row grid), so
            // the row stays flush with the header/previous row and no
            // divider or border can enter the gap. Content is pinned to
            // the top so the margin is strictly BELOW the row, never
            // splitting above it. Card GRID views are excluded: on grids
            // the margin shrank the container's arrange slot and clipped
            // the last card's bottom rounded corners - their 12px slack
            // lives in the list Padding (24,..,24) instead.
            if (args.ItemContainer is ListViewItem slackContainer && (trackTable || rootFolderList || explorerList))
            {
                bool isLast = args.ItemIndex == list.Items.Count - 1;
                slackContainer.Margin = isLast ? new Thickness(0, 0, 0, 12) : new Thickness(0);
                if (isLast) slackContainer.VerticalContentAlignment = VerticalAlignment.Top;
            }
            if (responsiveGrid && args.ItemContainer is ListViewItem gridContainer)
            {
                PrewarmGridCardVisual(gridContainer, state);
                ScheduleCollectionGridCardSize(list, gridContainer, state);
            }
            if (trackTable || rootFolderList)
            {
                if (args.ItemContainer is ListViewItem trackRow)
                    PrepareTrackRow(trackRow, item); // title/artist/album/genre/year + artwork + reset state synchronously
            }
            else
            {
                if (!responsiveGrid && args.ItemContainer is ListViewItem listContainer && !Equals(listContainer.Tag, "track-context-menu"))
                {
                    listContainer.Tag = "track-context-menu";
                    listContainer.IsRightTapEnabled = true;
                    if (listContainer.Background == null)
                        listContainer.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
                    // Right-click menu: handled at list level (OnTrackListRightTapped).
                }
                SeedCachedArtistArtwork(item);
                StartArtworkLoad(item);
            }
        };
        if (responsiveGrid)
            list.SizeChanged += (_, _) => UpdateCollectionGridLayout(list, state);
        // ContainerContentChanging may run before handlers are attached when a
        // ListView is first measured. Explicitly kick off requests for realized
        // viewport rows after the page enters the visual tree.
        list.Loaded += (_, _) => Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(() =>
        {
            ScheduleCollectionGridLayout(list, state);
            for (int i = 0; i < list.Items.Count; i++)
            {
                if (list.ContainerFromIndex(i) is not ListViewItem container) continue;
                if (list.Items[i] is not ArtworkNavigationItem realized) continue;
                if (trackTable || rootFolderList) PrepareTrackRow(container, realized);
                else
                {
                    SeedCachedArtistArtwork(realized);
                    StartArtworkLoad(realized);
                }
            }
        });
        if (trackHeader is not null)
        {
            trackHeader.HorizontalAlignment = HorizontalAlignment.Stretch;
            bool panelEventsHooked = false;
            ItemsStackPanel? cachedItemsPanel = null;
            ScrollViewer? cachedScrollViewer = null;
            void SyncTrackHeaderViewport()
            {
                // Runs live even during the drawer transition: header insets
                // and SetViewportWidth track the shrinking/growing viewport
                // per frame, so Title AND Artists pixel widths compress
                // smoothly with the drawer instead of snapping at settle.
                // (Grid FLIP settle stays gated in ResizeCurrentRouteList.)
                cachedItemsPanel ??= FindDescendants<ItemsStackPanel>(list).FirstOrDefault();
                cachedScrollViewer ??= FindDescendants<ScrollViewer>(list).FirstOrDefault();
                // ViewportWidth excludes the vertical scrollbar's reserved
                // space; use the realized panel during the first measure.
                double realizedWidth = cachedScrollViewer is { ViewportWidth: > 0 }
                    ? cachedScrollViewer.ViewportWidth
                    : cachedItemsPanel?.ActualWidth ?? 0;
                if (cachedItemsPanel is not null && realizedWidth > 0)
                {
                    var panelOrigin = cachedItemsPanel.TransformToVisual(trackTableHost).TransformPoint(new Point(0, 0));
                    double leftInset = Math.Max(0, panelOrigin.X);
                    double rightInset = Math.Max(0, list.ActualWidth - realizedWidth - leftInset);
                    if (!double.IsNaN(trackHeader.Width))
                        trackHeader.Width = double.NaN;
                    if (Math.Abs(trackHeader.Margin.Left - leftInset) > .25
                        || Math.Abs(trackHeader.Margin.Right - rightInset) > .25)
                        trackHeader.Margin = new Thickness(leftInset, 0, rightInset, 0);
                    // Realized width only: pixel widths must sum to the actual
                    // viewport (the old +164 collapsed-equivalent could exceed it).
                    // Flex-only at settle too: Album/Genres/Year never snap at
                    // drawer end. Full redistribution is reserved for initial
                    // load, show/hide, drag-resize commits, and overflow
                    // threshold crossings (handled inside TrackTableState).
                    effectiveTableState?.SetViewportWidth(realizedWidth, flexOnly: true);
                }
            }
            _trackHeaderSyncs.AddOrUpdate(list, SyncTrackHeaderViewport);
            _trackHeaderChannel.AddOrUpdate(list, new TrackHeaderChannel { Header = trackHeader!, Table = effectiveTableState! });
            list.SizeChanged += (_, _) => SyncTrackHeaderViewport();
            list.Loaded += (_, _) =>
            {
                Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()?.TryEnqueue(SyncTrackHeaderViewport);
                if (!panelEventsHooked)
                {
                    var itemsPanel = FindDescendants<ItemsStackPanel>(list).FirstOrDefault();
                    if (itemsPanel is not null)
                    {
                        panelEventsHooked = true;
                        itemsPanel.SizeChanged += (_, _) => SyncTrackHeaderViewport();
                    }
                    if (effectiveTableState is not null)
                    {
                        foreach (var scrollViewer in FindDescendants<ScrollViewer>(list))
                            scrollViewer.ViewChanged += (_, _) => effectiveTableState.ClearSelection();
                    }
                }
            };
        }
        // Assemble the table host fully (list + empty states), then wrap it in
        // the adaptive outer frame exactly once before mounting.
        if (trackTableHost is not null && trackHeader is not null && effectiveTableState is not null)
        {
            Grid.SetRow(list, 1);
            trackTableHost.Children.Add(list);
            if (emptyStateCard is not null)
            {
                Grid.SetRow(emptyStateCard, 1);
                trackTableHost.Children.Add(emptyStateCard);
            }
            Grid.SetRow(searchEmptyStateCard, 1);
            trackTableHost.Children.Add(searchEmptyStateCard);
            // No fixed spacer below the frame: it permanently cut 12px off
            // the scrollable viewport above the MiniPlayer.
            UIElement tableMount = trackTableHost;
            if (tableFrame is { } frame)
            {
                frame.Child = trackTableHost;
                tableMount = frame;
            }
            if (detailContentHost is not null)
                detailContentHost.Children.Add(tableMount);
            else if (playlistDetailTrackHost is not null)
                playlistDetailTrackHost.Children.Add(tableMount);
            else if (genreDetailTrackHost is not null)
                genreDetailTrackHost.Children.Add(tableMount);
            else
                page.Children.Add(tableMount);
        }
        else
        {
            listHost = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            listHost.Children.Add(list);
            if (emptyStateCard is not null)
                listHost.Children.Add(emptyStateCard);
            listHost.Children.Add(searchEmptyStateCard);
            if (detailContentHost is not null)
                detailContentHost.Children.Add(listHost);
            else if (playlistDetailTrackHost is not null)
                playlistDetailTrackHost.Children.Add(listHost);
            else if (genreDetailTrackHost is not null)
                genreDetailTrackHost.Children.Add(listHost);
            else
                page.Children.Add(listHost);
        }

        UpdateEmptyState();

        _routeSearchApply[searchKey] = query =>
        {
            _routeSearch[searchKey] = query;
            RefreshCurrentRows();
        };
        _routeRefresh[searchKey] = () =>
        {
            sortByTableColumn = false;
            RefreshCurrentRows();
        };
        if (_routeSearch.TryGetValue(searchKey, out string? query)) filter.Text = query;
        if (!string.IsNullOrWhiteSpace(filter.Text))
            RefreshCurrentRows();
        filter.TextChanged += (_, _) =>
        {
            _routeSearchApply[searchKey](filter.Text);
        };
        page.Loaded += (_, _) =>
        {
            ResizeCurrentRouteList();
            if (cardGrid)
            {
                // First switch to Grid View: finish layout and compute the card
                // slot sizes before the frame renders, so cards appear at their
                // final size with no jump/flicker.
                list.UpdateLayout();
                UpdateCollectionGridLayout(list, state);
            }
        };
        if (state.Page == "playlists") AddPlaylistContextMenu(list);
        if ((state.Page == "library" && state.Tab == "folders") || state.Page is "folders" or "folder_detail") AddFolderContextMenu(list);
        if (genreDetailRoot is not null)
        {
            genreDetailRoot.Loaded += (_, _) => ResizeCurrentRouteList();
            return genreDetailRoot;
        }
        if (playlistDetailRoot is not null)
        {
            playlistDetailRoot.Loaded += (_, _) => ResizeCurrentRouteList();
            return playlistDetailRoot;
        }
        if (detailPageRoot is not null)
        {
            detailPageRoot.Loaded += (_, _) => ResizeCurrentRouteList();
            return detailPageRoot;
        }
        // Folders pages: no spacer row between the breadcrumb and the content
        // below it â€” the breadcrumb's own bottom margin (10px incl. the card's
        // 6px top margin in grid view) is the entire gap. (The temporary
        // StackPanel's Spacing never applies here: children are reparented
        // into these wrapper grids, whose 12px spacer row was the extra gap.)
        bool foldersPage = state.Page is "folders" or "folder_detail" || (state.Page == "library" && state.Tab == "folders");
        if (trackTable)
        {
            var trackPage = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
            bool hasVisibleChild = false;
            foreach (UIElement child in page.Children.ToArray())
            {
                // WinUI elements may have only one visual parent. Detach from
                // the temporary StackPanel before moving into the final Grid.
                page.Children.Remove(child);
                if (child.Visibility == Visibility.Collapsed) continue;
                if (hasVisibleChild) trackPage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(foldersPage ? 0 : 12) });
                bool isTrackRegion = ReferenceEquals(child, trackTableHost)
                    || ReferenceEquals(child, listHost)
                    || ReferenceEquals(child, tableFrame);
                trackPage.RowDefinitions.Add(new RowDefinition { Height = isTrackRegion ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
                Grid.SetRow((FrameworkElement)child, trackPage.RowDefinitions.Count - 1);
                trackPage.Children.Add(child);
                hasVisibleChild = true;
            }
            trackPage.Loaded += (_, _) => ResizeCurrentRouteList();
            return trackPage;
        }

        var contentPage = new Grid { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        bool hasVisibleContent = false;
        foreach (UIElement child in page.Children.ToArray())
        {
            page.Children.Remove(child);
            if (child.Visibility == Visibility.Collapsed) continue;
            if (hasVisibleContent) contentPage.RowDefinitions.Add(new RowDefinition { Height = new GridLength(foldersPage ? 0 : 12) });
            // The table host (header + list) is a list region too: library
            // Folders surfaces (root AND drill) host their list inside
            // trackTableHost while trackTable is false, so they take this
            // contentPage path. The mounted element is tableFrame (the
            // adaptive Border wrapping trackTableHost), so it must match
            // too: an Auto row gives the list infinite height, killing
            // scrolling and virtualization and realizing every item.
            bool isListRegion = ReferenceEquals(child, listHost)
                || ReferenceEquals(child, trackTableHost)
                || ReferenceEquals(child, tableFrame);
            contentPage.RowDefinitions.Add(new RowDefinition { Height = isListRegion ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetRow((FrameworkElement)child, contentPage.RowDefinitions.Count - 1);
            contentPage.Children.Add(child);
            hasVisibleContent = true;
        }
        contentPage.Loaded += (_, _) => ResizeCurrentRouteList();
        return contentPage;
    }

    private static (string Title, string Subtitle, string Glyph)? GetEmptyState(NavigationState state)
    {
        if (IsFoldersTabDrill(state))
            return ("This folder is empty", "Add music to this folder or choose another folder.", "\uE8B7");
        const string addMusic = "Click '+' in Folders to add your music.";
        return state.Page switch
        {
            "folders" => ("No folders yet", "Click '+' to add a folder to your library.", "\uE8B7"),
            "library" => state.Tab switch
            {
                "songs" => ("No music found", addMusic, "\uE189"),
                "artists" => ("No artists found", addMusic, "\uE77B"),
                "albums" => ("No albums found", addMusic, "\uE8D6"),
                "genres" => ("No genres found", addMusic, "\uE8D6"),
                "folders" => ("No folders yet", "Click '+' to add a folder to your library.", "\uE8B7"),
                _ => null
            },
            "favorites" => ("No favorites yet", "Tap the heart on any track to save it here.", "\uEB51"),
            "recent" => ("No recent plays yet", "Play any track and it will appear here.", "\uE823"),
            "recent_add" => ("No recent additions", "Tracks you add to your library will appear here.", "\uE8D7"),
            "most_played" => ("No tracks played yet", "Play music to start building your most-played list.", "\uE768"),
            "playlists" => ("No playlists yet", "Create a playlist to organize your music.", "\uE8A5"),
            "playlist_detail" => ("Playlist is empty", "Add songs from the library using the three-dot menu on any track.", "\uE8A5"),
            "artist_detail" when state.DetailTab == "albums" => ("No albums found", "Albums by this artist will appear here.", "\uE8D6"),
            "artist_detail" => ("No tracks found", "Tracks by this artist will appear here.", "\uE77B"),
            "album_detail" => ("No tracks found", "Tracks from this album will appear here.", "\uE8D6"),
            "genre_detail" => ("No tracks found", "Tracks in this genre will appear here.", "\uE8D6"),
            "folder_detail" => ("This folder is empty", "Add music to this folder or choose another folder.", "\uE8B7"),
            "hidden_files" => ("No hidden tracks", "Hidden tracks will appear here.", "\uE8B7"),
            _ => null
        };
    }

    private static Border CreateEmptyStateCard(string title, string subtitle, string glyph,
        string? actionText = null, RoutedEventHandler? action = null)
    {
        var foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Windows.UI.Color.FromArgb(0xF5, 255, 255, 255));
        var subtitleForeground = new Microsoft.UI.Xaml.Media.SolidColorBrush(
            Windows.UI.Color.FromArgb(0xA8, 255, 255, 255));
        var badge = new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(32),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0x1A, 255, 255, 255)),
            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0x22, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new FontIcon
            {
                Glyph = glyph,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"),
                FontSize = 24,
                Foreground = foreground,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(badge);
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 19,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = foreground,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340,
            Margin = new Thickness(0, 20, 0, 0)
        });
        content.Children.Add(new TextBlock
        {
            Text = subtitle,
            FontSize = 13,
            Foreground = subtitleForeground,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340,
            Margin = new Thickness(0, 8, 0, 0)
        });
        if (!string.IsNullOrEmpty(actionText))
        {
            var pillContent = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 8
            };
            pillContent.Children.Add(new FontIcon
            {
                Glyph = "\uE710",
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"),
                FontSize = 13,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 124, 196, 255)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0)
            });
            pillContent.Children.Add(new TextBlock
            {
                Text = actionText,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.White),
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 1.5)
            });
            var pill = new Button
            {
                Content = pillContent,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 16, 0, 4),
                IsEnabled = true,
                IsHitTestVisible = true,
                Style = (Style)Application.Current.Resources["AddActionPillButtonStyle"]
            };
            if (action is not null) pill.Click += action;
            // Same hover/press animation as the toolbar pills; without this
            // the empty-state button looked inert even when it was hittable.
            AddActionPillButtonBehavior.Attach(pill);
            content.Children.Add(pill);
        }
        return new Border
        {
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0x22, 0x0E, 0x14, 0x1B)),
            BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                Windows.UI.Color.FromArgb(0x26, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(20),
            Padding = new Thickness(40, 32, 40, 32),
            MinWidth = 380,
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            // An action pill must stay clickable; only text-only cards are
            // hit-test transparent so they can never block the views behind.
            IsHitTestVisible = actionText is null,
            Child = content
        };
    }

    private void AnimateCollectionGridCard(ListViewItem container, NavigationState state, bool hovered)
    {
        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool iconGrid = state.Page == "library" && state.Tab == "genres";
        string cardName = songGrid ? "TrackCard" : artistGrid ? "ArtistCardRoot" : iconGrid ? "GenreCardRoot" : "CollectionCardRoot";
        var card = FindNamedDescendant<FrameworkElement>(container, cardName)
            ?? FindNamedDescendant<FrameworkElement>(container, "TrackCard");
        if (card is null)
            return;

        // Unified hover: the ENTIRE card scales as one unit around its
        // center so border, artwork, icon and text stay locked together.
        AnimateGridCardScale(card, hovered ? 1.03f : 1f, fromReflow: false);
    }

    private static FrameworkElement? ResolveGridCardScaleLayer(FrameworkElement card) =>
        FindNamedDescendant<FrameworkElement>(card, "CardBackground")
        ?? FindNamedDescendant<FrameworkElement>(card, "CardArtworkHost")
        ?? FindNamedDescendant<FrameworkElement>(card, "TrackArtwork")
        ?? FindNamedDescendant<FrameworkElement>(card, "GenreArtwork");

    private void AnimateCollectionGridCardPress(ListViewItem container, NavigationState state, bool pressed)
    {
        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool iconGrid = state.Page == "library" && state.Tab == "genres";
        string cardName = songGrid ? "TrackCard" : artistGrid ? "ArtistCardRoot" : iconGrid ? "GenreCardRoot" : "CollectionCardRoot";
        var card = FindNamedDescendant<FrameworkElement>(container, cardName)
            ?? FindNamedDescendant<FrameworkElement>(container, "TrackCard");
        if (card is null || IsHeroTransitionActiveOrSettling()) return;
        bool hovered = _gridCardSizing.GetValue(container, _ => new GridCardSizingState()).IsHovered;
        AnimateGridCardScale(card, pressed ? 0.985f : hovered ? 1.03f : 1f, fromReflow: false);
    }

    private void AnimateGridCardScale(FrameworkElement card, float targetScale, bool fromReflow)
        => StartUnifiedScale(card, targetScale, TimeSpan.FromMilliseconds(200), fromReflow);

    /// <summary>Unified root scale (1.03 hover / 0.985 press / 1.0 leave) via a
    /// XAML Storyboard animating (RenderTransform).(ScaleTransform.ScaleX/Y)
    /// with EnableDependentAnimation - the vector card and text are scaled
    /// directly instead of stretching a rasterized composition snapshot.
    /// RenderTransformOrigin is 0.5,0.5 and the leave animation snaps to
    /// exact 1.0 on completion.</summary>
    private void StartUnifiedScale(FrameworkElement element, float targetScale, TimeSpan duration, bool fromReflow = false)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;
        if (element.RenderTransform is not ScaleTransform)
        {
            element.RenderTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
            element.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var state = _hoverScales.GetValue(element, CreateHoverScaleState);
        state.Storyboard.Stop();
        if (fromReflow) state.LastTarget = 0.985f;
        state.Transform.ScaleX = state.LastTarget;
        state.Transform.ScaleY = state.LastTarget;
        state.X.From = state.LastTarget;
        state.X.To = targetScale;
        state.Y.From = state.LastTarget;
        state.Y.To = targetScale;
        state.LastTarget = targetScale;
        state.Storyboard.Begin();
    }

    private HoverScaleState CreateHoverScaleState(FrameworkElement element)
    {
        var transform = (ScaleTransform)element.RenderTransform;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = new Duration(TimeSpan.FromMilliseconds(200));
        var x = new DoubleAnimation { Duration = duration, EasingFunction = ease, EnableDependentAnimation = true };
        var y = new DoubleAnimation { Duration = duration, EasingFunction = ease, EnableDependentAnimation = true };
        var storyboard = new Storyboard();
        storyboard.Children.Add(x);
        storyboard.Children.Add(y);
        Storyboard.SetTarget(x, transform);
        Storyboard.SetTargetProperty(x, "ScaleX");
        Storyboard.SetTarget(y, transform);
        Storyboard.SetTargetProperty(y, "ScaleY");
        var state = new HoverScaleState { Transform = transform, Storyboard = storyboard, X = x, Y = y };
        storyboard.Completed += (_, _) =>
        {
            if (Math.Abs(state.LastTarget - 1f) >= 0.001f) return;
            // Exact snap: no residual fractional scale keeps text soft.
            state.Transform.ScaleX = 1;
            state.Transform.ScaleY = 1;
            state.Storyboard.Stop();
        };
        return state;
    }

    private static void PrewarmGridCardVisual(ListViewItem container, NavigationState state)
    {
        bool songGrid = IsTrackGrid(state);
        bool artistGrid = state.Page == "library" && state.Tab == "artists";
        bool iconGrid = state.Page == "library" && state.Tab == "genres";
        string cardName = songGrid ? "TrackCard" : artistGrid ? "ArtistCardRoot" : iconGrid ? "GenreCardRoot" : "CollectionCardRoot";
        var card = FindNamedDescendant<FrameworkElement>(container, cardName)
            ?? FindNamedDescendant<FrameworkElement>(container, "TrackCard");
        if (card is null)
            return;
        var visual = ElementCompositionPreview.GetElementVisual(card);
        visual.Scale = Vector3.One;
    }

    private void AnimateGridCardReflow(FrameworkElement card, bool hovered)
    {
        // Reflow re-applies hover state after resize on the whole card.
        if (IsHeroTransitionActiveOrSettling())
        {
            var visual = ElementCompositionPreview.GetElementVisual(card);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            return;
        }
        AnimateGridCardScale(card, hovered ? 1.03f : 1f, fromReflow: true);
    }

    private bool IsHeroTransitionActiveOrSettling() =>
        _heroTransitionPending
        || _heroAnimationStarted
        || Environment.TickCount64 < _heroSuppressHoverUntilTick;

    private static void ResetGridCardScaleImmediate(ListViewItem container)
    {
        foreach (string name in new[] { "ArtistCardRoot", "CollectionCardRoot", "TrackCard", "GenreCardRoot" })
        {
            if (FindNamedDescendant<FrameworkElement>(container, name) is not { } card) continue;
            Canvas.SetZIndex(card, 0);
            var visual = ElementCompositionPreview.GetElementVisual(card);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            if (ResolveGridCardScaleLayer(card) is { } layer)
            {
                var layerVisual = ElementCompositionPreview.GetElementVisual(layer);
                layerVisual.StopAnimation("Scale");
                layerVisual.Scale = Vector3.One;
            }
        }
    }

    private Grid CreateTrackTableHeader(TrackTableState table, Action refreshRows, ListView list)
    {
        // Adaptive header: background scrim (0.22 * k), bottom rule (0.18 * k)
        var grid = new Grid
        {
            Height = 38,
            Margin = new Thickness(0),
            Padding = new Thickness(0),
            ColumnSpacing = 0,
            // The scrim is a rounded Border child (added below), not the
            // Grid's own square background.
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
            // Stretch (not Left): the star/pixel columns must distribute over
            // the exact usable width the rows get, or every divider drifts.
            HorizontalAlignment = HorizontalAlignment.Stretch,
            // Same per-grid rounding as TrackTableRow.TrackRowGrid.
            UseLayoutRounding = true
        };
        var headerBottomEdge = new Border
        {
            BorderBrush = Controls.AdaptiveTableSurface.CreateHeaderBottomRuleBrush(),
            BorderThickness = new Thickness(0, 0, 0, 1),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false
        };
        Grid.SetColumnSpan(headerBottomEdge, table.Columns.Count + 2);
        grid.Children.Add(headerBottomEdge);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        foreach (var column in table.Columns)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = column.GridWidth, MinWidth = column.EffectiveMinWidth });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });

        // Header scrim as a rounded Border (a Grid cannot round its own
        // background): matches the frame's top corners (11 = 12 minus the
        // 1px hairline), sharp top-right on All Songs, flat at k = 0. The
        // left edge is flush with the frame (no margin/inset anywhere).
        bool roundTopRightHeader = list.Tag is NavigationState headerState && headerState.Page != "library";
        var scrimHost = new Border
        {
            CornerRadius = Controls.AdaptiveTableSurface.HasAdaptiveContrast
                ? new CornerRadius(11, roundTopRightHeader ? 11 : 0, 0, 0)
                : new CornerRadius(0),
            BorderBrush = Controls.AdaptiveTableSurface.CreateTableOuterBorderBrush(),
            BorderThickness = new Thickness(0),
            Background = Controls.AdaptiveTableSurface.CreateHeaderScrimBrush()
        };
        Grid.SetColumnSpan(scrimHost, table.Columns.Count + 2);
        Canvas.SetZIndex(scrimHost, -1); // behind separators, labels and controls
        grid.Children.Add(scrimHost);

        var headerCells = new List<(Button Button, Button Hide, TrackTableColumn Column, Grid Cell)>();
        var resizeHandles = new List<(ColumnResizeHandle Handle, TrackTableColumn Column, int Index)>();
        // Realized rows are snapshotted once per drag instead of walking the
        // whole visual tree on every rendering frame (the old path re-found
        // hundreds of descendants per pointer frame and set widths on each).
        // Virtualization guarantees this list is only the visible rows.
        List<TrackTableRow>? resizingRows = null;
        IEnumerable<TrackTableRow> RowsForLiveUpdate() =>
            resizingRows ?? FindDescendants<TrackTableRow>(list);
        void ApplyLiveWidths()
        {
            for (int columnIndex = 0; columnIndex < table.Columns.Count; columnIndex++)
            {
                var column = table.Columns[columnIndex];
                var definition = grid.ColumnDefinitions[columnIndex + 1];
                if (!definition.Width.Equals(column.GridWidth)) definition.Width = column.GridWidth;
                if (Math.Abs(definition.MinWidth - column.EffectiveMinWidth) > .01)
                    definition.MinWidth = column.EffectiveMinWidth;
            }
            foreach (var row in RowsForLiveUpdate())
                row.ApplyLiveColumnWidths();
        }
        // The header must follow the table state exactly like the rows do:
        // viewport recalculations (scrollbar appear/disappear, window resize,
        // drawer settle) and committed resizes change GridWidth at runtime,
        // and without this the header kept its creation-time widths while
        // rows got the new ones -> a few-pixel divider drift that vanished
        // only after a restart. Loaded/Unloaded manage the subscription so
        // cached route views never leak handlers.
        void OnTableStateChanged(object? sender, EventArgs e) => ApplyLiveWidths();
        grid.Loaded += (_, _) =>
        {
            table.Changed -= OnTableStateChanged;
            table.Changed += OnTableStateChanged;
            ApplyLiveWidths(); // latest widths on (re)attach, not creation-time ones
        };
        grid.Unloaded += (_, _) => table.Changed -= OnTableStateChanged;
        double lastHeaderWidth = double.NaN;
        grid.SizeChanged += (_, e) =>
        {
            // WinUI has no WidthChanged flag: compare with the last width.
            if (Math.Abs(e.NewSize.Width - lastHeaderWidth) < .01) return;
            lastHeaderWidth = e.NewSize.Width;
            // Mid-drag the two-column live path owns width updates; a full
            // table apply here would be redundant work on the same frame.
            // Mid-drawer the live spacer sync (SyncTrackHeaderViewport via
            // list SizeChanged) already tracks the viewport per frame - a
            // second full apply here would duplicate that work per frame.
            if (resizingRows is not null || _isDrawerTransitionActive) return;
            ApplyLiveWidths(); // header width changed -> push exact widths to realized rows
        };
        var artworkMark = new Grid { Width = 15, Height = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var artworkMarkStroke = new Microsoft.UI.Xaml.Shapes.Ellipse { Stroke = Controls.AdaptiveTableSurface.CreateHeaderArtworkMarkBrush(), StrokeThickness = 1, Width = 13, Height = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var artworkMarkFill = new Microsoft.UI.Xaml.Shapes.Ellipse { Fill = Controls.AdaptiveTableSurface.CreateHeaderArtworkMarkBrush(), Width = 4, Height = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        artworkMark.Children.Add(artworkMarkStroke);
        artworkMark.Children.Add(artworkMarkFill);
        ToolTipService.SetToolTip(artworkMark, "Cover / Artwork");
        var artworkSeparator = new Border
        {
            BorderBrush = Controls.AdaptiveTableSurface.CreateHeaderColumnRuleBrush(),
            BorderThickness = new Thickness(0, 0, 1, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsHitTestVisible = false
        };
        Grid.SetColumn(artworkSeparator, 0);
        grid.Children.Add(artworkSeparator);
        Grid.SetColumn(artworkMark, 0);
        grid.Children.Add(artworkMark);
        var columnSeparators = new List<Border>();
        Button? columnsButton = null; // assigned after the loop (never drag-translated)

        for (int i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            var separator = new Border
            {
                Tag = "separator:" + column.Key,
                BorderBrush = Controls.AdaptiveTableSurface.CreateHeaderColumnRuleBrush(),
                BorderThickness = new Thickness(0, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                IsHitTestVisible = false
            };
            columnSeparators.Add(separator);
            Grid.SetColumn(separator, i + 1);
            grid.Children.Add(separator);
            var cell = new Grid { VerticalAlignment = VerticalAlignment.Center, Height = 38, Padding = new Thickness(0), Margin = new Thickness(0) };
            cell.Tag = "header:" + column.Key;
            var label = new TextBlock
            {
                Text = column.Title,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(14, 0, 14, 0),
                Foreground = GetBrush("APK.ToolbarForeground"),
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                // WinUI text metrics sit the glyphs ~1px below the line-box
                // center; nudge up so caps are optically dead-center.
                RenderTransform = new Microsoft.UI.Xaml.Media.TranslateTransform { Y = -1 }
            };
            var button = new Button
            {
                Content = label,
                Tag = column.Key,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Height = 38,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center,
                Foreground = GetBrush("APK.ToolbarForeground"),
                FontSize = 12.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Padding = new Thickness(0),
                MinWidth = 0,
                MinHeight = 0,
                Template = (ControlTemplate)RootGrid.Resources["TrackHeaderButtonTemplate"]
            };
            button.Click += (_, _) =>
            {
                table.ToggleActiveColumn(table.Columns.IndexOf(column));
            };
            ToolTipService.SetToolTip(button, "Click to select or deselect this column");
            cell.Children.Add(button);
            // Symmetric vector x glyph: two 12.7x1.6 bars rotated +/-45deg in a
            // 9x9 box - endpoints land exactly on the box corners, crossing at
            // the exact circle center (11,11). No font glyph/baseline offsets.
            var glyphBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF));
            var hideGlyph = new Grid { Width = 10, Height = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            foreach (double angle in new[] { 45.0, -45.0 })
            {
                var bar = new Microsoft.UI.Xaml.Shapes.Rectangle { Width = 9.9, Height = 1.5, Fill = glyphBrush, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                bar.RenderTransform = new Microsoft.UI.Xaml.Media.RotateTransform { Angle = angle, CenterX = 4.95, CenterY = 0.75 };
                hideGlyph.Children.Add(bar);
            }
            var hide = new Button { Content = hideGlyph, Width = 24, Height = 24, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new Microsoft.UI.Xaml.CornerRadius(12), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0), Visibility = Visibility.Collapsed, Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent), BorderThickness = new Thickness(1) };
            var hideIdleGlyph = Windows.UI.Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);
            var hideHoverBgBrush = Controls.AdaptiveTableSurface.CreateHeaderHideHoverBrush();
            var hideHoverBorderBrush = Controls.AdaptiveTableSurface.CreateHeaderHideHoverBorderBrush();
            var hidePressedBgBrush = Controls.AdaptiveTableSurface.CreateHeaderHidePressedBrush();
            var hidePressedBorderBrush = Controls.AdaptiveTableSurface.CreateHeaderHidePressedBorderBrush();

            hide.PointerEntered += (_, _) =>
            {
                hide.Background = hideHoverBgBrush;
                hide.BorderBrush = hideHoverBorderBrush;
                glyphBrush.Color = Colors.White;
            };
            hide.PointerPressed += (_, _) =>
            {
                hide.Background = hidePressedBgBrush;
                hide.BorderBrush = hidePressedBorderBrush;
                glyphBrush.Color = Colors.White;
            };
            hide.PointerReleased += (_, args) =>
            {
                var pos = args.GetCurrentPoint(hide).Position;
                bool stillOver = pos.X >= 0 && pos.X <= hide.Width && pos.Y >= 0 && pos.Y <= hide.Height;
                hide.Background = stillOver ? hideHoverBgBrush : new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
                hide.BorderBrush = stillOver ? hideHoverBorderBrush : new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
                glyphBrush.Color = stillOver ? Colors.White : hideIdleGlyph;
            };
            hide.PointerExited += (_, _) =>
            {
                hide.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
                hide.BorderBrush = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
                glyphBrush.Color = hideIdleGlyph;
            };
            ToolTipService.SetToolTip(hide, $"Hide the {column.Title} column");
            hide.Click += (_, _) => table.SetColumnVisible(column.Key, false);
            var cellHoverBrush = Controls.AdaptiveTableSurface.CreateHeaderCellHoverBrush();
            cell.PointerEntered += (_, _) =>
            {
                cell.Background = cellHoverBrush;
            };
            cell.PointerExited += (_, _) =>
            {
                cell.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
            };
            cell.Children.Add(hide);
            Grid.SetColumn(cell, i + 1);
            grid.Children.Add(cell);
            headerCells.Add((button, hide, column, cell));

            if (i > 0)
            {
                var resize = new ColumnResizeHandle
                {
                    Tag = "resize:" + column.Key,
                    Width = 24,
                    Height = 22,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(-12, 0, 0, -11),
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent)
                };
                ToolTipService.SetToolTip(resize, "Drag to resize columns");
                double dragStartX = 0;
                double initialLeftWidth = 0;
                double initialRightWidth = 0;
                double minDelta = 0;
                double maxDelta = 0;
                int resizingBoundary = -1;
                int resizingLeftColumn = -1;
                double pendingDelta = 0;
                double lastAppliedDelta = double.NaN;
                bool resizeCommitted = false;
                bool listHitTestOriginal = true;
                // WPF-style live column drag, single mechanism: real
                // ColumnDefinition.Width layout applied DIRECTLY in
                // PointerMoved (exactly like WPF's OnHandleDragDelta), on the
                // header grid and each snapshot row. No Composition
                // Translation, no InsetClip, no MaxWidth caps, no
                // CompositionTarget.Rendering indirection - ellipsis,
                // x-button position, and dividers all come natively from
                // XAML layout.
                void ApplyDragWidths(int leftColumn, int rightColumn, double delta)
                {
                    // Suppressed per-column notifications: one silent write pair.
                    table.PreviewResizeBoundaryFromStart(leftColumn, rightColumn, delta, initialLeftWidth, initialRightWidth);
                    // Header: only the two boundary definitions, Equals-guarded.
                    ApplyLiveWidthForColumn(leftColumn);
                    ApplyLiveWidthForColumn(rightColumn);
                    // Rows: only the two boundary definitions per row.
                    if (resizingRows is not null)
                        foreach (var row in resizingRows)
                            row.ApplyLiveResizeWidths(leftColumn, rightColumn);
                }
                void ApplyLiveWidthForColumn(int columnIndex)
                {
                    if (columnIndex < 0 || columnIndex >= table.Columns.Count) return;
                    var columnWidth = table.Columns[columnIndex].GridWidth;
                    var definition = grid.ColumnDefinitions[columnIndex + 1];
                    // Fast double guard: skip the WinRT/ABI GridLength write
                    // (and the layout invalidation it queues) for
                    // sub-half-pixel changes.
                    if (columnWidth.GridUnitType == GridUnitType.Pixel
                        && definition.Width.GridUnitType == GridUnitType.Pixel
                        && Math.Abs(definition.Width.Value - columnWidth.Value) < 0.5)
                        return;
                    if (!definition.Width.Equals(columnWidth))
                        definition.Width = columnWidth;
                }
                resize.PointerPressed += (_, args) =>
                {
                    resizingBoundary = table.Columns.IndexOf(column);
                    while (resizingBoundary >= 0 && resizingBoundary < table.Columns.Count && !table.Columns[resizingBoundary].IsVisible)
                        resizingBoundary++;
                    resizingLeftColumn = resizingBoundary - 1;
                    while (resizingLeftColumn >= 0 && !table.Columns[resizingLeftColumn].IsVisible)
                        resizingLeftColumn--;
                    if (resizingLeftColumn < 0 || resizingBoundary >= table.Columns.Count) { resizingBoundary = -1; return; }
                    dragStartX = args.GetCurrentPoint(grid).Position.X;
                    initialLeftWidth = grid.ColumnDefinitions[resizingLeftColumn + 1].ActualWidth;
                    initialRightWidth = grid.ColumnDefinitions[resizingBoundary + 1].ActualWidth;
                    minDelta = table.Columns[resizingLeftColumn].MinWidth - initialLeftWidth;
                    maxDelta = initialRightWidth - table.Columns[resizingBoundary].MinWidth;
                    if (maxDelta < minDelta) minDelta = maxDelta = 0;
                    var actualWidths = new double[table.Columns.Count];
                    for (int colIndex = 0; colIndex < actualWidths.Length; colIndex++)
                        actualWidths[colIndex] = grid.ColumnDefinitions[colIndex + 1].ActualWidth;
                    table.BeginResize(actualWidths);
                    resizingRows = FindDescendants<TrackTableRow>(list).ToList(); // one snapshot per drag
                    pendingDelta = 0;
                    lastAppliedDelta = double.NaN;
                    resizeCommitted = false;
                    // No row hover/hit-testing while dragging: WinUI otherwise
                    // runs PointerOver hit tests across all realized rows on
                    // every frame of the drag.
                    listHitTestOriginal = list.IsHitTestVisible;
                    list.IsHitTestVisible = false;
                    resize.CapturePointer(args.Pointer);
                    args.Handled = true;
                };
                resize.PointerMoved += (_, args) =>
                {
                    if (resizingBoundary < 0) return;
                    var point = args.GetCurrentPoint(grid); // single hit-test per move
                    if (!point.Properties.IsLeftButtonPressed) return;
                    // Direct delta path, exactly like WPF's OnHandleDragDelta:
                    // preview the pair and write only the two changed
                    // ColumnDefinition widths (header + snapshot rows).
                    pendingDelta = Math.Clamp(point.Position.X - dragStartX, minDelta, maxDelta);
                    // 1px delta threshold: skip redundant sub-pixel layout
                    // passes from high-polling-rate mice.
                    if (!double.IsNaN(lastAppliedDelta) && Math.Abs(pendingDelta - lastAppliedDelta) < 1.0)
                        return;
                    lastAppliedDelta = pendingDelta;
                    ApplyDragWidths(resizingLeftColumn, resizingBoundary, pendingDelta);
                };
                resize.PointerReleased += (_, args) =>
                {
                    if (resizingBoundary >= 0)
                    {
                        pendingDelta = Math.Clamp(args.GetCurrentPoint(grid).Position.X - dragStartX, minDelta, maxDelta);
                        // Single commit pass: exact pixel widths applied once.
                        table.ResizeBoundaryFromStart(resizingLeftColumn, resizingBoundary, pendingDelta, initialLeftWidth, initialRightWidth);
                        // Mark committed and clear active state BEFORE releasing
                        // capture: PointerCaptureLost fires re-entrantly from
                        // ReleasePointerCapture and must never revert this.
                        resizeCommitted = true;
                        resizingBoundary = -1;
                        resizingLeftColumn = -1;
                        resizingRows = null;
                        list.IsHitTestVisible = listHitTestOriginal;
                        table.EndResize();
                        resize.ReleasePointerCapture(args.Pointer);
                    }
                    args.Handled = true;
                };
                resize.PointerCaptureLost += (_, _) =>
                {
                    // Already committed on release (or already canceled): never revert.
                    if (resizeCommitted || resizingBoundary < 0) return;
                    // Revert the preview to the drag-start widths in one pass.
                    table.PreviewResizeBoundaryFromStart(resizingLeftColumn, resizingBoundary, 0, initialLeftWidth, initialRightWidth);
                    ApplyLiveWidthForColumn(resizingLeftColumn);
                    ApplyLiveWidthForColumn(resizingBoundary);
                    if (resizingRows is not null)
                        foreach (var row in resizingRows)
                            row.ApplyLiveResizeWidths(resizingLeftColumn, resizingBoundary);
                    resizingBoundary = -1;
                    resizingLeftColumn = -1;
                    resizingRows = null;
                    list.IsHitTestVisible = listHitTestOriginal;
                    table.EndResize();
                };
                resize.PointerCanceled += (_, args) =>
                {
                    if (resizingBoundary >= 0)
                    {
                        // Revert the preview to the drag-start widths in one pass.
                        table.PreviewResizeBoundaryFromStart(resizingLeftColumn, resizingBoundary, 0, initialLeftWidth, initialRightWidth);
                        ApplyLiveWidthForColumn(resizingLeftColumn);
                        ApplyLiveWidthForColumn(resizingBoundary);
                        if (resizingRows is not null)
                            foreach (var row in resizingRows)
                                row.ApplyLiveResizeWidths(resizingLeftColumn, resizingBoundary);
                        resizingBoundary = -1;
                        resizingLeftColumn = -1;
                        resizingRows = null;
                        list.IsHitTestVisible = listHitTestOriginal;
                        table.EndResize();
                        resize.ReleasePointerCapture(args.Pointer);
                    }
                    args.Handled = true;
                };
                Grid.SetColumn(resize, i + 1);
                grid.Children.Add(resize);
                resizeHandles.Add((resize, column, i));
            }
        }

        // Adaptive brushes are re-pulled on every k change and applied
        // immediately at creation, so a header can never stay stuck on a
        // stale startup k (the restart-to-restart dark/not-dark race).
        // Declared after all referenced elements exist.
        void ApplyAdaptiveHeaderBrushes()
        {
            scrimHost.CornerRadius = Controls.AdaptiveTableSurface.HasAdaptiveContrast
                ? new CornerRadius(11, roundTopRightHeader ? 11 : 0, 0, 0)
                : new CornerRadius(0);
            scrimHost.Background = Controls.AdaptiveTableSurface.CreateHeaderScrimBrush();
            // Header carries the top/side hairlines itself (bounded to 38px);
            // the bottom edge keeps its separate rule below.
            scrimHost.BorderThickness = Controls.AdaptiveTableSurface.HasAdaptiveContrast
                ? new Thickness(1, 1, 1, 0)
                : new Thickness(0);
            headerBottomEdge.BorderBrush = Controls.AdaptiveTableSurface.CreateHeaderBottomRuleBrush();
            artworkSeparator.BorderBrush = Controls.AdaptiveTableSurface.CreateHeaderColumnRuleBrush();
            artworkMarkStroke.Stroke = Controls.AdaptiveTableSurface.CreateHeaderArtworkMarkBrush();
            artworkMarkFill.Fill = Controls.AdaptiveTableSurface.CreateHeaderArtworkMarkBrush();
            foreach (var separator in columnSeparators)
                separator.BorderBrush = Controls.AdaptiveTableSurface.CreateHeaderColumnRuleBrush();
        }
        ApplyAdaptiveHeaderBrushes();
        grid.Loaded += (_, _) =>
        {
            Controls.AdaptiveTableSurface.Changed -= ApplyAdaptiveHeaderBrushes;
            Controls.AdaptiveTableSurface.Changed += ApplyAdaptiveHeaderBrushes;
            ApplyAdaptiveHeaderBrushes();
        };
        grid.Unloaded += (_, _) => Controls.AdaptiveTableSurface.Changed -= ApplyAdaptiveHeaderBrushes;

        // No divider before the ||| column: the last visible data column flows
        // straight into it (per-column separators hide after the last visible one).

        columnsButton = new Button
        {
            Content = (Microsoft.UI.Xaml.Shapes.Path)Microsoft.UI.Xaml.Markup.XamlReader.Load("<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"M5,5 L5,19 M12,5 L12,19 M19,5 L19,19\" Stroke=\"#C8FFFFFF\" StrokeThickness=\"1.5\" StrokeStartLineCap=\"Round\" StrokeEndLineCap=\"Round\" Width=\"15\" Height=\"15\" Stretch=\"Uniform\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" />"),
            // Fill the whole header cell: the hover/pressed halo is the button
            // background itself, so it must span edge-to-edge with the icon
            // centered - a 30px centered button left a small inner box.
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0)
        };
        columnsButton.PointerEntered += (_, _) => columnsButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x1F, 255, 255, 255));
        columnsButton.PointerExited += (_, _) => columnsButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent);
        columnsButton.PointerPressed += (_, _) => columnsButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x2E, 255, 255, 255));
        columnsButton.PointerReleased += (_, _) => columnsButton.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(columnsButton.IsPointerOver ? Windows.UI.Color.FromArgb(0x1F, 255, 255, 255) : Colors.Transparent);
        ToolTipService.SetToolTip(columnsButton, "Show or hide columns");
        var flyout = new MenuFlyout();
        flyout.Items.Add(new MenuFlyoutItem { Text = "Columns", IsEnabled = false, Icon = MenuIcon("\uE8B5"), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] });
        foreach (var column in table.Columns)
        {
            var toggle = new ToggleMenuFlyoutItem { Text = column.Title, IsChecked = column.IsVisible, Tag = column.Key, Style = (Style)Application.Current.Resources["AlignedToggleMenuFlyoutItemStyle"] };
            toggle.Click += (_, _) => table.SetColumnVisible(column.Key, toggle.IsChecked);
            flyout.Items.Add(toggle);
        }
        flyout.Items.Add(new MenuFlyoutSeparator());
        var restoreColumns = new MenuFlyoutItem { Text = "Restore all", Icon = MenuIcon("\uE72C"), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
        restoreColumns.Click += (_, _) =>
        {
            table.RestoreColumns();
            SyncToggleStates();
        };
        flyout.Items.Add(restoreColumns);
        void SyncToggleStates()
        {
            foreach (var columnItem in flyout.Items.OfType<ToggleMenuFlyoutItem>())
            {
                var column = table.Columns.FirstOrDefault(c => Equals(c.Key, columnItem.Tag));
                if (column is null) continue;
                columnItem.IsChecked = column.IsVisible;
                Microsoft.UI.Xaml.VisualStateManager.GoToState(columnItem, columnItem.IsChecked ? "Checked" : "Unchecked", false);
            }
        }
        // Re-sync check states on every open: IsChecked changed while the flyout
        // is closed does not reliably re-apply the CheckStates visual state.
        flyout.Opening += (_, _) => SyncToggleStates();
        flyout.Opened += (_, _) => SyncToggleStates();
        columnsButton.Flyout = flyout;
        grid.ContextFlyout = flyout;
        Grid.SetColumn(columnsButton, table.Columns.Count + 1);
        grid.Children.Add(columnsButton);

        void ApplyState()
        {
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                var definition = grid.ColumnDefinitions[i + 1];
                if (!definition.Width.Equals(column.GridWidth)) definition.Width = column.GridWidth;
                if (Math.Abs(definition.MinWidth - column.EffectiveMinWidth) > .01)
                    definition.MinWidth = column.EffectiveMinWidth;
                var header = headerCells.First(x => ReferenceEquals(x.Column, column));
                string title = column.Title;
                if (header.Button.Content is TextBlock label)
                {
                    if (!Equals(label.Text, title)) label.Text = title;
                }
                else if (!Equals(header.Button.Content, title)) header.Button.Content = title;
                header.Hide.Visibility = table.ActiveColumn == i ? Visibility.Visible : Visibility.Collapsed;
                var separator = grid.Children.OfType<Border>().FirstOrDefault(child => Equals(child.Tag, "separator:" + column.Key));
                if (separator is not null)
                    separator.Visibility = column.IsVisible ? Visibility.Visible : Visibility.Collapsed;
                var toggle = flyout.Items.OfType<ToggleMenuFlyoutItem>().FirstOrDefault(item => Equals(item.Tag, column.Key));
                if (toggle is not null)
                {
                    toggle.IsChecked = column.IsVisible;
                    Microsoft.UI.Xaml.VisualStateManager.GoToState(toggle, toggle.IsChecked ? "Checked" : "Unchecked", false);
                    bool lastVisible = column.IsVisible && table.VisibleColumnCount <= 1;
                    toggle.IsEnabled = !lastVisible;
                    ToolTipService.SetToolTip(toggle, lastVisible ? "At least one column must remain visible" : null);
                }
            }
            columnsButton.Visibility = table.HasHiddenColumns ? Visibility.Visible : Visibility.Collapsed;
            if (!table.HasHiddenColumns) flyout.Hide();
            foreach (var (handle, _, handleIndex) in resizeHandles)
            {
                bool visible = false;
                if (table.ActiveColumn >= 0 && table.Columns[handleIndex].IsVisible)
                {
                    if (handleIndex == table.ActiveColumn)
                        visible = true;
                    else
                    {
                        for (int next = table.ActiveColumn + 1; next < table.Columns.Count; next++)
                        {
                            if (!table.Columns[next].IsVisible) continue;
                            visible = handleIndex == next;
                            break;
                        }
                    }
                }
                handle.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        table.Changed += (_, _) => ApplyState();
        table.SortChanged += (_, _) => refreshRows();
        ApplyState();
        // Elevate the whole header above the track list: resize handles
        // straddle the header's bottom edge and must render + hit-test on
        // top of the first row, not underneath it.
        Canvas.SetZIndex(grid, 20);
        return grid;
    }

    /// <summary>Case-insensitive search across the fields each row kind
    /// actually shows: display name for collections, and Title / Artist /
    /// Album / Genre for tracks. Null or empty metadata never throws and
    /// never matches.</summary>
    private static bool MatchesSearchQuery(ArtworkNavigationItem item, string query)
    {
        static bool Has(string? text, string needle) =>
            !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.OrdinalIgnoreCase);

        if (Has(item.Title, query) || Has(item.Subtitle, query)) return true;
        return item.Track is { } track
            && (Has(track.Title, query)
                || Has(track.Artist, query)
                || Has(track.Album, query)
                || Has(track.Genre, query));
    }

    private static IReadOnlyList<ArtworkNavigationItem> RefreshTrackRows(
        string query,
        ListView list,
        IReadOnlyList<ArtworkNavigationItem> items,
        TrackTableState? table,
        string sortKey,
        bool descending,
        LibrarySortCollection collection,
        bool sortByTableColumn)
    {
        IEnumerable<ArtworkNavigationItem> filtered = string.IsNullOrWhiteSpace(query)
            ? items
            : items.Where(x => MatchesSearchQuery(x, query));
        IEnumerable<ArtworkNavigationItem> sorted = sortByTableColumn && table is not null
            ? table.Sort(filtered)
            : SortArtworkItems(filtered, collection, sortKey, descending);
        var result = sorted.ToList();
        list.ItemsSource = result;
        return result;
    }

    private static IReadOnlyList<ArtworkNavigationItem> SortArtworkItems(
        IEnumerable<ArtworkNavigationItem> source,
        LibrarySortCollection collection,
        string sortKey,
        bool descending)
    {
        var items = source.ToList();
        if (items.Count < 2) return items;

        if (collection == LibrarySortCollection.Folders && items.All(item => item.Item.Folder is not null))
        {
            var byFolder = items.ToDictionary(item => item.Item.Folder!, item => item, ReferenceComparer<MusicPlayer.Models.FolderItem>.Instance);
            return LibrarySortHelper.SortFolderItems(items.Select(item => item.Item.Folder!).ToList(), sortKey, descending)
                .Select(folder => byFolder[folder])
                .ToList();
        }

        if (items.All(item => item.Track is not null))
        {
            var byTrack = items.ToDictionary(item => item.Track!, item => item, ReferenceComparer<MusicTrack>.Instance);
            return LibrarySortHelper.SortItems(items.Select(item => item.Track!), collection, sortKey, descending)
                .Select(track => byTrack[track])
                .ToList();
        }

        IOrderedEnumerable<ArtworkNavigationItem> fallback = descending
            ? items.OrderByDescending(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
            : items.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase);
        return fallback.ToList();
    }

    private TrackTableState GetTrackTableState(NavigationState state)
    {
        // Track layout changes should retain the same table configuration. Detail
        // routes remain independent so a custom album/artist layout cannot change
        // the Songs or Favorites table.
        // The in-tab drill uses the same per-folder table state as the
        // standalone folder detail (not the Folders root table).
        string key = IsFoldersTabDrill(state) ? $"folder-{state.Key}" : state.Page switch
        {
            "library" => state.Tab == "songs" ? "songs" : $"library-{state.Tab}",
            "album_detail" => $"album-{state.Key}",
            "artist_detail" => $"artist-{state.Key}-{state.DetailTab}",
            "playlist_detail" => $"playlist-{state.Id}",
            "folder_detail" => $"folder-{state.Key}",
            "genre_detail" => $"genre-{state.Key}",
            _ => state.Page
        };
        if (!_trackTables.TryGetValue(key, out var table))
        {
            table = new TrackTableState(key);
            if (state.Page == "playlist_detail"
                && table.Columns.FirstOrDefault(column => column.Key == "Year") is { } yearColumn
                && yearColumn.Weight < 1.2)
                yearColumn.Weight = 1.2;
            _trackTables[key] = table;
        }
        return table;
    }

    private DataTemplate CreateNavigationItemTemplate(string template) => (DataTemplate)RootGrid.Resources[template switch
    {
        "artist-collection" => "ArtistCollectionTemplate",
        "collection" => "CollectionArtworkTemplate",
        "track-card" => "TrackCardTemplate",
        "genre-grid" => "GenreGridTemplate",
        "folder-grid" => "FolderGridTemplate",
        "artist-album" => "ArtistAlbumTemplate",
        "playlist-row" => "PlaylistRowTemplate",
        "library-card" => "LibraryCardTemplate",
        _ => "CompactRowTemplate"
    }];

    private UIElement BuildArtistDetailPage(NavigationState state, NavigationPageData data)
    {
        var tracksRoute = state with { DetailTab = "tracks" };
        var albumsRoute = state with { DetailTab = "albums" };
        var root = (Grid)BuildNavigationPage(tracksRoute, data, buildArtistSubpage: true);
        var albumsRoot = (Grid)BuildNavigationPage(albumsRoute, data, buildArtistSubpage: true, loadArtistArtwork: false);
        var tracksHost = FindDescendants<Grid>(root).FirstOrDefault(grid => Equals(grid.Tag, "artist-detail-content"))
            ?? throw new InvalidOperationException("Artist tracks content host was not created.");
        var albumsHost = FindDescendants<Grid>(albumsRoot).FirstOrDefault(grid => Equals(grid.Tag, "artist-detail-content"))
            ?? throw new InvalidOperationException("Artist albums content host was not created.");
        var tabs = FindDescendants<AnimatedTabStrip>(root).FirstOrDefault()
            ?? throw new InvalidOperationException("Artist tab strip was not created.");

        var tracksPanel = new Grid { Tag = "artist-detail-tracks", HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        foreach (var child in tracksHost.Children.ToArray())
        {
            tracksHost.Children.Remove(child);
            tracksPanel.Children.Add(child);
        }

        var albumsPanel = new Grid { Tag = "artist-detail-albums", HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch };
        foreach (var child in albumsHost.Children.ToArray())
        {
            albumsHost.Children.Remove(child);
            albumsPanel.Children.Add(child);
        }
        tracksHost.Children.Add(tracksPanel);
        tracksHost.Children.Add(albumsPanel);

        int selectedIndex = state.DetailTab == "albums" ? 1 : 0;
        tabs.SelectedIndex = selectedIndex;
        SetArtistDetailContentState(root, selectedIndex, animate: false);
        tabs.SelectionChanged += (_, _) =>
        {
            int currentIndex = tabs.SelectedIndex;
            if (currentIndex is not (0 or 1)) return;

            if (_currentRoute.Page == "artist_detail"
                && string.Equals(_currentRoute.Key, state.Key, StringComparison.Ordinal))
            {
                _currentRoute = _currentRoute with { DetailTab = currentIndex == 1 ? "albums" : "tracks" };
            }

            SetArtistDetailContentState(root, currentIndex, animate: true);
        };

        _routeViews[RouteKey(tracksRoute)] = root;
        _routeViews[RouteKey(albumsRoute)] = root;
        return root;
    }

    private void SetArtistDetailContentState(UIElement view, int selectedIndex, bool animate)
    {
        var tabs = FindDescendants<AnimatedTabStrip>(view).FirstOrDefault();
        var contentHost = FindDescendants<Grid>(view).FirstOrDefault(grid => Equals(grid.Tag, "artist-detail-content"));
        var tracksPanel = FindDescendants<Grid>(view).FirstOrDefault(grid => Equals(grid.Tag, "artist-detail-tracks"));
        var albumsPanel = FindDescendants<Grid>(view).FirstOrDefault(grid => Equals(grid.Tag, "artist-detail-albums"));
        if (tabs is null || contentHost is null || tracksPanel is null || albumsPanel is null)
            return;

        if (tabs.SelectedIndex != selectedIndex)
            tabs.SelectedIndex = selectedIndex;

        int previousIndex = albumsPanel.Visibility == Visibility.Visible ? 1 : 0;
        tracksPanel.Visibility = selectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        albumsPanel.Visibility = selectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        if (!animate || previousIndex == selectedIndex)
            return;

        var target = selectedIndex == 0 ? tracksPanel : albumsPanel;
        ElementCompositionPreview.SetIsTranslationEnabled(target, true);
        var visual = ElementCompositionPreview.GetElementVisual(target);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", new Vector3((selectedIndex - previousIndex) * 36, 0, 0));
        visual.Opacity = 0;

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
        var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Duration = TimeSpan.FromMilliseconds(220);
        translation.InsertKeyFrame(1, Vector3.Zero, easing);
        visual.StartAnimation("Translation", translation);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(220);
        opacity.InsertKeyFrame(1, 1, easing);
        visual.StartAnimation("Opacity", opacity);
    }

    private (Grid Root, Border Artwork, Grid ContentHost) BuildDetailHero(
        NavigationState state,
        NavigationPageData data,
        bool includeArtistTabs = true)
    {
        bool artist = state.Page == "artist_detail";
        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            // Bottom 0: a bottom margin here permanently eats viewport height
            // above the MiniPlayer instead of scrolling with the content.
            Margin = new Thickness(24, 16, 24, 0),
            ColumnSpacing = 24,
            Transitions = new TransitionCollection()
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        const int artworkSize = 256;
        bool seedFromHero = IsPendingForwardHero(state) && _heroImageSource is not null;
        var placeholder = CreateHeroPlaceholderIcon(artist, 62);
        placeholder.Visibility = seedFromHero ? Visibility.Collapsed : Visibility.Visible;
        var cover = new Border
        {
            Width = artworkSize,
            Height = artworkSize,
            Name = artist ? "ArtistDetailHeroHost" : "AlbumDetailHeroHost",
            Tag = "detail-hero-artwork",
            Opacity = IsPendingForwardHero(state) ? 0.01 : 1,
            CornerRadius = new CornerRadius(artist ? artworkSize / 2 : 18),
            Background = seedFromHero && _heroImageSource is { } seedSource
                ? new Microsoft.UI.Xaml.Media.ImageBrush
                {
                    ImageSource = seedSource,
                    Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill
                }
                : CreateHeroPlaceholderBackground(),
            Child = placeholder,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 20, 0, 0),
            Transitions = new TransitionCollection()
        };
        root.Children.Add(cover);

        var info = new Grid
        {
            Name = "DetailHeroMetadataPanel",
            Margin = new Thickness(0, 12, 0, 0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(info, 1);
        for (int i = 0; i < 3; i++)
            info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        info.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var tracks = data.Items.Select(x => x.Track).OfType<MusicTrack>().ToList();
        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(new TextBlock
        {
            Text = data.Title,
            FontSize = 28,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = GetBrush("PrimaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(CreateHeroAction("\uE768", artist ? "Play artist" : "Play album", 42,
            () => _player.PlayAll(tracks), circularAccent: artist));
        actions.Children.Add(CreateHeroAction("\uE8B1", artist ? "Shuffle artist" : "Shuffle album", 42,
            () => _player.PlayAll(tracks, shuffle: true), circularAccent: artist));
        var addAction = CreateHeroAction("\uE710", artist ? "Add artist to playlist" : "Add album to playlist", 42,
            () => AddTracksToPlaylist(tracks), circularAccent: artist);
        addAction.Margin = new Thickness(0);
        actions.Children.Add(addAction);
        Grid.SetColumn(actions, 1);
        titleRow.Children.Add(actions);
        info.Children.Add(titleRow);

        if (artist)
        {
            var stats = new TextBlock
            {
                Text = data.Subtitle,
                FontSize = 14,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 255, 255, 255)),
                Margin = new Thickness(0, 0, 0, 12)
            };
            Grid.SetRow(stats, 1);
            info.Children.Add(stats);

            if (includeArtistTabs)
            {
                var tabs = new AnimatedTabStrip
                {
                    Margin = new Thickness(0, 0, 0, 12),
                    VerticalAlignment = VerticalAlignment.Center
                };
                tabs.SetTabs(new[] { $"Tracks {data.Items.Count}", $"Albums {data.RelatedItems.Count}" });
                tabs.SelectedIndex = state.DetailTab == "albums" ? 1 : 0;
                Grid.SetRow(tabs, 2);
                info.Children.Add(tabs);
            }
        }
        else
        {
            string artistName = tracks.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.Artist))?.Artist
                ?? tracks.FirstOrDefault(track => !string.IsNullOrWhiteSpace(track.AlbumArtist))?.AlbumArtist
                ?? (string.IsNullOrWhiteSpace(state.Label) ? "Unknown Artist" : state.Label);
            var artistText = new TextBlock
            {
                Text = artistName,
                FontSize = 15,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x80, 255, 255, 255)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 0, 4)
            };
            Grid.SetRow(artistText, 1);
            info.Children.Add(artistText);

            int year = tracks.Where(x => x.Year > 0).Select(x => x.Year).DefaultIfEmpty(0).Max();
            var metadata = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 0, 0, 12)
            };
            metadata.Children.Add(new TextBlock { Text = year > 0 ? year.ToString() : "Unknown year", FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
            metadata.Children.Add(new TextBlock { Text = " Â· ", FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
            metadata.Children.Add(new TextBlock { Text = $"{tracks.Count} tracks", FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
            Grid.SetRow(metadata, 2);
            info.Children.Add(metadata);
        }

        var contentHost = new Grid
        {
            Tag = artist ? "artist-detail-content" : "album-detail-content",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(contentHost, 3);
        info.Children.Add(contentHost);
        root.Children.Add(info);
        return (root, cover, contentHost);
    }

    private Button CreateHeroAction(string glyph, string label, double size, Action action, bool circularAccent = false)
    {
        var button = new Button
        {
            Width = size,
            Height = size,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(circularAccent ? size / 2 : 6),
            Background = circularAccent ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(255, 108, 99, 255)) : new Microsoft.UI.Xaml.Media.SolidColorBrush(Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = glyph, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe MDL2 Assets"), FontSize = circularAccent ? 16 : 18, Foreground = GetBrush("PrimaryTextBrush") }
        };
        ToolTipService.SetToolTip(button, label);
        button.Click += (_, _) => action();
        return button;
    }

    private (Grid Root, Grid TrackHost, Border Artwork) BuildGenreDetailHero(NavigationPageData data)
    {
        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            // Bottom 0: no permanent cutout above the MiniPlayer.
            Margin = new Thickness(24, 16, 24, 0),
            ColumnSpacing = 24,
            Transitions = new TransitionCollection()
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var tracks = data.Items.Select(x => x.Track).OfType<MusicTrack>().ToList();
        var artwork = new Border
        {
            Name = "GenreDetailHeroArtBorder",
            Width = 256,
            Height = 256,
            CornerRadius = new CornerRadius(18),
            Background = CreateHeroPlaceholderBackground(),
            Child = CreateGenrePlaceholderIcon(96),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 20, 0, 0),
            Transitions = new TransitionCollection()
        };
        root.Children.Add(artwork);

        var info = new Grid
        {
            Name = "DetailHeroMetadataPanel",
            Margin = new Thickness(0, 12, 0, 0),
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetColumn(info, 1);
        for (int i = 0; i < 2; i++)
            info.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        info.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var titleRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(new TextBlock
        {
            Text = data.Title,
            FontSize = 28,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = GetBrush("PrimaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        actions.Children.Add(CreateHeroAction("\uE768", "Play genre", 42, () => _player.PlayAll(tracks)));
        actions.Children.Add(CreateHeroAction("\uE8B1", "Shuffle genre", 42, () => _player.PlayAll(tracks, shuffle: true)));
        var addAction = CreateHeroAction("\uE710", "Add genre to playlist", 42, () => AddTracksToPlaylist(tracks));
        addAction.Margin = new Thickness(0);
        actions.Children.Add(addAction);
        Grid.SetColumn(actions, 1);
        titleRow.Children.Add(actions);
        info.Children.Add(titleRow);

        var totalDuration = TimeSpan.FromMilliseconds(Math.Max(0, tracks.Sum(t => t.Duration)));
        string durationText = totalDuration.TotalHours >= 1
            ? $"{(int)totalDuration.TotalHours} h {totalDuration.Minutes} min"
            : $"{(int)totalDuration.TotalMinutes} min";
        var metadata = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 12)
        };
        metadata.Children.Add(new TextBlock { Text = $"{tracks.Count} tracks", FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
        metadata.Children.Add(new TextBlock { Text = " Â· ", FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
        metadata.Children.Add(new TextBlock { Text = durationText, FontSize = 13, Foreground = GetBrush("SecondaryTextBrush") });
        Grid.SetRow(metadata, 1);
        info.Children.Add(metadata);

        var contentHost = new Grid
        {
            Tag = "genre-detail-content",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(contentHost, 2);
        info.Children.Add(contentHost);
        root.Children.Add(info);
        return (root, contentHost, artwork);
    }

    private (Grid Root, Grid TrackHost, Border Artwork) BuildPlaylistDetailHero(int playlistId, NavigationPageData data)
    {
        var root = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            // Bottom 0: no permanent cutout above the MiniPlayer.
            Margin = new Thickness(24, 16, 24, 0),
            ColumnSpacing = 24
        };
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(320) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var artwork = new Border
        {
            Name = "PlaylistDetailHeroArtBorder",
            Width = 256,
            Height = 256,
            CornerRadius = new CornerRadius(16),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 20, 0, 0),
            Background = GetBrush("Home.IconPlaylist"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top
        };
        artwork.Child = CreateHomeGeometryIcon(HomeShortcut.PlaylistIconData, 110);
        root.Children.Add(artwork);

        var rightContent = new Grid
        {
            Name = "DetailHeroMetadataPanel",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 12, 0, 0)
        };
        rightContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rightContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(rightContent, 1);
        root.Children.Add(rightContent);

        var header = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 0 });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleAndMetadata = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        titleAndMetadata.Children.Add(new TextBlock
        {
            Text = data.Title,
            FontSize = 28,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            Foreground = GetBrush("PrimaryTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        titleAndMetadata.Children.Add(new TextBlock
        {
            Text = data.Subtitle,
            FontSize = 13,
            Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xB8, 255, 255, 255)),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 12)
        });
        header.Children.Add(titleAndMetadata);

        var tracks = data.Items.Select(x => x.Track).OfType<MusicTrack>().ToList();
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 16
        };
        var play = CreateHeroAction("\uE768", "Play", 42, () => _player.PlayAll(tracks));
        play.Margin = new Thickness(0);
        actions.Children.Add(play);
        var shuffle = CreateHeroAction("\uE8B1", "Shuffle", 42, () => _player.PlayAll(tracks, shuffle: true));
        shuffle.Margin = new Thickness(0);
        actions.Children.Add(shuffle);
        var addSongs = CreateHeroAction("\uE710", "Add songs", 42, () => _ = AddSongsToPlaylistAsync(playlistId));
        addSongs.Margin = new Thickness(0);
        actions.Children.Add(addSongs);
        Grid.SetColumn(actions, 1);
        header.Children.Add(actions);
        rightContent.Children.Add(header);

        var trackHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        Grid.SetRow(trackHost, 1);
        rightContent.Children.Add(trackHost);
        return (root, trackHost, artwork);
    }

    private async void AddTracksToPlaylist(IReadOnlyList<MusicTrack> tracks)
    {
        if (tracks.Count == 0) return;
        var playlists = _navigation.Database.GetAllPlaylists();
        if (playlists.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Add to playlist", "Create a playlist first.");
            return;
        }
        var picker = new ComboBox { ItemsSource = playlists, DisplayMemberPath = "Name", SelectedIndex = 0, MinWidth = 280 };
        var dialog = new ContentDialog { Title = "Add to playlist", Content = picker, PrimaryButtonText = "Add", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, XamlRoot = RootGrid.XamlRoot };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || picker.SelectedItem is not MusicPlayer.Models.Playlist selected) return;
        int position = _navigation.Database.GetPlaylistTracks(selected.Id).Count;
        foreach (var track in tracks) _navigation.Database.AddTrackToPlaylist(selected.Id, track.Id, position++);
        _navigation.InvalidatePlaylistCache();
        InvalidatePlaylistRouteViews();
        _shell.ShowStatusBar($"Added {tracks.Count} song{(tracks.Count == 1 ? "" : "s")} to '{selected.Name}'", 2400);
        await RenderRouteAsync(_currentRoute, pushHistory: false);
    }

    private async Task AddSongsToPlaylistAsync(int playlistId)
    {
        var existingTrackIds = _navigation.Database.GetPlaylistTracks(playlistId)
            .Select(track => track.Id)
            .ToHashSet();
        var availableTracks = _navigation.Database.GetAllTracks()
            .Where(track => !existingTrackIds.Contains(track.Id))
            .OrderBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (availableTracks.Count == 0)
        {
            await Dialogs.ShowMessageAsync("Add songs", "All library songs are already in this playlist.");
            return;
        }

        var picker = new ListView
        {
            ItemsSource = availableTracks,
            DisplayMemberPath = nameof(MusicTrack.Title),
            SelectionMode = ListViewSelectionMode.Multiple,
            MinWidth = 420,
            Height = 360
        };
        var dialog = new ContentDialog
        {
            Title = "Add songs to playlist",
            Content = picker,
            PrimaryButtonText = "Add selected",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var selectedTracks = picker.SelectedItems.OfType<MusicTrack>().ToList();
        if (selectedTracks.Count == 0) return;

        int position = _navigation.Database.GetPlaylistTracks(playlistId).Count;
        foreach (var track in selectedTracks)
            _navigation.Database.AddTrackToPlaylist(playlistId, track.Id, position++);
        _navigation.InvalidatePlaylistCache();
        InvalidatePlaylistRouteViews();
        await RenderRouteAsync(_currentRoute, pushHistory: false);
    }

    private async Task LoadDetailHeroArtworkAsync(NavigationState state, NavigationPageData data, Border artwork)
    {
        if (state.Page == "artist_detail"
            && artwork.Background is Microsoft.UI.Xaml.Media.ImageBrush
            {
                ImageSource: Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }
            })
            return;
        try
        {
            var source = state.Page == "artist_detail"
                ? await _images.GetArtistImageAsync(state.Key ?? data.Title, ImageQuality.Large, ImagePriority.Visible, decodePixelWidth: 320)
                : await _images.GetAlbumArtAsync(data.Items.FirstOrDefault()?.Track, data.Items.FirstOrDefault()?.Track?.FilePath, ImageQuality.Large, ImagePriority.Visible, decodePixelWidth: 320);
            await RunOnUiAsync(() =>
            {
                if (!ReferenceEquals(_activeDetailArtworkTarget, artwork)
                    || _currentRoute.Page != state.Page
                    || !string.Equals(_currentRoute.Key, state.Key, StringComparison.OrdinalIgnoreCase))
                    return;
                if (source is not null)
                {
                    if (state.Page == "artist_detail")
                        SyncArtistGridArtwork(state.Key ?? data.Title, source);

                    void ApplyLoadedArtwork(ImageSource loadedSource)
                    {
                        if (!ReferenceEquals(_activeDetailArtworkTarget, artwork)
                            || _currentRoute.Page != state.Page
                            || !string.Equals(_currentRoute.Key, state.Key, StringComparison.OrdinalIgnoreCase))
                            return;

                        if (_heroAnimationStarted || _heroTransitionPending)
                        {
                            _heroDeferredArtworkTarget = artwork;
                            _heroDeferredArtworkSource = loadedSource;
                            _heroDeferredArtworkPage = state.Page;
                            return;
                        }

                        artwork.Background = new Microsoft.UI.Xaml.Media.ImageBrush
                        {
                            ImageSource = loadedSource,
                            Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill
                        };
                        SetDetailHeroPlaceholderVisibility(artwork, false);
                    }

                    bool hasExistingImage = artwork.Background is Microsoft.UI.Xaml.Media.ImageBrush { ImageSource: { } existingSource }
                        && !ReferenceEquals(existingSource, source);
                    if (hasExistingImage
                        && source is Microsoft.UI.Xaml.Media.Imaging.BitmapImage pendingBitmap
                        && pendingBitmap.PixelWidth <= 0)
                    {
                        var predecodeImage = new Image
                        {
                            Width = 1,
                            Height = 1,
                            Opacity = 0.01,
                            IsHitTestVisible = false,
                            Source = pendingBitmap
                        };
                        RoutedEventHandler? onOpened = null;
                        ExceptionRoutedEventHandler? onFailed = null;
                        void CleanupPredecode()
                        {
                            pendingBitmap.ImageOpened -= onOpened;
                            pendingBitmap.ImageFailed -= onFailed;
                            TabPrewarmHost.Children.Remove(predecodeImage);
                        }
                        onOpened = (_, _) =>
                        {
                            CleanupPredecode();
                            ApplyLoadedArtwork(pendingBitmap);
                        };
                        onFailed = (_, _) => CleanupPredecode();
                        pendingBitmap.ImageOpened += onOpened;
                        pendingBitmap.ImageFailed += onFailed;
                        TabPrewarmHost.Children.Add(predecodeImage);
                    }
                    else
                    {
                        ApplyLoadedArtwork(source);
                    }
                }
                TryStartPendingDetailTransition(artwork);
            });
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Detail artwork load failed for route '{state.Page}' ('{data.Title}'): {ex.Message}{Environment.NewLine}{ex}");
        }
    }

    private async Task LoadRowArtworkAsync(ArtworkNavigationItem viewItem, CancellationToken token)
    {
        try
        {
            var item = viewItem.Item;
            var image = item.Kind switch
            {
                "artist" => await LoadArtistArtworkAsync(item, token),
                "album" => await _images.GetAlbumArtAsync(item.Track, item.Track?.FilePath, ImageQuality.Medium, ImagePriority.Visible, token, decodePixelWidth: 240),
                "track" => await _images.GetAlbumArtAsync(item.Track, item.Track?.FilePath, ImageQuality.Thumbnail, ImagePriority.Visible, token, decodePixelWidth: 64, useFallback: false, embeddedOnly: true),
                _ => null
            };
            if (!token.IsCancellationRequested)
            {
                if (image is not null && IsArtistItem(viewItem))
                    CacheArtistArtwork(viewItem, image);
                await RunOnUiAsync(() =>
                {
                    if (token.IsCancellationRequested || viewItem.Artwork is not null) return;
                    if (image is null)
                    {
                        // Only artists are treated as permanently resolved. A
                        // missing album/track thumbnail may become available
                        // after a scan, so those items stay retryable.
                        if (IsArtistItem(viewItem))
                            viewItem.MarkArtworkUnavailable();
                        return;
                    }
                    if (_heroTransitionPending && !_heroIsReverse
                        && ReferenceEquals(_heroTargetItem, viewItem))
                    {
                        SetHeroFloatingImageSource(image);
                    }
                    // Assignment is intentionally unconditional for unresolved
                    // items, including during a reverse hero. Dropping the result
                    // here used to leave cards blank until a later reload.
                    viewItem.Artwork = image;
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            string message = $"Artwork load failed for {viewItem.Kind} '{viewItem.Title}': {ex.Message}{Environment.NewLine}{ex}";
            System.Diagnostics.Debug.WriteLine(message);
            App.WriteStartupTrace(message);
        }
        finally { viewItem.FinishLoad(token); }
    }

    private Task<BitmapImage?> LoadTrackTableRowArtworkAsync(ArtworkNavigationItem item, CancellationToken token)
    {
        if (item.Track is null || string.IsNullOrWhiteSpace(item.Track.FilePath))
            return Task.FromResult<BitmapImage?>(null);

        string requestedPath = item.Track.FilePath; // per-file isolation; never key/collide by album/title/artist
        if (!File.Exists(requestedPath))
            return Task.FromResult<BitmapImage?>(null); // clean music-note

        return _images.GetAlbumArtAsync(
            item.Track,
            requestedPath,
            ImageQuality.Thumbnail,
            ImagePriority.Visible,
            token,
            decodePixelWidth: 64,
            useFallback: false,
            embeddedOnly: true); // no sidecar/shared/external artwork; embedded pictures only
    }
    private Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> LoadArtistArtworkAsync(LibraryNavigationItem item, CancellationToken token)
    {
        string artist = item.Key.Length > 0 ? item.Key : item.Title;
        if (string.IsNullOrWhiteSpace(artist) || new[] { "unknown", "<unknown>", "unknown artist", "various artists", "various", "none", "n/a", ".misc", "instrumental", "soundtrack" }.Contains(artist.Trim(), StringComparer.OrdinalIgnoreCase))
            return Task.FromResult<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?>(null);
        return _images.GetArtistImageAsync(artist, ImageQuality.Large, ImagePriority.Visible, token, decodePixelWidth: 240);
    }

    private void SyncArtistGridArtwork(string? artistKey, Microsoft.UI.Xaml.Media.Imaging.BitmapImage source)
    {
        if (string.IsNullOrWhiteSpace(artistKey)) return;
        CacheArtistArtwork(artistKey, source);
        foreach (var (key, view) in _routeViews)
        {
            if (!key.StartsWith("library|artists|", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var list in FindDescendants<ListView>(view))
            {
                for (int i = 0; i < list.Items.Count; i++)
                {
                    if (list.Items[i] is ArtworkNavigationItem item
                        && item.Artwork is null
                        && string.Equals(item.Kind, "artist", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(item.Item.Key, artistKey, StringComparison.OrdinalIgnoreCase))
                    {
                        item.Artwork = source;
                    }
                }
            }
        }
    }

    private static bool IsArtistItem(ArtworkNavigationItem item) =>
        string.Equals(item.Kind, "artist", StringComparison.OrdinalIgnoreCase);

    private static string ArtistArtworkKey(ArtworkNavigationItem item) =>
        string.IsNullOrWhiteSpace(item.Item.Key) ? item.Title : item.Item.Key;

    private void CacheArtistArtwork(ArtworkNavigationItem item, BitmapImage image) =>
        CacheArtistArtwork(ArtistArtworkKey(item), image);

    private void CacheArtistArtwork(string artist, BitmapImage image)
    {
        if (string.IsNullOrWhiteSpace(artist)) return;
        _artistArtworkCache[artist.Trim()] = image;
    }

    /// <summary>Applies an already decoded artist portrait synchronously so a
    /// reattached Artists grid paints it on the first frame.</summary>
    private void SeedCachedArtistArtwork(ArtworkNavigationItem item)
    {
        if (item.Artwork is not null || !IsArtistItem(item)) return;
        if (_artistArtworkCache.TryGetValue(ArtistArtworkKey(item), out var cached))
            item.Artwork = cached;
    }

    private async Task PrefetchArtistArtworksAsync(IReadOnlyList<ArtworkNavigationItem> items)
    {
        _artistPrefetchCancellation?.Cancel();
        _artistPrefetchCancellation?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_startupCancellation.Token);
        _artistPrefetchCancellation = cts;
        CancellationToken token = cts.Token;

        try
        {
            await Parallel.ForEachAsync(
                items,
                new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token },
                async (viewItem, ct) =>
                {
                    if (ct.IsCancellationRequested || viewItem.Artwork is not null) return;
                    if (_heroTransitionPending || _heroAnimationStarted
                        || _currentRoute.Page != "library" || _currentRoute.Tab != "artists")
                        return;
                    string artist = ArtistArtworkKey(viewItem);
                    if (string.IsNullOrWhiteSpace(artist)) return;
                    if (_artistArtworkCache.TryGetValue(artist, out var cached))
                    {
                        await RunOnUiAsync(() =>
                        {
                            if (!ct.IsCancellationRequested && viewItem.Artwork is null)
                                viewItem.Artwork = cached;
                        });
                        return;
                    }

                    var image = await _images.GetArtistImageAsync(artist, ImageQuality.Large, ImagePriority.Background, ct, decodePixelWidth: 240).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return;
                    if (image is null)
                    {
                        await RunOnUiAsync(() => viewItem.MarkArtworkUnavailable());
                        return;
                    }
                    CacheArtistArtwork(artist, image);
                    await RunOnUiAsync(() =>
                    {
                        if (ct.IsCancellationRequested || viewItem.Artwork is not null)
                            return;
                        if (_heroTransitionPending || _heroAnimationStarted
                            || _currentRoute.Page != "library" || _currentRoute.Tab != "artists")
                            return;
                        viewItem.Artwork = image;
                    });
                });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Artist artwork prefetch failed: {ex.Message}");
        }
    }

    private void StartArtworkLoad(ArtworkNavigationItem item)
    {
        // Artist portraits use a window-lifetime token and are never cancelled
        // by route changes/recycling: the cached Artists grid must be able to
        // paint them instantly when GoBack reattaches it.
        var routeToken = IsArtistItem(item)
            ? _startupCancellation.Token
            : _artworkRouteCancellation?.Token ?? CancellationToken.None;
        if (item.TryBeginLoad(routeToken, out var token)) _ = LoadRowArtworkAsync(item, token);
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in FindDescendants<T>(child)) yield return descendant;
        }
    }

    private static T? FindNamedDescendant<T>(DependencyObject root, string name) where T : FrameworkElement =>
        FindDescendants<T>(root).FirstOrDefault(element => string.Equals(element.Name, name, StringComparison.Ordinal));

    private void SetTrackRowHover(ListViewItem container, bool isHovered)
    {
        if (container.ContentTemplateRoot is TrackTableRow row)
            row.SetHovered(isHovered);
    }

    private void PlayTrackRow(ListView list, ArtworkNavigationItem row)
    {
        if (row.Track is null || row.Track.IsHidden) return; // hidden items never play
        var context = list.ItemsSource is IEnumerable<ArtworkNavigationItem> rows
            ? rows.Where(x => x.Kind == "track" && x.Track is { IsHidden: false }).Select(x => x.Track!).ToList()
            : new List<MusicTrack> { row.Track };
        _player.PlayTrack(row.Track, context);
    }

    private void OnGlobalTrackRightTapped(object sender, Microsoft.UI.Xaml.Input.RightTappedRoutedEventArgs e)
    {
        MusicTrack? track = null;
        FrameworkElement? anchor = null;
        DependencyObject? current = e.OriginalSource as DependencyObject;
        while (current != null)
        {
            var typeName = current.GetType().Name;
            // Never hijack right-clicks inside open popups/menus or the table header.
            if (typeName is "MenuFlyoutPresenter" or "FlyoutPresenter" or "TrackTableHeader") return;
            if (current is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase) return;
            if (current is FrameworkElement fe)
            {
                if (typeName is "ListViewItem" or "GridViewItem") anchor ??= fe;
                if (track == null)
                {
                    object? candidate = fe.DataContext;
                    if (candidate is not ArtworkNavigationItem and not MusicTrack)
                        candidate = (fe as ContentControl)?.Content;
                    if (candidate is not ArtworkNavigationItem and not MusicTrack)
                        candidate = fe.Tag;
                    track = candidate switch
                    {
                        ArtworkNavigationItem ai => ai.Track,
                        MusicTrack mt => mt,
                        _ => null,
                    };
                    if (track != null && anchor == null) anchor = fe;
                }
                if (track != null && anchor != null) break;
            }
            current = VisualTreeHelper.GetParent(current);
        }
        if (track != null && anchor != null)
        {
            e.Handled = true;
            ShowTrackContextMenuAt(track, anchor, e.GetPosition(anchor));
        }
    }

    // Playlist Details rows get the dedicated 4-item menu (overflow + right-click);
    // every other page keeps the full general library menu.
    private bool IsPlaylistDetailRoute => _currentRoute.Page == "playlist_detail";

    private void ShowTrackRowMenu(MusicTrack track, UIElement? anchor)
    {
        EnsureModalOverlayHost();
        if (IsPlaylistDetailRoute)
            ModalOverlayHost.ShowPlaylistTrackRowActions(track, anchor);
        else
            ModalOverlayHost.ShowTrackRowActions(track, anchor);
    }

    private void ShowTrackContextMenuAt(MusicTrack track, FrameworkElement element, Windows.Foundation.Point position)
    {
        if (track.IsHidden)
        {
            // Hidden items (Folders eye-on only): Restore is the ONLY action.
            var restoreMenu = new MenuFlyout();
            var restoreItem = new MenuFlyoutItem { Text = "Restore", Icon = Controls.EyeMenuIcon.Create(off: false) };
            restoreItem.Click += (_, _) => HandleTrackRowAction(track, "Restore");
            restoreMenu.Items.Add(restoreItem);
            restoreMenu.ShowAt(element, new FlyoutShowOptions { Position = position });
            return;
        }

        if (IsPlaylistDetailRoute)
        {
            var playlistMenu = new MenuFlyout();
            MenuFlyoutItem PlaylistItem(string text, string glyph, string tag, bool danger = false)
            {
                var item = new MenuFlyoutItem { Text = text, Tag = tag, Icon = MenuIcon(glyph, danger) };
                if (danger) item.Foreground = MenuDangerBrush;
                item.Click += (_, _) => HandleTrackRowAction(track, tag);
                return item;
            }
            playlistMenu.Items.Add(PlaylistItem("Play", "\uE768", "Play"));
            playlistMenu.Items.Add(PlaylistItem("Play next", "\uE893", "Play next"));
            playlistMenu.Items.Add(PlaylistItem("Add to queue", "\uE8B5", "Enqueue"));
            playlistMenu.Items.Add(new MenuFlyoutSeparator());
            playlistMenu.Items.Add(PlaylistItem("Remove from Playlist", "\uE74D", "RemoveFromPlaylist", danger: true));
            playlistMenu.ShowAt(element, new FlyoutShowOptions { Position = position });
            return;
        }

        var menu = new MenuFlyout();
        void Sep() => menu.Items.Add(new MenuFlyoutSeparator());
        MenuFlyoutItem Item(string text, string glyph, string tag, bool danger = false)
        {
            var item = new MenuFlyoutItem { Text = text, Tag = tag, Icon = MenuIcon(glyph, danger) };
            if (danger) item.Foreground = MenuDangerBrush;
            item.Click += (_, _) => HandleTrackRowAction(track, tag);
            return item;
        }
        menu.Items.Add(Item("Play next", "\uE893", "Play next"));
        menu.Items.Add(Item("Add to queue", "\uE8B5", "Enqueue"));
        menu.Items.Add(Item("Add to playlist", "\uE710", "Add to"));
        menu.Items.Add(Item(track.IsFavorite ? "Remove from favorites" : "Add to favorites", track.IsFavorite ? "\uEB52" : "\uE006", "Favorite"));
        Sep();
        menu.Items.Add(Item("Details", "\uE946", "Info"));
        menu.Items.Add(Item("Edit artwork", "\uE8B9", "Artwork"));
        menu.Items.Add(Item("Trim", "\uE8C6", "Trim"));
        menu.Items.Add(Item("Set as ringtone", "\uE7E7", "Ringtone"));
        menu.Items.Add(Item("Share", "\uE72D", "Share"));
        var hideItem = new MenuFlyoutItem { Text = "Hide", Tag = "Hide", Icon = Controls.EyeMenuIcon.Create(off: true) };
        hideItem.Click += (_, _) => HandleTrackRowAction(track, "Hide");
        menu.Items.Add(hideItem);
        Sep();
        menu.Items.Add(Item("Delete", "\uE74D", "Delete", danger: true));
        menu.ShowAt(element, new FlyoutShowOptions { Position = position });
    }

    private void TrackGridOptions_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement button
            || button.DataContext is not ArtworkNavigationItem row
            || row.Track is null)
            return;

        ShowTrackRowMenu(row.Track, button);
    }

    /// <summary>â‹® folder menu for a real track-table folder row (the row's
    /// OptionsRequested is routed here from PrepareTrackRow).</summary>
    private void ShowFolderMenuForItem(ArtworkNavigationItem row, UIElement anchor)
    {
        if (!row.IsFolder) return;

        string directory = row.Item.Key;
        var menu = new MenuFlyout();
        var open = new MenuFlyoutItem { Text = "Open", Icon = MenuIcon("\uE8B7"), Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
        open.Click += (_, _) => NavigateToFolderLevel(directory);
        menu.Items.Add(open);
        if (row.Item.Folder is { IsManaged: true } managedFolder)
        {
            var remove = new MenuFlyoutItem { Text = "Remove Folder", Icon = MenuIcon("\uE8B7", danger: true), Foreground = MenuDangerBrush, Padding = new Thickness(12, 8, 12, 8), Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"] };
            remove.Click += async (_, _) => await RemoveManagedFolderAsync(managedFolder);
            menu.Items.Add(remove);
        }
        menu.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private void TrackGridOptions_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Button button)
            button.Background = TrackGridOptionsHoverBrush;
    }

    private void TrackGridOptions_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (sender is Button button)
            button.Background = TrackGridOptionsTransparentBrush;
    }

    private Task RunOnUiAsync(Action action)
    {
        if (_uiDispatcher.HasThreadAccess)
        {
            action();
            return Task.CompletedTask;
        }

        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_uiDispatcher.TryEnqueue(() =>
        {
            try { action(); completion.TrySetResult(true); }
            catch (Exception ex) { completion.TrySetException(ex); }
        })) completion.TrySetCanceled();
        return completion.Task;
    }

    private async void NavigationItem_Click(object sender, ItemClickEventArgs e)
    {
        if (_detailExitInProgress) return; // no second detail replacement while exiting
        if (e.ClickedItem is not ArtworkNavigationItem viewItem) return;
        var item = viewItem.Item;
        if (item.Kind == "track" && item.Track is not null)
        {
            if (item.Track.IsHidden) return; // hidden items never play (card click / Enter)
            var context = (sender as ListView)?.ItemsSource is IEnumerable<ArtworkNavigationItem> rows
                ? rows.Where(x => x.Kind == "track" && x.Track is { IsHidden: false }).Select(x => x.Track!).ToList()
                : new List<MusicTrack> { item.Track };
            _player.PlayTrack(item.Track, context);
            return;
        }

        NavigationState? route = item.Kind switch
        {
            "artist" => new NavigationState("artist_detail", Key: item.Key),
            "album" => new NavigationState("album_detail", Key: item.Key, Label: item.Track?.Artist),
            "genre" => new NavigationState("genre_detail", Key: item.Key),
            // Folder clicks from inside All Songs â†’ Folders stay in that tab
            // (library route carrying the path); elsewhere they open the
            // standalone folder detail page.
            "folder" => _currentRoute.Page == "library" && _currentRoute.Tab == "folders"
                ? new NavigationState("library", "folders", Key: item.Key, Label: item.Title, TrackLayout: _trackLayout)
                : new NavigationState("folder_detail", Key: item.Key, Label: item.Title, TrackLayout: _trackLayout),
            "playlist" => new NavigationState("playlist_detail", Id: item.Id, Label: item.Title),
            _ => null
        };
        if (route is not null)
        {
            if (sender is ListView clickedList && clickedList.SelectedIndex >= 0)
                clickedList.SelectedIndex = -1;
            if (item.Kind is "album" or "artist")
            {
                SynchronizeShellChrome(route); // immediate header/selection feedback on click, before any awaited work
                LogHero($"[HERO] CardClick: kind={item.Kind} reached NavigationItem_Click; hasList={sender is ListView}");
            }
            if (item.Kind == "playlist" && sender is ListView playlistList)
            {
                bool fromPopup = ReferenceEquals(playlistList, _playlistsPopupList);
                var container = playlistList.ContainerFromItem(viewItem) as ListViewItem;
                if (string.Equals(_currentRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase))
                {
                    if (_currentRoute.Id == item.Id)
                    {
                        if (fromPopup) HidePlaylistsPopup();
                        return;
                    }
                    if (fromPopup)
                    {
                        // Different playlist while already on PlaylistDetail:
                        // lightweight switch, no flight; flags set so Back
                        // still pops to the previous view + reopened popup.
                        var switchArtwork = container != null
                            ? FindDescendantByName(container, "CardArtworkHost") as FrameworkElement
                            : null;
                        if (switchArtwork != null && IsValidHeroBounds(GetHeroBounds(switchArtwork)))
                            _heroSourceContexts[HeroDetailContextKey(route)] = new HeroSourceContext(
                                GetHeroBounds(switchArtwork), item.Id.ToString(), "playlist", RouteKey(_currentRoute));
                        _heroItemKind = "playlist";
                        _heroItemId = item.Id.ToString();
                        _heroOpenedFromPopup = true;
                        _playlistHeroEntered = true;
                        _activeMorphPlaylistId = item.Id;
                        _playlistDetailSwitchPending = true;
                        HidePlaylistsPopup();
                        await NavigateAsync(route);
                        var switchedArt = (RouteContentHost.Content as DependencyObject) is { } switchedRoot
                            ? FindDescendantByName(switchedRoot, "PlaylistDetailHeroArtBorder") as FrameworkElement
                            : null;
                        switchedArt ??= _activeDetailArtworkTarget as FrameworkElement;
                        if (switchedArt != null)
                        {
                            _activeDetailArtworkTarget = switchedArt;
                            ShowLivePlaylistDestArt(switchedArt);
                            switchedArt.Visibility = Visibility.Visible;
                        }
                        return;
                    }
                }
                if (fromPopup)
                {
                    var artwork = container != null
                        ? FindDescendantByName(container, "CardArtworkHost") as FrameworkElement
                        : null;
                    await ExecutePlaylistForwardHeroAsync(artwork, item, route, fromPopup: true, clickedElement: container ?? sender as DependencyObject);
                    return;
                }
            }
            if ((item.Kind is "album" or "artist") && sender is ListView list)
            {
                var currentRoot = RouteContentHost.Content as UIElement;
                bool matchingCollectionMounted = item.Kind == "artist"
                    ? IsArtistsGridRoot(currentRoot)
                    : IsAlbumsGridRoot(currentRoot);
                if (matchingCollectionMounted && currentRoot is not null)
                    FadeOutDepartingCollectionForDetail(currentRoot); // Frame 0: no grid under Hero

                var container = list.ContainerFromItem(viewItem) as ListViewItem;
                PrepareDetailForwardTransition(list, container, viewItem, item.Kind, item.Key, route);
            }
            else if (item.Kind is "album" or "artist")
            {
                LogHero("[HERO] ABORT: ForwardCapture - clicked card sender is not a ListView.");
            }

            bool animateArtistToAlbum = item.Kind == "album"
                && route.Page == "album_detail"
                && string.Equals(_currentRoute.Page, "artist_detail", StringComparison.OrdinalIgnoreCase);
            if (animateArtistToAlbum)
                await ReplaceDetailViewWithExitAsync(route, pushHistory: true, isBackNavigation: false); // forward ArtistDetail->AlbumDetail
            else
                await NavigateAsync(route);
        }
    }

    /// <summary>
    /// Deterministic `BuildDetailHero` artwork rect in `HeroTransitionCanvas`
    /// coordinates, available synchronously on click before destination layout.
    /// `BuildDetailHero`: root margin (24,16,24,16), 320px hero column,
    /// centered 256px cover with (0,20,0,0) margin; `RouteContentHost` fills
    /// the same route region as incoming detail. Falls back to stable
    /// route-relative geometry if transforms aren't ready yet.
    /// </summary>
    private Rect GetDeterministicDetailHeroBounds()
    {
        const double artworkSize = 256;
        const double heroColumnWidth = 320;
        const double rootLeftMargin = 24;
        const double rootTopMargin = 16;
        const double coverTopMargin = 20;

        double routeX = 0;
        double routeY = 0;
        try
        {
            // Origin-only transform; no incoming measurement or async work.
            var routeOrigin = RouteContentHost.TransformToVisual(HeroTransitionCanvas)
                .TransformBounds(new Rect(0, 0, 1, 1));
            if (double.IsFinite(routeOrigin.X)) routeX = routeOrigin.X;
            if (double.IsFinite(routeOrigin.Y)) routeY = routeOrigin.Y;
        }
        catch (InvalidOperationException) { }
        catch (ArgumentException) { }

        double x = routeX + rootLeftMargin + Math.Max(0, (heroColumnWidth - artworkSize) / 2);
        double y = routeY + rootTopMargin + coverTopMargin;
        return new Rect(x, y, artworkSize, artworkSize);
    }

    private void FadeOutDepartingCollectionForDetail(UIElement departingView)
    {
        CancelActiveTabTransition(); // don't let tab-slide restore/fight Opacity on same root

        departingView.IsHitTestVisible = false; // departing grid can't intercept anything during Hero
        departingView.Opacity = 1f;             // known frame-0 value for clean 1 -> 0
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(departingView);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f; // currently mounted collection; rendered fade starts at full opacity
            var easing = visual.Compositor.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.3f, 1.0f));
            var opacity = visual.Compositor.CreateScalarKeyFrameAnimation();
            opacity.Duration = TimeSpan.FromMilliseconds(90); // quick clear; underlay later pins Opacity=0
            opacity.InsertKeyFrame(0f, 1f);
            opacity.InsertKeyFrame(1f, 0f, easing);
            visual.StartAnimation("Opacity", opacity); // GPU composition; no XAML storyboard or layout work
        }
        catch (ArgumentException)
        {
            departingView.Opacity = 0f; // no retained grid under Hero; reverse restores it
        }
        catch (InvalidOperationException)
        {
            departingView.Opacity = 0f; // no retained grid under Hero; reverse restores it
        }
    }

    private Rect MeasureInHeroCanvas(FrameworkElement element)
    {
        return element.TransformToVisual(HeroTransitionCanvas)
            .TransformBounds(new Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry EnsurePlaylistMorphRoundRect(Microsoft.UI.Composition.Visual visual)
    {
        if (_playlistMorphRoundRect == null)
        {
            var compositor = visual.Compositor;
            var roundRect = compositor.CreateRoundedRectangleGeometry();
            roundRect.Size = new Vector2(256f, 256f);
            roundRect.CornerRadius = new Vector2(16f, 16f);
            visual.Clip = compositor.CreateGeometricClip(roundRect);
            _playlistMorphRoundRect = roundRect;
        }
        return _playlistMorphRoundRect;
    }

    private void StopPlaylistMorphAnimations()
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(PlaylistMorphBorder);
            visual.StopAnimation("Offset");
            visual.StopAnimation("Scale");
            _playlistMorphRoundRect?.StopAnimation("CornerRadius");
        }
        catch { }
    }

    private void ShowPlaylistMorphTileAt(Rect rect, double visualRadius)
    {
        if (_heroFloatingCard != null) _heroFloatingCard.Visibility = Visibility.Collapsed;
        PlaylistMorphBorder.Opacity = 1;
        PlaylistMorphBorder.Width = 256;
        PlaylistMorphBorder.Height = 256;
        Canvas.SetLeft(PlaylistMorphBorder, 0);
        Canvas.SetTop(PlaylistMorphBorder, 0);
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(PlaylistMorphBorder);
            visual.StopAnimation("Offset");
            visual.StopAnimation("Scale");
            visual.CenterPoint = Vector3.Zero;
            ElementCompositionPreview.SetIsTranslationEnabled(PlaylistMorphBorder, true);
            double scale = rect.Width > 0 ? Math.Clamp(rect.Width / 256.0, 0.05, 2.0) : 1;
            visual.Offset = new Vector3((float)rect.X, (float)rect.Y, 0f);
            visual.Scale = new Vector3((float)scale, (float)scale, 1f);
            var roundRect = EnsurePlaylistMorphRoundRect(visual);
            roundRect.StopAnimation("CornerRadius");
            double clipRadius = visualRadius / Math.Max(scale, 0.05);
            roundRect.CornerRadius = new Vector2((float)clipRadius, (float)clipRadius);
        }
        catch { }
    }

    // No live origin card (e.g. playlist opened from the sidebar): skip the
    // morph flight instead of flying to a stale rect; fade the returning
    // view in crisply over 160ms with the morph tile collapsed.
    private void PlayReturningViewFadeIn()
    {
        try
        {
            var target = RouteContentHost.Content as UIElement;
            if (target == null) return;
            var visual = ElementCompositionPreview.GetElementVisual(target);
            visual.StopAnimation("Opacity");
            var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(160);
            anim.InsertKeyFrame(0f, 0f);
            anim.InsertKeyFrame(1f, 1f, visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f)));
            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                try { visual.StopAnimation("Opacity"); visual.Opacity = 1f; } catch { }
            };
            visual.Opacity = 0f;
            visual.StartAnimation("Opacity", anim);
            batch.End();
        }
        catch { }
    }

    private void CollapsePlaylistMorphTile()
    {
        _playlistMorphFlightActive = false;
        ClearActiveFlightHooks();
        _playlistHeroFlightGen++;
        StopPlaylistMorphAnimations();
        PlaylistMorphBorder.Opacity = 0;
        // Mutual exclusion: the generic floating card can never co-render
        // with the playlist morph tile.
        if (_heroFloatingCard != null)
        {
            _heroFloatingCard.Visibility = Visibility.Collapsed;
            _heroFloatingCard.Opacity = 0;
            try
            {
                var fv = ElementCompositionPreview.GetElementVisual(_heroFloatingCard);
                fv.StopAnimation("Scale");
                fv.StopAnimation("Translation");
                fv.Scale = Vector3.One;
            }
            catch { }
        }
    }

    // Forward entry (Home card or popup card, not already on playlist_detail):
    // capture source rect FIRST, hide source tile + popup same frame, navigate,
    // measure the real dest rect after layout (single retry, then fixed
    // fallback), hide dest, and fly. Never routes through the generic
    // Album/Artist hero state machine.
    // sender may be an inner Grid/StackPanel inside the card, so walk UP to
    // the card container (Button / ListViewItem / wide element), then search
    // DOWN inside it for the 42x42 artwork Border.
    private static FrameworkElement? FindPlaylistCardContainer(DependencyObject? clicked)
    {
        DependencyObject? node = clicked;
        while (node != null)
        {
            if (node is ListView) break;
            if (node is FrameworkElement fe && (fe is Button || fe is ListViewItem || fe.ActualWidth > 150)) return fe;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private static FrameworkElement? ResolvePlaylistCardArtwork(DependencyObject? clicked)
    {
        var card = FindPlaylistCardContainer(clicked);
        if (card == null) return null;
        var byName = FindDescendantByName(card, "CardArtworkHost") as FrameworkElement;
        if (byName != null) return byName;
        if (card is Border cardBorder && cardBorder.ActualWidth >= 36 && cardBorder.ActualWidth <= 52) return cardBorder;
        return FindDescendantByPredicate(card, e => e is Border b && b.ActualWidth >= 36 && b.ActualWidth <= 52 && Math.Abs(b.ActualWidth - b.ActualHeight) < 2);
    }

    private Rect SanitizeFlightRect(Rect rect, Rect fallback)
    {
        if (double.IsNaN(rect.X) || double.IsNaN(rect.Y) || double.IsNaN(rect.Width) || double.IsNaN(rect.Height)
            || rect.Width <= 0 || rect.Height <= 0) return fallback;
        if (rect.X < 0 || rect.Y < 0) return fallback;
        double canvasWidth = HeroTransitionCanvas.ActualWidth;
        double canvasHeight = HeroTransitionCanvas.ActualHeight;
        if (canvasWidth > 0 && canvasHeight > 0 && (rect.X >= canvasWidth || rect.Y >= canvasHeight)) return fallback;
        return rect;
    }

    // Unified card choreography (timings/easing identical to WPF): forward
    // press 1.0->0.965 (55ms), then expand/fade ->1.06/+14px/0 (135ms);
    // reverse staged at 1.06/+14px/opacity0, contracts in from t=90ms over
    // 210ms, landing settle pulse 0.985 (45ms) -> 1.0 (65ms). All GPU
    // composition on the card container visual around its center point;
    // hover scale is stopped first and neutral state restored on
    // completion/cleanup so it never fights the flight.
    private FrameworkElement? _playlistMorphCard;

    private void StagePlaylistCardExit(DependencyObject? source)
    {
        var card = FindPlaylistCardContainer(source);
        if (card == null) return;
        _playlistMorphCard = card;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(card, true);
            var visual = ElementCompositionPreview.GetElementVisual(card);
            var compositor = visual.Compositor;
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.CenterPoint = new Vector3((float)(card.ActualWidth / 2), (float)(card.ActualHeight / 2), 0f);
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
            card.Opacity = 1;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(190);
            float pressEnd = 55f / 190f;
            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = duration;
            scaleAnim.InsertKeyFrame(0f, Vector3.One);
            scaleAnim.InsertKeyFrame(pressEnd, new Vector3(0.965f, 0.965f, 1f), easing);
            scaleAnim.InsertKeyFrame(1f, new Vector3(1.06f, 1.06f, 1f), easing);
            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.Duration = duration;
            transAnim.InsertKeyFrame(0f, Vector3.Zero);
            transAnim.InsertKeyFrame(pressEnd, Vector3.Zero, easing);
            transAnim.InsertKeyFrame(1f, new Vector3(14f, 0f, 0f), easing);
            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.Duration = duration;
            opacityAnim.InsertKeyFrame(0f, 1f);
            opacityAnim.InsertKeyFrame(pressEnd, 1f, easing);
            opacityAnim.InsertKeyFrame(1f, 0f, easing);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", opacityAnim);
            batch.End();
        }
        catch { }
    }

    private void RestorePlaylistMorphCard()
    {
        var card = _playlistMorphCard;
        _playlistMorphCard = null;
        if (card == null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(card);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
            card.Opacity = 1;
        }
        catch { try { card.Opacity = 1; } catch { } }
    }

    private void StagePlaylistCardReturn(FrameworkElement? container)
    {
        if (container == null) return;
        _playlistMorphCard = container;
        RestorePlaylistMorphFadedTexts();
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(container, true);
            var visual = ElementCompositionPreview.GetElementVisual(container);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.CenterPoint = new Vector3((float)(container.ActualWidth / 2), (float)(container.ActualHeight / 2), 0f);
            visual.Scale = new Vector3(1.06f, 1.06f, 1f);
            visual.Properties.InsertVector3("Translation", new Vector3(14f, 0f, 0f));
            visual.Opacity = 0f;
            container.Opacity = 1;
        }
        catch { }
    }

    private async void AnimatePlaylistCardReturnInAsync(FrameworkElement? container, int gen)
    {
        if (container == null) return;
        await Task.Delay(90);
        if (gen != _playlistHeroFlightGen || !ReferenceEquals(_playlistMorphCard, container)) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(container);
            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(210);
            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = duration;
            scaleAnim.InsertKeyFrame(0f, new Vector3(1.06f, 1.06f, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, easing);
            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.Duration = duration;
            transAnim.InsertKeyFrame(0f, new Vector3(14f, 0f, 0f));
            transAnim.InsertKeyFrame(1f, Vector3.Zero, easing);
            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.Duration = duration;
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, easing);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", opacityAnim);
            batch.End();
        }
        catch { }
    }

    private void PlayPlaylistCardLandingSettle(FrameworkElement? container)
    {
        if (container == null) { RestorePlaylistMorphCard(); return; }
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(container);
            var compositor = visual.Compositor;
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
            container.Opacity = 1;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var anim = compositor.CreateVector3KeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(110);
            anim.InsertKeyFrame(0f, Vector3.One);
            anim.InsertKeyFrame(45f / 110f, new Vector3(0.985f, 0.985f, 1f), easing);
            anim.InsertKeyFrame(1f, Vector3.One, easing);
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => RestorePlaylistMorphCard();
            visual.StartAnimation("Scale", anim);
            batch.End();
        }
        catch { RestorePlaylistMorphCard(); }
    }

    private void RestorePlaylistMorphFadedTexts()
    {
        foreach (var text in _playlistMorphFadedTexts)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(text);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
                text.Opacity = 1;
            }
            catch { try { text.Opacity = 1; } catch { } }
        }
        _playlistMorphFadedTexts.Clear();
    }

    // Cached/reused playlist detail views can retain residual Composition
    // Offset/Scale/Opacity/Translation state from a previous entry (our own
    // panel slide, switch entrance, generic entrances). Stop every animation
    // on root + metadata panel + artwork, restore neutral bases, then force
    // a clean layout pass so slots are side-by-side with zero overlap before
    // anything is measured.
    private void ResetPlaylistDetailVisuals(UIElement? root)
    {
        if (root == null) return;
        var panel = FindNamedDescendant<FrameworkElement>(root, "DetailHeroMetadataPanel");
        var artwork = _activeDetailArtworkTarget as FrameworkElement
            ?? FindNamedDescendant<FrameworkElement>(root, "PlaylistDetailHeroArtBorder");
        foreach (var element in new UIElement?[] { root, panel, artwork })
        {
            if (element == null) continue;
            try
            {
                ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                var visual = ElementCompositionPreview.GetElementVisual(element);
                visual.StopAnimation("Offset");
                visual.StopAnimation("Translation");
                visual.StopAnimation("Scale");
                visual.StopAnimation("Opacity");
                try { visual.Properties.InsertVector3("Translation", Vector3.Zero); } catch { }
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
                visual.CenterPoint = Vector3.Zero;
            }
            catch { }
            try
            {
                if (element.RenderTransform is CompositeTransform transform)
                {
                    transform.TranslateX = 0;
                    transform.TranslateY = 0;
                    transform.ScaleX = 1;
                    transform.ScaleY = 1;
                }
            }
            catch { }
        }
        try { if (panel != null) panel.Opacity = 1; } catch { }
        try { root.Opacity = 1; } catch { }
        // XAML layout owns Visual.Offset (Grid.Column/Margin): invalidate
        // arrange so true layout offsets are restored, never written here.
        try { if (root is FrameworkElement rootFe) rootFe.InvalidateArrange(); } catch { }
        try { artwork?.InvalidateArrange(); } catch { }
        try { panel?.InvalidateArrange(); } catch { }
        try { (root as FrameworkElement)?.UpdateLayout(); } catch { }
        try { artwork?.UpdateLayout(); } catch { }
        try { panel?.UpdateLayout(); } catch { }
    }

    // Synchronously stage the playlist metadata panel at its entrance start
    // state (RenderTransform TranslateX +22px, Opacity 0 — no Margin/Width/
    // Height layout animation, and never a second transform system fighting
    // the panel Storyboard). Called at mount time and again after every
    // ResetPlaylistDetailVisuals in the hero pipeline, so the panel can
    // never flash visible at its final position mid-transition.
    private static void StagePlaylistDetailPanel(FrameworkElement? pageRoot)
    {
        if (pageRoot == null) return;
        var panel = FindNamedDescendant<FrameworkElement>(pageRoot, "DetailHeroMetadataPanel");
        if (panel == null) return;
        try
        {
            var transform = panel.RenderTransform as CompositeTransform ?? new CompositeTransform();
            panel.RenderTransform = transform;
            transform.TranslateX = 22;
            panel.Opacity = 0;
        }
        catch { }
    }

    // Single tracked page-transition Storyboard for the playlist panel.
    // Starting ANY new enter/exit first stops the previous storyboard and
    // bumps _transitionGen, so a rapid Back mid-enter can capture the LIVE
    // TranslateX/Opacity and glide to the exit target instead of snapping
    // (and stale Completed callbacks become no-ops).
    private void AnimatePlaylistDetailPanelIn(FrameworkElement? pageRoot)
    {
        if (pageRoot == null) return;
        var panel = FindNamedDescendant<FrameworkElement>(pageRoot, "DetailHeroMetadataPanel");
        if (panel == null) return;
        int generation = ++_transitionGen;
        int fullPlayerGeneration = ++_fullPlayerEntranceGeneration;
        try
        {
            try { _activePageTransition?.Stop(); } catch { }
            _activePageTransition = null;
            var transform = panel.RenderTransform as CompositeTransform ?? new CompositeTransform();
            panel.RenderTransform = transform;
            transform.TranslateX = 22;
            panel.Opacity = 0;

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 22,
                To = 0,
                BeginTime = TimeSpan.FromMilliseconds(40),
                Duration = TimeSpan.FromMilliseconds(260),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, panel);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");
            var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = 0,
                To = 1,
                BeginTime = TimeSpan.FromMilliseconds(40),
                Duration = TimeSpan.FromMilliseconds(260),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, panel);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(slide);
            storyboard.Children.Add(fade);
            storyboard.Completed += (_, _) =>
            {
                // Superseded by a newer enter/exit/back: leave state alone.
                if (generation != _transitionGen || fullPlayerGeneration != _fullPlayerEntranceGeneration) return;
                transform.TranslateX = 0;
                panel.Opacity = 1;
                if (ReferenceEquals(_activePageTransition, storyboard)) _activePageTransition = null;
            };
            _activePageTransition = storyboard;
            storyboard.Begin();
        }
        catch { try { panel.Opacity = 1; } catch { } }
    }

    // Rapid-back capture: read the panel's LIVE TranslateX/Opacity BEFORE
    // stopping the in-flight enter storyboard (stopping alone would revert
    // to base values and snap). Returns the captured exit start values.
    private (double X, double Opacity) CaptureAndStopPlaylistPanelTransition(UIElement? detailRoot)
    {
        double x = 0;
        double opacity = 1;
        try
        {
            var panel = detailRoot == null
                ? null
                : FindNamedDescendant<FrameworkElement>(detailRoot, "DetailHeroMetadataPanel");
            if (panel != null)
            {
                if (panel.RenderTransform is CompositeTransform transform) x = transform.TranslateX;
                opacity = panel.Opacity;
            }
        }
        catch { }
        try { _activePageTransition?.Stop(); } catch { }
        _activePageTransition = null;
        return (x, opacity);
    }

    // Exit glide for the departing panel: from the CAPTURED live values to
    // the exit target (TranslateX +22, Opacity 0) over 160ms, tracked as the
    // active page transition so a re-enter can stop it cleanly.
    private void BeginPlaylistDetailPanelExit(UIElement? detailRoot, double fromX, double fromOpacity)
    {
        if (detailRoot == null) return;
        var panel = FindNamedDescendant<FrameworkElement>(detailRoot, "DetailHeroMetadataPanel");
        if (panel == null) return;
        // Capture (don't bump) the reverse transition generation: bumping here
        // would invalidate the reverse flight's own retry guard.
        int generation = _transitionGen;
        ++_fullPlayerEntranceGeneration;
        try
        {
            var transform = panel.RenderTransform as CompositeTransform ?? new CompositeTransform();
            panel.RenderTransform = transform;
            transform.TranslateX = fromX;
            panel.Opacity = fromOpacity;

            var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
            var slide = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = fromX,
                To = 22,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(slide, panel);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(slide, "(UIElement.RenderTransform).(CompositeTransform.TranslateX)");
            var fade = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
            {
                From = fromOpacity,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(160),
                EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase { EasingMode = Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut }
            };
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(fade, panel);
            Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(slide);
            storyboard.Children.Add(fade);
            storyboard.Completed += (_, _) =>
            {
                if (generation != _transitionGen) return;
                if (ReferenceEquals(_activePageTransition, storyboard)) _activePageTransition = null;
            };
            _activePageTransition = storyboard;
            storyboard.Begin();
        }
        catch { }
    }

    private static void ResetPlaylistCardHoverScale(DependencyObject? source)
    {
        var card = FindPlaylistCardContainer(source);
        if (card == null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(card);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
        }
        catch { }
    }

    private static void HideLivePlaylistDestArt(FrameworkElement? element)
    {
        if (element == null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 0f;
        }
        catch { }
        try { element.Opacity = 0; } catch { }
    }

    private static void ShowLivePlaylistDestArt(FrameworkElement? element)
    {
        if (element == null) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
        }
        catch { }
        try { element.Opacity = 1; } catch { }
    }

    private async Task ExecutePlaylistForwardHeroAsync(FrameworkElement? artwork, LibraryNavigationItem item, NavigationState route, bool fromPopup, DependencyObject? clickedElement = null)
    {
        ResetPlaylistCardHoverScale(clickedElement ?? (DependencyObject?)artwork);
        Rect sourceRect = default;
        bool hasSource = false;
        try
        {
            // Settle the source surface first: a pending layout pass (rail
            // resize, card hover transform) would otherwise skew the launch
            // rect. Measurement stays relative to the hero canvas overlay.
            if (fromPopup)
            {
                PlaylistsOverlayGrid.UpdateLayout();
                PlaylistsPopupHost.UpdateLayout();
            }
            else
            {
                ShellContent.Home?.UpdateLayout();
            }
            if ((artwork == null || artwork.ActualWidth <= 0 || artwork.ActualHeight <= 0) && clickedElement != null)
                artwork = ResolvePlaylistCardArtwork(clickedElement);
            if (artwork != null && artwork.ActualWidth > 0 && artwork.ActualHeight > 0)
            {
                sourceRect = MeasureInHeroCanvas(artwork);
                hasSource = sourceRect.Width > 0 && sourceRect.Height > 0;
            }
        }
        catch { }

        // Last resort: derive the 42x42 source rect from the card bounds so
        // the flight always has a real source (never fails silently).
        if (!hasSource && clickedElement != null)
        {
            try
            {
                var card = FindPlaylistCardContainer(clickedElement);
                if (card != null && card.ActualWidth > 0 && card.ActualHeight > 0)
                {
                    var cardRect = MeasureInHeroCanvas(card);
                    if (cardRect.Width > 0 && cardRect.Height > 0)
                    {
                        sourceRect = new Rect(cardRect.X + 12, cardRect.Y + (cardRect.Height - 42) / 2, 42, 42);
                        hasSource = true;
                    }
                }
            }
            catch { }
        }

        // Purge stale Album/Artist hero state (e.g. returning from
        // album_detail/artist_detail via the Playlists popup): a stale
        // _activeDetailArtworkTarget must never be mistaken for the live
        // playlist destination artwork. CancelHeroTransition preserves
        // PlaylistMorphBorder in the canvas.
        _activeDetailArtworkTarget = null;
        try { CancelHeroTransition(force: true); } catch { }
        _activeDetailArtworkTarget = null;

        _playlistHeroEntered = true;
        int transitionGen = ++_transitionGen;
        _heroOpenedFromPopup = fromPopup;
        _activeMorphPlaylistId = item.Id;
        _heroItemKind = "playlist";

        if (hasSource)
        {
            sourceRect = SanitizeFlightRect(sourceRect, new Rect(140, 380, 42, 42));
            if (artwork != null) artwork.Opacity = 0;
            ShowPlaylistMorphTileAt(sourceRect, 10);
            StagePlaylistCardExit(clickedElement ?? (DependencyObject?)artwork);
        }
        if (fromPopup) HidePlaylistsPopup();

        _heroTransitionPreparedForNavigation = true;
        _playlistHeroEntrancePending = true; // PresentRouteView stages the panel hidden at mount
        await NavigateAsync(route);
        if (transitionGen != _transitionGen) return; // rapid Back superseded this enter: reverse owns the UI now

        var pageRoot = RouteContentHost.Content as FrameworkElement;
        var liveDestArt = pageRoot != null
            ? FindDescendantByName(pageRoot, "PlaylistDetailHeroArtBorder") as FrameworkElement
            : null;
        liveDestArt ??= _activeDetailArtworkTarget as FrameworkElement;
        if (liveDestArt != null) _activeDetailArtworkTarget = liveDestArt;
        ResetPlaylistDetailVisuals(pageRoot);
        if (liveDestArt != null)
        {
            pageRoot?.UpdateLayout();
            liveDestArt.UpdateLayout();
            HideLivePlaylistDestArt(liveDestArt);
        }
        StagePlaylistDetailPanel(pageRoot); // reset restored Opacity 1: re-stage before any await below
        var destTile = liveDestArt;
        Rect destRect = new Rect(336, 128, 256, 256);
        bool measured = false;
        try
        {
            if (destTile != null && destTile.ActualWidth > 0)
            {
                destRect = MeasureInHeroCanvas(destTile);
                measured = destRect.Width > 0 && destRect.Height > 0;
            }
        }
        catch { }

        if (!measured && destTile != null)
        {
            var completion = new TaskCompletionSource<bool>();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (transitionGen != _transitionGen) { completion.TrySetResult(true); return; } // superseded: mutate nothing
                try
                {
                    ResetPlaylistDetailVisuals(pageRoot);
                    destTile.UpdateLayout();
                    HideLivePlaylistDestArt(destTile);
                    StagePlaylistDetailPanel(pageRoot); // reset restored Opacity 1: re-stage hidden
                    if (destTile.ActualWidth > 0)
                    {
                        destRect = MeasureInHeroCanvas(destTile);
                        measured = destRect.Width > 0 && destRect.Height > 0;
                    }
                }
                catch { }
                completion.TrySetResult(true);
            });
            await completion.Task;
        }

        if (transitionGen != _transitionGen) return; // rapid Back during dest measurement
        AnimatePlaylistDetailPanelIn(pageRoot);

        if (!hasSource)
        {
            ShowLivePlaylistDestArt(destTile);
            RestorePlaylistMorphFadedTexts();
            RestorePlaylistMorphCard();
            return;
        }

        HideLivePlaylistDestArt(destTile);
        sourceRect = SanitizeFlightRect(sourceRect, new Rect(140, 380, 42, 42));
        destRect = SanitizeFlightRect(destRect, new Rect(336, 128, 256, 256));
        var capturedDest = destTile;
        _morphIsReverse = false;
        RunPlaylistHeroFlight(sourceRect, destRect, 10.0, 16.0, 320.0, () =>
        {
            ShowLivePlaylistDestArt(capturedDest);
            RestorePlaylistMorphFadedTexts();
            RestorePlaylistMorphCard();
        });
    }

    // Reverse return: measure dest first, pop back, reopen popup (if from
    // popup), resolve the target tile (sync or one Low-priority retry holding
    // the tile at dest), then fly home. Every failure path collapses the
    // morph tile so it can never freeze on screen.
    private async Task ExecutePlaylistReverseHeroBackAsync()
    {
        // Rapid-back: invalidate every in-flight enter completion FIRST, then
        // capture the panel's LIVE TranslateX/Opacity before stopping its
        // storyboard — the reset below would otherwise snap it to neutral.
        int reverseGen = ++_transitionGen;
        var detailRoot = _routeOverlayView ?? RouteContentHost.Content as FrameworkElement;

        // 1) Capture the morph tile's LIVE pose first, while the forward
        //    flight may still be animating it (visual.Offset/Scale read the
        //    live animated values).
        Rect? liveMorphRect = null;
        if (_playlistMorphFlightActive)
        {
            try
            {
                var morphVisual = ElementCompositionPreview.GetElementVisual(PlaylistMorphBorder);
                double liveScale = Math.Clamp(morphVisual.Scale.X, 0.05, 2.0);
                var capturedLiveRect = new Rect(morphVisual.Offset.X, morphVisual.Offset.Y, 256 * liveScale, 256 * liveScale);
                if (capturedLiveRect.Width > 0 && capturedLiveRect.Height > 0) liveMorphRect = capturedLiveRect;
            }
            catch { }
        }

        // 2) Stop the forward flight cleanly on this same frame and DISCARD
        //    its completion callback (generation bump makes its batch a
        //    no-op): its FinishPlaylistHeroFlight would otherwise fire
        //    during the NavigateAsync await below and flash the destination
        //    artwork back into its slot for a frame.
        _playlistHeroFlightGen++;
        StopPlaylistMorphAnimations();
        _playlistMorphFlightActive = false;
        ClearActiveFlightHooks();

        var (panelExitX, panelExitOpacity) = CaptureAndStopPlaylistPanelTransition(detailRoot);
        var liveDestArt = detailRoot != null
            ? FindDescendantByName(detailRoot, "PlaylistDetailHeroArtBorder") as FrameworkElement
            : null;
        if (liveDestArt != null) _activeDetailArtworkTarget = liveDestArt;
        var destTile = liveDestArt ?? _activeDetailArtworkTarget as FrameworkElement;
        bool canReverse = _navigationHistory.Count > 0;

        ResetPlaylistDetailVisuals(detailRoot);
        if (canReverse)
        {
            // The reset restores Opacity 1 bases: re-hide the destination
            // artwork IMMEDIATELY (same synchronous frame, before any await)
            // so it can never flash back into its slot.
            HideLivePlaylistDestArt(destTile);
        }
        else
        {
            ShowLivePlaylistDestArt(destTile);
        }
        BeginPlaylistDetailPanelExit(detailRoot, panelExitX, panelExitOpacity);
        // Pin the detail layout before measuring the landing square so the
        // reverse flight starts from the artwork's final on-screen rect.
        detailRoot?.UpdateLayout();
        liveDestArt?.UpdateLayout();
        Rect destRect = new Rect(336, 128, 256, 256);
        bool hasDestRect = false;
        try
        {
            if (destTile != null && destTile.ActualWidth > 0)
            {
                destRect = MeasureInHeroCanvas(destTile);
                hasDestRect = destRect.Width > 0 && destRect.Height > 0;
            }
        }
        catch { }

        if (liveMorphRect is { } liveRect) destRect = liveRect;
        destRect = SanitizeFlightRect(destRect, new Rect(336, 128, 256, 256));

        // 3) Keep the morph tile CONTINUOUSLY visible at the captured live
        //    pose from this frame onward — it carries the artwork through
        //    the navigation await until the reverse flight takes over from
        //    this exact rect. Zero gap, zero flash.
        if (canReverse && (hasDestRect || liveMorphRect is not null))
        {
            HeroTransitionCanvas.Visibility = Visibility.Visible;
            UpdateHeroOverlayClip();
            ShowPlaylistMorphTileAt(destRect, 16);
        }
        bool fromPopup = _heroOpenedFromPopup;
        int targetId = _activeMorphPlaylistId > 0 ? _activeMorphPlaylistId : _currentRoute.Id;

        if (_navigationHistory.Count == 0)
        {
            _playlistHeroEntered = false;
            _heroOpenedFromPopup = false;
            return;
        }
        var previousRoute = _navigationHistory.Pop();
        _heroTransitionPreparedForNavigation = true;
        await NavigateAsync(previousRoute, pushHistory: false, isBackNavigation: true);

        FrameworkElement? targetArt = null;
        if (fromPopup)
        {
            EnsurePlaylistsOverlayGrid();
            PlaylistsOverlayGrid.Visibility = Visibility.Visible;
            PlaylistsOverlayGrid.Opacity = 1;
            PlaylistsOverlayGrid.UpdateLayout();
            PlaylistsPopupHost.UpdateLayout();
            targetArt = FindPlaylistTileById(PlaylistsOverlayGrid, targetId);
        }
        else
        {
            if (ShellContent.Home != null) ShellContent.Home.RenderTransform = null;
            ShellContent.Home?.UpdateLayout();
            targetArt = FindHomePlaylistTileById(targetId);
        }

        if (targetArt == null)
        {
            ShowPlaylistMorphTileAt(destRect, 16);
            bool capturedFromPopup = fromPopup;
            int capturedId = targetId;
            Rect capturedDest = destRect;
            int retryAttempt = 0;
            void RetryFindTarget()
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (reverseGen != _transitionGen) return; // superseded by a newer enter/exit
                    if (capturedFromPopup)
                    {
                        PlaylistsOverlayGrid.UpdateLayout();
                        PlaylistsPopupHost.UpdateLayout();
                    }
                    else
                    {
                        ShellContent.Home?.UpdateLayout();
                    }
                    var retryArt = capturedFromPopup
                        ? FindPlaylistTileById(PlaylistsOverlayGrid, capturedId)
                        : FindHomePlaylistTileById(capturedId);
                    if (retryArt == null)
                    {
                        // Stable-ID re-resolution: containers may still be
                        // realizing after the popup reopens; retry a few
                        // layout ticks before giving up to the fade-in.
                        if (++retryAttempt < 6)
                        {
                            RetryFindTarget();
                            return;
                        }
                        CollapsePlaylistMorphTile();
                        _playlistHeroEntered = false;
                        _heroOpenedFromPopup = false;
                        _activeMorphPlaylistId = 0;
                        PlayReturningViewFadeIn();
                        return;
                    }
                    LaunchPlaylistReverseFlight(capturedDest, retryArt, capturedFromPopup);
                });
            }
            RetryFindTarget();
            return;
        }

        LaunchPlaylistReverseFlight(destRect, targetArt, fromPopup);
    }

    private void LaunchPlaylistReverseFlight(Rect destRect, FrameworkElement targetArt, bool fromPopup)
    {
        Rect targetRect;
        ResetPlaylistCardHoverScale(targetArt);
        try { targetRect = MeasureInHeroCanvas(targetArt); }
        catch { CollapsePlaylistMorphTile(); _playlistHeroEntered = false; _heroOpenedFromPopup = false; return; }
        targetRect = SanitizeFlightRect(targetRect, new Rect(140, 380, 42, 42));
        targetArt.Opacity = 0;
        var targetCard = FindPlaylistCardContainer(targetArt);
        StagePlaylistCardReturn(targetCard);
        RunPlaylistHeroFlight(destRect, targetRect, 16.0, 10.0, 300.0, () =>
        {
            targetArt.Opacity = 1;
            RestorePlaylistMorphFadedTexts();
            PlayPlaylistCardLandingSettle(_playlistMorphCard);
            _playlistHeroEntered = false;
            _heroOpenedFromPopup = false;
            _activeMorphPlaylistId = 0;
        }, trackElement: targetArt);
        AnimatePlaylistCardReturnInAsync(targetCard, _playlistHeroFlightGen);
    }

    private static FrameworkElement? FindPlaylistTileById(DependencyObject root, int playlistId)
    {
        FrameworkElement? MatchTile(FrameworkElement container)
        {
            return FindDescendantByPredicate(container, e => e is Border b
                && b.ActualWidth > 5 && b.ActualHeight > 5
                && Math.Abs(b.ActualWidth - b.ActualHeight) < 1
                && b.ActualWidth <= 60);
        }

        if (root is FrameworkElement rootElement
            && rootElement.DataContext is ArtworkNavigationItem rootItem
            && rootItem.Item.Id == playlistId)
        {
            var own = MatchTile(rootElement);
            if (own != null) return own;
        }
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe
                && fe.DataContext is ArtworkNavigationItem item
                && string.Equals(item.Item.Kind, "playlist", StringComparison.OrdinalIgnoreCase)
                && item.Item.Id == playlistId)
            {
                var tile = MatchTile(fe);
                if (tile != null) return tile;
            }
            var found = FindPlaylistTileById(child, playlistId);
            if (found != null) return found;
        }
        return null;
    }

    private void PrepareDetailForwardTransition(
        ListView sourceList,
        ListViewItem? source,
        ArtworkNavigationItem item,
        string kind,
        string key,
        NavigationState destinationRoute)
    {
        CancelHeroTransition(force: true);
        _heroSourceContexts.Remove(HeroDetailContextKey(destinationRoute));
        source ??= sourceList.ContainerFromItem(item) as ListViewItem;
        if (source is null
            || (!Equals(source.Content, item)
                && !Equals(source.DataContext, item)
                && !Equals(sourceList.ItemFromContainer(source), item)))
        {
            LogHero($"[HERO] ABORT: ForwardPrep - clicked item container was not resolved (sourceNull={source is null}).");
            return;
        }

        var artwork = FindDescendantByName(source, "CardArtworkHost");
        if (artwork is null)
        {
            LogHero("[HERO] ABORT: ForwardPrep - CardArtworkHost was not found.");
            return;
        }

        ResetGridCardScaleImmediate(source);
        var sourceBounds = GetHeroBounds(artwork);
        _heroImageSource = GetHeroImageSource(artwork) ?? item.Artwork;
        LogHero($"[HERO] 1.ForwardPrep: kind={kind} key={key} route={destinationRoute.Page}/{destinationRoute.Key} startBounds={FormatHeroBounds(sourceBounds)} hasImage={_heroImageSource is not null}");
        if (!IsValidHeroBounds(sourceBounds))
        {
            LogHero($"[HERO] ABORT: ForwardPrep - source bounds are empty or invalid ({FormatHeroBounds(sourceBounds)}).");
            return;
        }

        _heroSourceHost = artwork;
        _heroSourceList = sourceList;
        _heroTargetItem = item;
        _heroItemId = key;
        _heroItemKind = kind;
        _heroIsArtist = string.Equals(kind, "artist", StringComparison.OrdinalIgnoreCase);
        _heroIsReverse = false;
        _heroTransitionPending = true;
        _heroStartBounds = sourceBounds;
        _heroSavedSourceBounds = sourceBounds;

        // No frame-0 estimate launch: the flying element stays staged
        // stationary over the source tile (card created at sourceBounds /
        // morph tile posed at sourceBounds) and ONE flight starts from
        // the live measured destination in TryStartPendingDetailTransition
        // once layout settles - no estimate, no mid-flight retarget snap.
        _heroDestMeasureRetried = false;
        if (string.Equals(kind, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            // Unified playlist pipeline (mirrors WPF StartPlaylistMorph):
            // morph border only, never the generic floating card.
            if (_heroFloatingCard != null) _heroFloatingCard.Visibility = Visibility.Collapsed;
            ShowPlaylistMorphTileAt(sourceBounds, 10);
        }
        else
        {
            CreateHeroFloatingCard(sourceBounds);
        }

        // Register source conceal only after `StartHeroAnimation` reset has run;
        // `ConcealHeroSourceAfterFirstRender` handles albums, artist uses HideHeroElement.
        if (_heroItemKind == "album")
            ConcealHeroSourceAfterFirstRender(artwork, _heroTransitionGeneration); // no one-frame source/floating blank
        else
            HideHeroElement(artwork);

        _heroSourceContexts[HeroDetailContextKey(destinationRoute)] = new HeroSourceContext(
            sourceBounds,
            key,
            kind,
            RouteKey(_currentRoute));
        _heroTransitionPreparedForNavigation = true;
    }

    private bool IsPendingForwardHero(NavigationState state) =>
        _heroTransitionPending
        && !_heroIsReverse
        && (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase)
            ? state.Page == "playlist_detail"
                && string.Equals(state.Id.ToString(), _heroItemId, StringComparison.OrdinalIgnoreCase)
            : state.Page == (_heroItemKind == "artist" ? "artist_detail" : "album_detail")
                && string.Equals(_heroItemId, state.Key, StringComparison.OrdinalIgnoreCase));

    private void ConcealHeroSourceAfterFirstRender(FrameworkElement source, int generation)
    {
        if (_heroSourceConcealRenderingHandler is not null)
        {
            CompositionTarget.Rendering -= _heroSourceConcealRenderingHandler;
            _heroSourceConcealRenderingHandler = null;
        }

        bool renderedOnce = false;
        _heroSourceConcealRenderingHandler = (_, _) =>
        {
            if (!renderedOnce)
            {
                renderedOnce = true; // allow one frame with both source + floating image
                return;
            }

            if (_heroSourceConcealRenderingHandler is not null)
            {
                CompositionTarget.Rendering -= _heroSourceConcealRenderingHandler;
                _heroSourceConcealRenderingHandler = null;
            }
            if (generation != _heroTransitionGeneration
                || !_heroTransitionPending
                || _heroIsReverse
                || _heroItemKind != "album")
                return;
            HideHeroElement(source, restoreOpacity: 1, hiddenOpacity: 0); // only after floating image rendered
        };
        CompositionTarget.Rendering += _heroSourceConcealRenderingHandler;
    }

    /// <summary>Immediate Hero uses `GetDeterministicDetailHeroBounds`;
    /// measured destination is only used when no frame-0 animation was started.</summary>
    // Deterministic pre-measurement settlement for detail entry: scroll
    // reset to top + neutral root transforms, so the hero art element sits
    // at its exact resting layout rect before any bounds are measured.
    // (Visual.Offset is layout-owned and intentionally untouched.)
    private static void ResetDetailScrollAndTransforms(FrameworkElement? view)
    {
        if (view == null) return;
        try
        {
            foreach (var scroller in FindDescendants<ScrollViewer>(view))
            {
                try { scroller.ChangeView(null, 0, null, true); } catch { }
            }
        }
        catch { }
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(view);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            // NOTE: opacity is intentionally NOT forced here - callers pass
            // the destination hero element, whose concealment (HideHeroElement)
            // must survive measurement until the flight lands.
        }
        catch { }
    }

    private void VerifyHeroLanding(FrameworkElement? element, Rect expected, string label)
    {
        if (element == null) return;
        try
        {
            var live = GetHeroBounds(element);
            double drift = Math.Max(Math.Abs(live.X - expected.X), Math.Abs(live.Y - expected.Y));
            LogHero($"[HERO] LandingCheck {label}: drift={drift:F2} live={FormatHeroBounds(live)} expected={FormatHeroBounds(expected)}");
        }
        catch { }
    }

    private void TryStartPendingDetailTransition(UIElement target)
    {
        if (!_heroTransitionPending || _heroIsReverse) return;

        if (target is not FrameworkElement destination)
        {
            LogHero("[HERO] ABORT: ForwardStart - destination artwork is not a FrameworkElement.");
            if (!_heroAnimationStarted) CancelHeroTransition();
            return;
        }

        if (!IsPendingForwardHero(_currentRoute))
        {
            LogHero($"[HERO] ABORT: ForwardStart - current route ({_currentRoute.Page}/{_currentRoute.Key}) does not match captured item ({_heroItemKind}/{_heroItemId}).");
            if (!_heroAnimationStarted) CancelHeroTransition();
            return;
        }

        _heroDestinationHost = destination;
        HideHeroElement(destination, restoreOpacity: 1, hiddenOpacity: 0.01);

        if (_heroAnimationStarted)
        {
            // The single measured flight is already running; registering the
            // destination above still guarantees concealment + restoration.
            return;
        }

        ResetDetailScrollAndTransforms(RouteContentHost.Content as FrameworkElement);
        ResetDetailScrollAndTransforms(destination);
        RootGrid.UpdateLayout();
        destination.UpdateLayout();
        var destinationBounds = GetHeroBounds(destination);
        if (!IsValidHeroBounds(destinationBounds)
            || destinationBounds.Width <= 1
            || destinationBounds.Height <= 1)
        {
            if (!_heroDestMeasureRetried)
            {
                // First realization hasn't settled yet; defer one layout
                // tick and measure again instead of flying to a stale rect.
                _heroDestMeasureRetried = true;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => TryStartPendingDetailTransition(target));
                return;
            }
            LogHero($"[HERO] ABORT: ForwardStart - invalid destination bounds={FormatHeroBounds(destinationBounds)}.");
            CancelHeroTransition();
            return;
        }

        LogHero($"[HERO] ForwardTarget: bounds={FormatHeroBounds(destinationBounds)}");
        if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase))
            StartPlaylistHeroFlight(_heroStartBounds, destinationBounds, reverse: false);
        else
            if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase))
            StartPlaylistHeroFlight(_heroStartBounds, destinationBounds, reverse: true);
        else
            StartHeroAnimation(_heroStartBounds, destinationBounds);
    }

    private void PrepareDetailReturnTransition(NavigationState target)
    {
        if (_heroIsReverse && (_heroTransitionPending || _heroAnimationStarted))
            return;
        bool isPlaylistDetail = string.Equals(_currentRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase) || _playlistHeroEntered);
        if ((_currentRoute.Page is not ("album_detail" or "artist_detail") && !isPlaylistDetail)
            || _activeDetailArtworkTarget is not FrameworkElement detailArtwork)
        {
            LogHero($"[HERO] ABORT: ReversePrep - current detail artwork is unavailable (page={_currentRoute.Page}, targetNull={_activeDetailArtworkTarget is null}).");
            return;
        }

        bool matchingGrid = target.Page == "library"
            && ((target.Tab == "artists" && _currentRoute.Page == "artist_detail")
                || (target.Tab == "albums" && _currentRoute.Page == "album_detail"));
        bool matchingArtistAlbums = target.Page == "artist_detail"
            && target.DetailTab == "albums"
            && _currentRoute.Page == "album_detail";
        bool matchingPlaylist = isPlaylistDetail && (_heroOpenedFromPopup || target.Page == "home");
        if (!matchingGrid && !matchingArtistAlbums && !matchingPlaylist)
        {
            LogHero($"[HERO] ABORT: ReversePrep - Back target ({target.Page}/{target.Tab}/{target.DetailTab}) is not a matching grid or artist-albums route.");
            return;
        }

        string itemId = isPlaylistDetail ? _currentRoute.Id.ToString() : (_currentRoute.Key ?? _currentRoute.Label ?? string.Empty);
        string itemKind = isPlaylistDetail ? "playlist" : (_currentRoute.Page == "artist_detail" ? "artist" : "album");
        var startBounds = GetHeroBounds(detailArtwork);
        LogHero($"[HERO] 1.ReversePrep: kind={itemKind} key={itemId} startBounds={FormatHeroBounds(startBounds)} hasImage={GetHeroImageSource(detailArtwork) is not null}");
        if (!IsValidHeroBounds(startBounds))
        {
            LogHero($"[HERO] ABORT: ReversePrep - detail artwork bounds are empty or invalid ({FormatHeroBounds(startBounds)}).");
            return;
        }

        string contextKey = HeroDetailContextKey(_currentRoute);
        if (!_heroSourceContexts.TryGetValue(contextKey, out var sourceContext)
            || !string.Equals(sourceContext.ItemId, itemId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(sourceContext.ItemKind, itemKind, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(sourceContext.SourceRouteKey, RouteKey(target), StringComparison.OrdinalIgnoreCase)
            || !IsValidHeroBounds(sourceContext.Bounds))
        {
            LogHero($"[HERO] ABORT: ReversePrep - saved source context does not match return route (contextKey={contextKey}).");
            return;
        }

        var imageSource = GetHeroImageSource(detailArtwork);
        CancelHeroTransition(force: true);
        _heroSourceHost = detailArtwork;
        _heroItemId = itemId;
        _heroItemKind = itemKind;
        _heroIsArtist = string.Equals(itemKind, "artist", StringComparison.OrdinalIgnoreCase);
        _heroIsReverse = true;
        _heroTransitionPending = true;
        _heroStartBounds = startBounds;
        _heroSavedSourceBounds = sourceContext.Bounds;
        _heroReturnContextRouteKey = contextKey;
        _heroImageSource = imageSource;

        if (string.Equals(itemKind, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            if (_heroFloatingCard != null) _heroFloatingCard.Visibility = Visibility.Collapsed;
            ShowPlaylistMorphTileAt(startBounds, 16);
        }
        else
        {
            CreateHeroFloatingCard(startBounds);
        }
        HideHeroElement(detailArtwork);

        _heroTransitionPreparedForNavigation = true;
    }

    private void TryStartReturnTransition(DependencyObject page)
    {
        if (!_heroTransitionPending || !_heroIsReverse || _heroAnimationStarted
            || _heroReturnResolved || _heroDestinationResolutionQueued || string.IsNullOrEmpty(_heroItemId))
            return;

        // Home reverse: playlist cards are Buttons in an ItemsControl, not
        // ListView containers — resolve the tile directly by playlist id.
        if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase)
            && !_heroOpenedFromPopup
            && int.TryParse(_heroItemId, out int homePlaylistId))
        {
            var homeTile = FindHomePlaylistTileById(homePlaylistId);
            if (homeTile != null)
            {
                _heroDestinationHost = homeTile;
                HideHeroElement(homeTile, restoreOpacity: 1, hiddenOpacity: 0.01);
                _heroReturnResolved = true;
                QueueHeroDestinationResolution(() =>
                {
                    var liveBounds = GetHeroBounds(homeTile);
                    if (IsValidHeroBounds(liveBounds))
                    {
                        if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase))
                            StartPlaylistHeroFlight(_heroStartBounds, liveBounds, reverse: true);
                        else
                            StartHeroAnimation(_heroStartBounds, liveBounds);
                    }
                    else
                        CancelHeroTransition();
                });
                return;
            }
        }

        IEnumerable<ListView> pageLists = page is ListView rootList
            ? new[] { rootList }.Concat(FindDescendants<ListView>(page))
            : FindDescendants<ListView>(page);
        IEnumerable<ListView> lists = string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase)
            && _heroOpenedFromPopup && _playlistsPopupList != null
            ? new[] { _playlistsPopupList }.Concat(pageLists)
            : pageLists;
        foreach (var list in lists)
        {
            for (int index = 0; index < list.Items.Count; index++)
            {
                if (list.Items[index] is not ArtworkNavigationItem item
                    || !string.Equals(item.Kind, _heroItemKind, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool idMatches = string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase)
                    ? string.Equals(item.Item.Id.ToString(), _heroItemId, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(item.Item.Key, _heroItemId, StringComparison.OrdinalIgnoreCase);
                if (!idMatches) continue;

                _heroTargetItem = item;
                _heroDestinationList = list;
                if (list.ContainerFromItem(item) is ListViewItem container
                    && (Equals(container.Content, item)
                        || Equals(container.DataContext, item)
                        || Equals(list.ItemFromContainer(container), item)))
                {
                    var artwork = FindDescendantByName(container, "CardArtworkHost");
                    if (artwork is not null)
                    {
                        _heroDestinationHost = artwork;
                        HideHeroElement(artwork, restoreOpacity: 1, hiddenOpacity: 0.01);
                    }
                }
                _heroReturnResolved = true;
                QueueHeroDestinationResolution(() => ResolveReturnHeroDestination(list, item));
                return;
            }
        }

        _heroReturnResolved = true;
        QueueHeroDestinationResolution(() => ResolveReturnHeroDestination(null, null));
    }

    private static bool IsValidGridReturnBounds(Rect bounds) =>
        IsValidHeroBounds(bounds)
        && bounds.Width > 1
        && bounds.Height > 1
        && !(bounds.X <= 2 && bounds.Y <= 2);

    private void ResolveReturnHeroDestination(ListView? list, ArtworkNavigationItem? item)
    {
        ScrollViewer? scrollViewer = null;
        if (list is not null && item is not null)
        {
            if (list.Tag is NavigationState listState)
                UpdateCollectionGridLayout(list, listState);
            RootGrid.UpdateLayout();
            list.UpdateLayout();
            bool needsScrollIntoView = true;
            if (list.ContainerFromItem(item) is ListViewItem existingContainer
                && (Equals(existingContainer.Content, item)
                    || Equals(existingContainer.DataContext, item)
                    || Equals(list.ItemFromContainer(existingContainer), item)))
            {
                var existingArtwork = FindDescendantByName(existingContainer, "CardArtworkHost");
                if (existingArtwork is not null && existingArtwork.ActualWidth > 0 && existingArtwork.ActualHeight > 0)
                {
                    var existingBounds = GetHeroBounds(existingArtwork);
                    double viewportHeight = HeroTransitionCanvas.ActualHeight > 0 ? HeroTransitionCanvas.ActualHeight : RootGrid.ActualHeight;
                    if (IsValidGridReturnBounds(existingBounds)
                        && existingBounds.Bottom > 0
                        && existingBounds.Top < viewportHeight)
                    {
                        needsScrollIntoView = false;
                    }
                }
            }

            if (needsScrollIntoView)
            {
                list.ScrollIntoView(item);
                RootGrid.UpdateLayout();
                list.UpdateLayout();
            }
            scrollViewer = FindDescendants<ScrollViewer>(list).FirstOrDefault();
        }
        else
        {
            RootGrid.UpdateLayout();
        }

        Rect destinationBounds = _heroSavedSourceBounds;
        bool usedSavedBounds = true;
        if (list is not null && item is not null
            && list.ContainerFromItem(item) is ListViewItem container
            && (Equals(container.Content, item)
                || Equals(container.DataContext, item)
                || Equals(list.ItemFromContainer(container), item)))
        {
            var artwork = FindDescendantByName(container, "CardArtworkHost");
            if (artwork is not null)
            {
                _heroDestinationHost = artwork;
                ResetGridCardScaleImmediate(container);
                HideHeroElement(artwork, restoreOpacity: 1, hiddenOpacity: 0.01);
                var liveBounds = GetHeroBounds(artwork);
                if (!IsValidGridReturnBounds(liveBounds))
                {
                    list.ScrollIntoView(item);
                    RootGrid.UpdateLayout();
                    list.UpdateLayout();
                    liveBounds = GetHeroBounds(artwork);
                }
                if (IsValidGridReturnBounds(liveBounds))
                {
                    destinationBounds = liveBounds;
                    usedSavedBounds = false;
                }
            }
        }

        _heroScrollViewer = scrollViewer;
        _heroInitialScrollX = scrollViewer?.HorizontalOffset ?? 0;
        _heroInitialScrollY = scrollViewer?.VerticalOffset ?? 0;

        if (!IsValidHeroBounds(destinationBounds))
        {
            LogHero($"[HERO] ABORT: ReverseStart - invalid live and saved destination bounds={FormatHeroBounds(destinationBounds)}.");
            CancelHeroTransition();
            return;
        }

        LogHero($"[HERO] ReverseTarget: bounds={FormatHeroBounds(destinationBounds)} usedSavedBounds={usedSavedBounds}");
        if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase) && usedSavedBounds)
        {
            // No live origin card (e.g. opened from the sidebar): skip the
            // morph flight cleanly instead of flying to a stale rect.
            CollapsePlaylistMorphTile();
            CompleteHeroTransition();
            PlayReturningViewFadeIn();
        }
        else if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase))
            StartPlaylistHeroFlight(_heroStartBounds, destinationBounds, reverse: true);
        else
            StartHeroAnimation(_heroStartBounds, destinationBounds);
    }

    private void QueueHeroDestinationResolution(Action resolve)
    {
        if (_heroDestinationResolutionQueued) return;
        _heroDestinationResolutionQueued = true;
        int generation = _heroTransitionGeneration;
        if (!_uiDispatcher.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (generation != _heroTransitionGeneration || !_heroTransitionPending)
            {
                LogHero($"[HERO] ABORT: DestinationResolution skipped (genMatch={generation == _heroTransitionGeneration}, pending={_heroTransitionPending}).");
                return;
            }
            _heroDestinationResolutionQueued = false;
            resolve();
        }))
        {
            _heroDestinationResolutionQueued = false;
            LogHero("[HERO] ABORT: DestinationResolution could not be queued.");
            App.WriteStartupTrace("Hero transition cancelled because destination resolution could not be queued.");
            CancelHeroTransition();
        }
    }

    // Dedicated playlist flight: PlaylistMorphBorder at natural dest size,
    // transform-only (Scale+Translate), radius compensated per tick.
    private void StartPlaylistHeroFlight(Rect fromRect, Rect toRect, bool reverse)
    {
        _morphIsReverse = reverse;
        RunPlaylistHeroFlight(fromRect, toRect,
            reverse ? 16.0 : 10.0, reverse ? 10.0 : 16.0,
            reverse ? 300.0 : 320.0,
            () => FinishPlaylistHeroFlight(reverse),
            trackElement: reverse ? _heroDestinationHost as FrameworkElement : null);
    }

    // Pure GPU composition flight: Offset/Scale/clip-radius keyframe
    // animations evaluated on the compositor thread. Zero per-frame XAML
    // mutations (no CompositionTarget.Rendering loop, no Border.CornerRadius
    // writes; XAML radius is 0 and rounding comes solely from the
    // CompositionGeometricClip). A generation-guarded scoped batch hides
    // the tile and reveals the landing artwork on completion.
    // The hero canvas spans the whole window; clip it to the center
    // content viewport (below the top header, above the MiniPlayer,
    // right of the sidebar) so flying artwork can never render over
    // the header, MiniPlayer, or sidebar.
    private void UpdateHeroOverlayClip()
    {
        try
        {
            if (RouteContentHost == null || RouteContentHost.Visibility != Visibility.Visible || RouteContentHost.ActualWidth <= 0 || RouteContentHost.ActualHeight <= 0) return;
            var rect = RouteContentHost.TransformToVisual(HeroTransitionCanvas)
                .TransformBounds(new Rect(0, 0, RouteContentHost.ActualWidth, RouteContentHost.ActualHeight));
            if (rect.Width <= 0 || rect.Height <= 0) return;
            HeroTransitionCanvas.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = rect };
        }
        catch { }
    }

    private static T? FindHeroAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        var current = element;
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private Rect GetHeroScrollViewportRect(FrameworkElement trackElement, Func<FrameworkElement, Rect> measure)
    {
        var scroller = FindHeroAncestor<ScrollViewer>(trackElement);
        if (scroller != null && scroller.ActualWidth > 0 && scroller.ActualHeight > 0)
        {
            try { return measure(scroller); } catch { }
        }
        return new Rect(-10000, -10000, 20000, 20000);
    }

    private static double HeroViewportOverlapFraction(Rect rect, Rect viewport)
    {
        double overlapW = Math.Max(0, Math.Min(rect.Right, viewport.Right) - Math.Max(rect.X, viewport.X));
        double overlapH = Math.Max(0, Math.Min(rect.Bottom, viewport.Bottom) - Math.Max(rect.Y, viewport.Y));
        double area = rect.Width * rect.Height;
        return area > 0 ? Math.Clamp((overlapW * overlapH) / area, 0.0, 1.0) : 0.0;
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / Math.Max(0.0001, edge1 - edge0), 0.0, 1.0);
        return t * t * (3 - 2 * t);
    }

    // Post-landing contrast recovery: fade the revealed target artwork from
    // its landed dimmed opacity back to full over 140ms, then rest clean.
    private static void RecoverLandedArtworkDim(FrameworkElement? element, double dimAmount)
    {
        if (element == null || dimAmount <= 0.02) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            double startOpacity = Math.Clamp(1.0 - dimAmount, 0.05, 1.0);
            var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(140);
            anim.InsertKeyFrame(0f, (float)startOpacity);
            anim.InsertKeyFrame(1f, 1f, visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f)));
            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                try
                {
                    visual.StopAnimation("Opacity");
                    visual.Opacity = 1f;
                    element.Opacity = 1;
                }
                catch { }
            };
            visual.Opacity = (float)startOpacity;
            visual.StartAnimation("Opacity", anim);
            batch.End();
        }
        catch { try { element.Opacity = 1; } catch { } }
    }

    private void RunPlaylistHeroFlight(Rect fromRect, Rect toRect, double fromVisualRadius, double toVisualRadius, double durationMs, Action? onComplete, FrameworkElement? trackElement = null)
    {
        UpdateHeroOverlayClip();
        int gen = ++_playlistHeroFlightGen;
        _playlistMorphFlightActive = true;
        _morphDestinationElement = trackElement;
        _activeFlightTrackElement = trackElement;
        fromRect = SanitizeFlightRect(fromRect, fromRect.Width >= 200 ? new Rect(336, 128, 256, 256) : new Rect(140, 380, 42, 42));
        toRect = SanitizeFlightRect(toRect, toRect.Width >= 200 ? new Rect(336, 128, 256, 256) : new Rect(140, 380, 42, 42));

        if (_heroFloatingCard != null) _heroFloatingCard.Visibility = Visibility.Collapsed;
        HeroTransitionCanvas.Visibility = Visibility.Visible;
        HeroTransitionCanvas.Opacity = 1;
        Canvas.SetZIndex(HeroTransitionCanvas, 999);
        if (PlaylistMorphBorder.Parent != HeroTransitionCanvas)
        {
            if (PlaylistMorphBorder.Parent is Panel oldParent) oldParent.Children.Remove(PlaylistMorphBorder);
            if (!HeroTransitionCanvas.Children.Contains(PlaylistMorphBorder)) HeroTransitionCanvas.Children.Add(PlaylistMorphBorder);
        }
        PlaylistMorphBorder.Visibility = Visibility.Visible;
        PlaylistMorphBorder.Opacity = 1;
        PlaylistMorphScrim.Opacity = 0;
        Canvas.SetZIndex(PlaylistMorphBorder, 999);
        if (PlaylistMorphBorder.Background == null)
        {
            PlaylistMorphBorder.Background = new Microsoft.UI.Xaml.Media.LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new Microsoft.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x4A, 0x7B, 0xF7), Offset = 0 },
                    new Microsoft.UI.Xaml.Media.GradientStop { Color = Windows.UI.Color.FromArgb(0xFF, 0x6C, 0x47, 0xE8), Offset = 1 }
                }
            };
        }
        PlaylistMorphBorder.Width = 256;
        PlaylistMorphBorder.Height = 256;
        Canvas.SetLeft(PlaylistMorphBorder, 0);
        Canvas.SetTop(PlaylistMorphBorder, 0);

        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(PlaylistMorphBorder);
            var compositor = visual.Compositor;
            var roundRect = EnsurePlaylistMorphRoundRect(visual);
            visual.CenterPoint = Vector3.Zero;
            ElementCompositionPreview.SetIsTranslationEnabled(PlaylistMorphBorder, true);

            double fromScale = Math.Clamp(fromRect.Width / 256.0, 0.05, 2.0);
            double toScale = Math.Clamp(toRect.Width / 256.0, 0.05, 2.0);
            double fromClipRadius = Math.Clamp(fromVisualRadius / Math.Max(fromScale, 0.05), 0.0, 140.0);
            double toClipRadius = Math.Clamp(toVisualRadius / Math.Max(toScale, 0.05), 0.0, 140.0);

            // Frame-0 pose so the first compositor frame is already correct.
            visual.Offset = new Vector3((float)fromRect.X, (float)fromRect.Y, 0f);
            visual.Scale = new Vector3((float)fromScale, (float)fromScale, 1f);
            roundRect.StopAnimation("CornerRadius");
            roundRect.CornerRadius = new Vector2((float)fromClipRadius, (float)fromClipRadius);

            if (trackElement != null)
            {
                RunPlaylistHeroFlightTracking(trackElement, fromRect, toRect, fromVisualRadius, toVisualRadius, durationMs, gen, onComplete);
                return;
            }

            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var duration = TimeSpan.FromMilliseconds(durationMs);

            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.Duration = duration;
            offsetAnim.InsertKeyFrame(0f, new Vector3((float)fromRect.X, (float)fromRect.Y, 0f));
            offsetAnim.InsertKeyFrame(1f, new Vector3((float)toRect.X, (float)toRect.Y, 0f), easing);

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = duration;
            scaleAnim.InsertKeyFrame(0f, new Vector3((float)fromScale, (float)fromScale, 1f));
            scaleAnim.InsertKeyFrame(1f, new Vector3((float)toScale, (float)toScale, 1f), easing);

            var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
            radiusAnim.Duration = duration;
            radiusAnim.InsertKeyFrame(0f, new Vector2((float)fromClipRadius, (float)fromClipRadius));
            radiusAnim.InsertKeyFrame(1f, new Vector2((float)toClipRadius, (float)toClipRadius), easing);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                if (gen != _playlistHeroFlightGen) return;
                if (toRect.Width >= 200)
                    VerifyHeroLanding(_activeDetailArtworkTarget as FrameworkElement, toRect, "playlist");
                PlaylistMorphBorder.Opacity = 0;
                onComplete?.Invoke();
            };
            visual.StartAnimation("Offset", offsetAnim);
            visual.StartAnimation("Scale", scaleAnim);
            roundRect.StartAnimation("CornerRadius", radiusAnim);
            batch.End();
        }
        catch
        {
            if (gen == _playlistHeroFlightGen)
            {
                PlaylistMorphBorder.Opacity = 0;
                onComplete?.Invoke();
            }
        }
    }

    // Reverse-only live tracking for the playlist morph: re-measure the
    // target tile every frame so scrolling mid-return moves the landing
    // rect with the card. Partial occlusion dims via the scrim while the
    // overlay clip cuts cleanly at the viewport edge; fully lost targets
    // fade out over the remaining frames.
    // Returning-view entrance suppression for hero returns: stop any
    // scale/translation/opacity entrance on the returning underlay, pin
    // neutral bases, and restore hit testing so scrolling is live for the
    // whole flight (the underlay was parked hit-test-disabled while the
    // detail overlay was mounted).
    private void SuppressReturningViewEntrance()
    {
        try
        {
            var underlay = _routeUnderlayView;
            if (underlay == null) return;
            var visual = ElementCompositionPreview.GetElementVisual(underlay);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Opacity = 1f;
            underlay.IsHitTestVisible = true;
        }
        catch { }
    }

    // Reverse-only live tracking, GPU-driven: native Composition keyframe
    // animations (compositor thread, zero per-frame UI-thread work). The
    // target is re-aimed ONLY when the user actually scrolls mid-flight
    // (ViewChanging), retargeting Offset/Scale/radius/scrim over the
    // remaining time from the current visual state. Partial occlusion
    // dims via the scrim (clipped cleanly by the overlay clip); fully
    // off-screen targets fade out over the remaining frames.
    private void RunPlaylistHeroFlightTracking(FrameworkElement trackElement, Rect fromRect, Rect toRect, double fromVisualRadius, double toVisualRadius, double durationMs, int gen, Action? onComplete)
    {
        var visual = ElementCompositionPreview.GetElementVisual(PlaylistMorphBorder);
        var scrimVisual = ElementCompositionPreview.GetElementVisual(PlaylistMorphScrim);
        var roundRect = EnsurePlaylistMorphRoundRect(visual);
        var baseTargetRect = toRect;
        var scroller = FindHeroAncestor<ScrollViewer>(trackElement);
        double initialScrollX = scroller?.HorizontalOffset ?? 0;
        double initialScrollY = scroller?.VerticalOffset ?? 0;
        var scrollViewportRect = GetHeroScrollViewportRect(trackElement, MeasureInHeroCanvas);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int retargetGen = 0;
        double landDim = 0;
        double landFraction = 1;
        EventHandler<ScrollViewerViewChangingEventArgs>? scrollHandler = null;

        void Retarget(Rect dest, double remainingMs)
        {
            int rg = ++retargetGen;
            double fraction = HeroViewportOverlapFraction(dest, scrollViewportRect);
            double targetDim;
            float targetOpacity;
            if (fraction <= 0.05)
            {
                targetOpacity = 0f;
                targetDim = 0.65;
            }
            else
            {
                targetOpacity = 1f;
                targetDim = (1.0 - fraction) * 0.48;
            }
            landDim = targetDim;
            landFraction = fraction;

            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var dur = TimeSpan.FromMilliseconds(Math.Max(16, remainingMs));
            double destScaleX = Math.Clamp(dest.Width / 256.0, 0.05, 2.0);
            double destScaleY = Math.Clamp(dest.Height / 256.0, 0.05, 2.0);
            double radiusTo = Math.Clamp(toVisualRadius / Math.Max(destScaleX, 0.05), 0.0, 140.0);

            var offsetAnim = compositor.CreateVector3KeyFrameAnimation();
            offsetAnim.Duration = dur;
            offsetAnim.InsertKeyFrame(0f, visual.Offset);
            offsetAnim.InsertKeyFrame(1f, new Vector3((float)dest.X, (float)dest.Y, 0f), easing);
            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = dur;
            scaleAnim.InsertKeyFrame(0f, visual.Scale);
            scaleAnim.InsertKeyFrame(1f, new Vector3((float)destScaleX, (float)destScaleY, 1f), easing);
            var radiusAnim = compositor.CreateVector2KeyFrameAnimation();
            radiusAnim.Duration = dur;
            radiusAnim.InsertKeyFrame(0f, roundRect.CornerRadius);
            radiusAnim.InsertKeyFrame(1f, new Vector2((float)radiusTo, (float)radiusTo), easing);
            var scrimAnim = compositor.CreateScalarKeyFrameAnimation();
            scrimAnim.Duration = dur;
            scrimAnim.InsertKeyFrame(0f, scrimVisual.Opacity);
            scrimAnim.InsertKeyFrame(1f, (float)targetDim, easing);
            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.Duration = dur;
            opacityAnim.InsertKeyFrame(0f, visual.Opacity);
            opacityAnim.InsertKeyFrame(1f, targetOpacity, easing);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                if (rg != retargetGen || gen != _playlistHeroFlightGen) return;
                if (scroller != null && scrollHandler != null)
                    scroller.ViewChanging -= scrollHandler;
                ClearActiveFlightHooks();
                onComplete?.Invoke();
                PlaylistMorphBorder.Opacity = 0;
                PlaylistMorphScrim.Opacity = 0;
                if (landDim > 0.02 && landFraction > 0.05)
                    RecoverLandedArtworkDim(trackElement, landDim);
            };
            visual.StartAnimation("Offset", offsetAnim);
            visual.StartAnimation("Scale", scaleAnim);
            roundRect.StartAnimation("CornerRadius", radiusAnim);
            scrimVisual.StartAnimation("Opacity", scrimAnim);
            visual.StartAnimation("Opacity", opacityAnim);
            batch.End();
        }

        _activeFlightTrackElement = trackElement;
        _morphDestinationElement = trackElement;
        visual.Opacity = 1f;
        scrimVisual.Opacity = 0f;
        Retarget(toRect, durationMs);

        if (scroller != null)
        {
            scrollHandler = (_, args) =>
            {
                if (gen != _playlistHeroFlightGen) return;
                double deltaX = args.NextView.HorizontalOffset - initialScrollX;
                double deltaY = args.NextView.VerticalOffset - initialScrollY;
                var dest = new Rect(baseTargetRect.X - deltaX, baseTargetRect.Y - deltaY, baseTargetRect.Width, baseTargetRect.Height);
                double remaining = Math.Max(16, durationMs - stopwatch.Elapsed.TotalMilliseconds);
                Retarget(dest, remaining);
            };
            scroller.ViewChanging += scrollHandler;
        }
    }

    private void ClearActiveFlightHooks()
    {
        _activeFlightTrackElement = null;
        _morphDestinationElement = null;
    }

    // Sidebar toggle DURING any morph/hero flight: NEVER re-aim at
    // intermediate pane-animation coordinates (stale collapsed-sidebar rect,
    // then a snap when the pane settles). Instead, on the toggle frame:
    //   1. bump flight generations (all pending retarget/SizeChanged/batch
    //      completions become no-ops),
    //   2. keep the detail-page artwork hidden on reverse flights,
    //   3. stop the flight and cross-fade the tile out (80ms) while the
    //      real destination is revealed in-place at its final layout spot,
    //   4. clear hooks and reset the tile via the normal hero completion.
    // The stored flight completion callback is intentionally DISCARDED:
    // invoking it would re-reveal the detail artwork (forward Finish) or
    // restore the source host — exactly the flash being eliminated.
    private void AbortActiveFlightForSidebarToggle()
    {
        bool morphActive = _playlistMorphFlightActive;
        bool genericActive = _heroAnimationStarted && _heroFloatingCard is not null;
        if (!morphActive && !genericActive) return;

        _playlistHeroFlightGen++;
        _heroTransitionGeneration++;

        if (morphActive)
        {
            bool reverse = _morphIsReverse;
            var destination = _morphDestinationElement
                ?? _activeFlightTrackElement
                ?? (reverse ? null : _activeDetailArtworkTarget as FrameworkElement);

            StopPlaylistMorphAnimations();
            _playlistMorphFlightActive = false;
            ClearActiveFlightHooks();

            // Reveal the real destination in-place (it layout-resolves to
            // its final expanded/collapsed position on its own).
            if (destination is not null)
            {
                try
                {
                    destination.Opacity = 1;
                    var destVisual = ElementCompositionPreview.GetElementVisual(destination);
                    destVisual.StopAnimation("Opacity");
                    destVisual.Opacity = 1f;
                }
                catch { }
            }
            if (reverse && _activeDetailArtworkTarget is FrameworkElement detailArt)
            {
                // Detail-page artwork stays hidden through the abort.
                HideLivePlaylistDestArt(detailArt);
            }
            RestorePlaylistMorphCard();
            RestorePlaylistMorphFadedTexts();
            FadeOutMorphTileAndReset();
            return;
        }

        // Generic hero flight: reveal destination host in-place, cross-fade
        // the floating card out, then run the normal completion cleanup.
        if (_heroDestinationHost is not null)
        {
            try { _heroDestinationHost.Opacity = 1; } catch { }
        }
        try
        {
            _heroFloatingVisual?.StopAnimation("Translation");
            _heroFloatingVisual?.StopAnimation("Scale");
        }
        catch { }
        ClearActiveFlightHooks();
        FadeOutFloatingCardAndComplete();
    }

    private void FadeOutMorphTileAndReset()
    {
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(PlaylistMorphBorder);
            double fromOpacity = visual.Opacity;
            if (fromOpacity <= 0.01)
            {
                PlaylistMorphBorder.Opacity = 0;
                CompleteHeroTransition();
                return;
            }
            var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(80);
            anim.InsertKeyFrame(0f, (float)fromOpacity);
            anim.InsertKeyFrame(1f, 0f, visual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f)));
            var batch = visual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                PlaylistMorphBorder.Opacity = 0;
                StopPlaylistMorphAnimations();
                CompleteHeroTransition();
            };
            visual.StartAnimation("Opacity", anim);
            batch.End();
        }
        catch
        {
            PlaylistMorphBorder.Opacity = 0;
            CompleteHeroTransition();
        }
    }

    private void FadeOutFloatingCardAndComplete()
    {
        var card = _heroFloatingCard;
        var cardVisual = _heroFloatingVisual;
        if (card == null || cardVisual == null)
        {
            CompleteHeroTransition();
            return;
        }
        try
        {
            double fromOpacity = cardVisual.Opacity;
            if (fromOpacity <= 0.01)
            {
                CompleteHeroTransition();
                return;
            }
            var anim = cardVisual.Compositor.CreateScalarKeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(80);
            anim.InsertKeyFrame(0f, (float)fromOpacity);
            anim.InsertKeyFrame(1f, 0f, cardVisual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f)));
            var batch = cardVisual.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) => CompleteHeroTransition();
            cardVisual.StartAnimation("Opacity", anim);
            batch.End();
        }
        catch
        {
            CompleteHeroTransition();
        }
    }

    private void FinishPlaylistHeroFlight(bool reverse)
    {
        _playlistMorphFlightActive = false;
        ClearActiveFlightHooks();
        _playlistHeroFlightGen++;
        StopPlaylistMorphAnimations();
        PlaylistMorphBorder.Opacity = 0;
        if (_heroFloatingCard != null)
        {
            _heroFloatingCard.Visibility = Visibility.Collapsed;
            _heroFloatingCard.Opacity = 0;
        }
        if (reverse)
        {
            if (_heroDestinationHost != null)
            {
                var destVisual = ElementCompositionPreview.GetElementVisual(_heroDestinationHost);
                destVisual.StopAnimation("Opacity");
                _heroDestinationHost.Opacity = 1;
            }
            CompleteHeroTransition();
        }
        else
        {
            if (_activeDetailArtworkTarget is FrameworkElement artwork)
            {
                var artworkVisual = ElementCompositionPreview.GetElementVisual(artwork);
                artworkVisual.StopAnimation("Opacity");
                artwork.Opacity = 1;
            }
            CompleteHeroTransition();
        }
    }

    // Reverse-only live tracking for the generic Album/Artist flight:
    // re-measure the destination artwork every frame (300ms, bezier
    // .16,1,.3,1) so scrolling mid-return moves the landing rect with the
    // card; partial occlusion dims via the floating-card scrim, fully
    // lost targets fade out over the remaining frames.
    // Reverse-only live tracking for the generic Album/Artist flight,
    // GPU-driven like the playlist path: Composition keyframe animations
    // for Translation/Scale/card+scrim opacity, retargeted only when the
    // user actually scrolls mid-flight (ViewChanging over the remaining
    // time). Zero per-frame UI-thread work while stationary.
    private void StartGenericHeroTracking(Rect startBounds, Rect destinationBounds, int generation)
    {
        SuppressReturningViewEntrance();
        var trackElement = _heroDestinationHost as FrameworkElement;
        var card = _heroFloatingCard;
        var visual = _heroFloatingVisual;
        if (trackElement == null || card == null || visual == null) return;
        var liveTrack = trackElement;
        var baseDestRect = destinationBounds;
        var scroller = FindHeroAncestor<ScrollViewer>(liveTrack);
        double initialScrollX = scroller?.HorizontalOffset ?? 0;
        double initialScrollY = scroller?.VerticalOffset ?? 0;
        var scrollViewportRect = GetHeroScrollViewportRect(liveTrack, MeasureInHeroCanvas);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        int retargetGen = 0;
        double landDim = 0;
        double landFraction = 1;
        var cardVisual = ElementCompositionPreview.GetElementVisual(card);
        EventHandler<ScrollViewerViewChangingEventArgs>? scrollHandler = null;

        void Retarget(Rect dest, double remainingMs)
        {
            int rg = ++retargetGen;
            double fraction = HeroViewportOverlapFraction(dest, scrollViewportRect);
            double targetDim;
            float targetOpacity;
            if (fraction <= 0.05)
            {
                targetOpacity = 0f;
                targetDim = 0.65;
            }
            else
            {
                targetOpacity = 1f;
                targetDim = (1.0 - fraction) * 0.48;
            }
            landDim = targetDim;
            landFraction = fraction;

            var compositor = visual.Compositor;
            var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
            var dur = TimeSpan.FromMilliseconds(Math.Max(16, remainingMs));
            double destScaleX = Math.Clamp(startBounds.Width > 0 ? dest.Width / startBounds.Width : 1.0, 0.05, 2.0);
            double destScaleY = Math.Clamp(startBounds.Height > 0 ? dest.Height / startBounds.Height : 1.0, 0.05, 2.0);
            visual.Properties.TryGetVector3("Translation", out var currentTranslation);

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.Duration = dur;
            transAnim.InsertKeyFrame(0f, currentTranslation);
            transAnim.InsertKeyFrame(1f, new Vector3((float)dest.X, (float)dest.Y, 0f), easing);
            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = dur;
            scaleAnim.InsertKeyFrame(0f, visual.Scale);
            scaleAnim.InsertKeyFrame(1f, new Vector3((float)destScaleX, (float)destScaleY, 1f), easing);
            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.Duration = dur;
            opacityAnim.InsertKeyFrame(0f, (float)card.Opacity);
            opacityAnim.InsertKeyFrame(1f, targetOpacity, easing);

            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            batch.Completed += (_, _) =>
            {
                if (rg != retargetGen || generation != _heroTransitionGeneration) return;
                if (scroller != null && scrollHandler != null)
                    scroller.ViewChanging -= scrollHandler;
                ClearActiveFlightHooks();
                card.Opacity = 1;
                cardVisual.Opacity = 1f;
                if (_heroFloatingScrim != null) _heroFloatingScrim.Opacity = 0;
                VerifyHeroLanding(liveTrack, dest, "generic-tracking");
                CompleteHeroTransition();
                if (landDim > 0.02 && landFraction > 0.05)
                    RecoverLandedArtworkDim(liveTrack, landDim);
            };
            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Scale", scaleAnim);
            cardVisual.StartAnimation("Opacity", opacityAnim);
            if (_heroFloatingScrim != null)
            {
                var scrimVisual = ElementCompositionPreview.GetElementVisual(_heroFloatingScrim);
                var scrimAnim = compositor.CreateScalarKeyFrameAnimation();
                scrimAnim.Duration = dur;
                scrimAnim.InsertKeyFrame(0f, scrimVisual.Opacity);
                scrimAnim.InsertKeyFrame(1f, (float)targetDim, easing);
                scrimVisual.StartAnimation("Opacity", scrimAnim);
            }
            batch.End();
        }

        _activeFlightTrackElement = liveTrack;
        card.Opacity = 1;
        cardVisual.Opacity = 1f;
        Retarget(destinationBounds, 300);

        if (scroller != null)
        {
            scrollHandler = (_, args) =>
            {
                if (generation != _heroTransitionGeneration) return;
                double deltaX = args.NextView.HorizontalOffset - initialScrollX;
                double deltaY = args.NextView.VerticalOffset - initialScrollY;
                var dest = new Rect(baseDestRect.X - deltaX, baseDestRect.Y - deltaY, baseDestRect.Width, baseDestRect.Height);
                double remaining = Math.Max(16, 300 - stopwatch.Elapsed.TotalMilliseconds);
                Retarget(dest, remaining);
            };
            scroller.ViewChanging += scrollHandler;
        }
    }

    private void StartHeroAnimation(Rect startBounds, Rect destinationBounds)
    {
        if (_heroAnimationStarted)
        {
            LogHero($"[HERO] {(_heroIsReverse ? "ReverseStart" : "ForwardStart")} skipped: animation already started.");
            return;
        }

        if (_heroFloatingCard is null || _heroFloatingVisual is null)
        {
            LogHero($"[HERO] ABORT: {(_heroIsReverse ? "ReverseStart" : "ForwardStart")} - HeroFloatingCard visual is missing.");
            CancelHeroTransition();
            return;
        }

        if (!IsValidHeroBounds(startBounds) || !IsValidHeroBounds(destinationBounds))
        {
            LogHero($"[HERO] ABORT: {(_heroIsReverse ? "ReverseStart" : "ForwardStart")} - invalid bounds start={FormatHeroBounds(startBounds)} end={FormatHeroBounds(destinationBounds)}.");
            CancelHeroTransition();
            return;
        }

        if (string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            // Unified playlist pipeline: never drive _heroFloatingCard or
            // the generic tracking path for playlist transitions.
            StartPlaylistHeroFlight(startBounds, destinationBounds, reverse: _heroIsReverse);
            return;
        }

        UpdateHeroOverlayClip();
        ResetHeroVisual();
        _heroStartBounds = startBounds;
        _heroAnimationStarted = true;

        ElementCompositionPreview.SetIsTranslationEnabled(_heroFloatingCard, true);
        HeroTransitionCanvas.UpdateLayout();
        var visual = _heroFloatingVisual;
        visual.CenterPoint = Vector3.Zero;
        visual.Properties.InsertVector3("Translation", new Vector3((float)startBounds.X, (float)startBounds.Y, 0f));
        visual.Scale = Vector3.One;

        var compositor = visual.Compositor;
        bool isPlaylistHero = string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase);
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.3f, 1.0f));
        var duration = TimeSpan.FromMilliseconds(isPlaylistHero ? 320 : HeroTransitionDurationMilliseconds);
        if (isPlaylistHero && _heroFloatingCard != null)
        {
            _heroRadiusFrom = _heroIsReverse ? 16 : 10;
            _heroRadiusTo = _heroIsReverse ? 10 : 16;
            _heroRadiusDurationMs = duration.TotalMilliseconds;
            _heroRadiusStartTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_heroRadiusRenderHandler != null)
                CompositionTarget.Rendering -= _heroRadiusRenderHandler;
            int radiusGeneration = _heroTransitionGeneration;
            _heroRadiusRenderHandler = (_, _) =>
            {
                try
                {
                    if (radiusGeneration != _heroTransitionGeneration || _heroFloatingCard == null || _heroFloatingVisual == null) return;
                    double elapsedMs = (System.Diagnostics.Stopwatch.GetTimestamp() - _heroRadiusStartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    double progress = _heroRadiusDurationMs > 0 ? elapsedMs / _heroRadiusDurationMs : 1.0;
                    if (progress >= 1.0)
                    {
                        _heroFloatingCard.CornerRadius = new CornerRadius(_heroRadiusTo);
                        return;
                    }
                    double eased = EvalHeroCubicBezier(progress, 0.16, 1.0, 0.3, 1.0);
                    double visualRadius = _heroRadiusFrom + (_heroRadiusTo - _heroRadiusFrom) * eased;
                    double scaleX = Math.Clamp(_heroFloatingVisual.Scale.X, 0.05, 2.0);
                    _heroFloatingCard.CornerRadius = new CornerRadius(Math.Clamp(visualRadius / scaleX, 0.0, 140.0));
                }
                catch { }
            };
            CompositionTarget.Rendering += _heroRadiusRenderHandler;
        }

        var translationAnimation = compositor.CreateVector3KeyFrameAnimation();
        translationAnimation.Duration = duration;
        translationAnimation.InsertKeyFrame(
            0f,
            new Vector3((float)startBounds.X, (float)startBounds.Y, 0f));
        translationAnimation.InsertKeyFrame(
            1f,
            new Vector3((float)destinationBounds.X, (float)destinationBounds.Y, 0f),
            easing);

        var scaleAnimation = compositor.CreateVector3KeyFrameAnimation();
        scaleAnimation.Duration = duration;
        bool playlistForward = isPlaylistHero && !_heroIsReverse;
        scaleAnimation.InsertKeyFrame(0f, playlistForward
            ? new Vector3(
                (float)(destinationBounds.Width > 0 ? startBounds.Width / destinationBounds.Width : 1),
                (float)(destinationBounds.Height > 0 ? startBounds.Height / destinationBounds.Height : 1), 1f)
            : Vector3.One);
        scaleAnimation.InsertKeyFrame(
            1f,
            new Vector3(
                (float)(destinationBounds.Width / startBounds.Width),
                (float)(destinationBounds.Height / startBounds.Height),
                1f),
            easing);

        int generation = _heroTransitionGeneration;
        bool heroTracking = _heroIsReverse && _heroDestinationHost is FrameworkElement;
        if (_heroIsReverse && !heroTracking && _heroScrollViewer is { } scrollViewer)
        {
            double initialScrollX = _heroInitialScrollX;
            double initialScrollY = _heroInitialScrollY;
            var floatingCard = _heroFloatingCard;
            _heroScrollViewChangingHandler = (_, args) =>
            {
                if (generation == _heroTransitionGeneration && _heroAnimationStarted && _heroIsReverse)
                {
                    Canvas.SetLeft(floatingCard, 0.0 - (args.NextView.HorizontalOffset - initialScrollX));
                    Canvas.SetTop(floatingCard, 0.0 - (args.NextView.VerticalOffset - initialScrollY));
                }
            };
            scrollViewer.ViewChanging += _heroScrollViewChangingHandler;
        }
        BeginCompositionBatch();
        void BeginCompositionBatch()
        {
            if (generation != _heroTransitionGeneration || _heroFloatingCard is null || _heroFloatingVisual is null)
                return;
            if (heroTracking)
            {
                StartGenericHeroTracking(startBounds, destinationBounds, generation);
                return;
            }
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            _heroAnimationBatch = batch;
            batch.Completed += (_, _) =>
            {
                if (generation == _heroTransitionGeneration)
                {
                    VerifyHeroLanding(_heroDestinationHost, destinationBounds, "generic");
                    CompleteHeroTransition();
                }
            };
            visual.StartAnimation("Translation", translationAnimation);
            visual.StartAnimation("Scale", scaleAnimation);
            batch.End();
            LogHero($"[HERO] 3.AnimStarted: direction={(_heroIsReverse ? "Reverse" : "Forward")} start={FormatHeroBounds(startBounds)} end={FormatHeroBounds(destinationBounds)} durationMs={320.0}");
        }
    }

    private void PrewarmHeroTransitionLayer()
    {
        try
        {
            var tuple = BuildDetailHero(new NavigationState("artist_detail", "songs", string.Empty), new NavigationPageData(string.Empty, string.Empty, Array.Empty<LibraryNavigationItem>(), Array.Empty<LibraryNavigationItem>()));
            TabPrewarmHost.Children.Clear();
            TabPrewarmHost.Children.Add(tuple.Item1);
            TabPrewarmHost.UpdateLayout();
            TabPrewarmHost.Children.Clear();
            if (HeroTransitionCanvas.Children.Count == 0 && !_heroTransitionPending && !_heroAnimationStarted)
            {
                var border = new Border
                {
                    Width = 1.0,
                    Height = 1.0,
                    Opacity = 0.01,
                    IsHitTestVisible = false,
                    Background = CreateHeroPlaceholderBackground()
                };
                ElementCompositionPreview.SetIsTranslationEnabled(border, true);
                HeroTransitionCanvas.Children.Add(border);
                HeroTransitionCanvas.UpdateLayout();
                ElementCompositionPreview.GetElementVisual(border);
                HeroTransitionCanvas.Children.Remove(border);
            }
        }
        catch { }
    }

    private void CompleteHeroTransition()
    {
        CollapseInactiveDetailViews();
        if (_heroIsReverse && string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase))
        {
            _playlistHeroEntered = false;
            _heroOpenedFromPopup = false;
        }
        LogHero("[HERO] 4.AnimCompleted: direction=" + (_heroIsReverse ? "Reverse" : "Forward"));
        if (_heroIsReverse && _heroReturnContextRouteKey is not null)
            _heroSourceContexts.Remove(_heroReturnContextRouteKey);
        if (_heroDestinationHost is not null)
            _heroDestinationHost.Opacity = 1.0;
        if (_heroSourceHost is not null)
            _heroSourceHost.Opacity = 1.0;
        RestoreGridCardArtworkHosts(_heroSourceList);
        RestoreGridCardArtworkHosts(_heroDestinationList);
        _heroHiddenElements.Clear();
        _heroAnimationBatch = null;
        _heroSuppressHoverUntilTick = Environment.TickCount64 + 250;
        Border? heroDeferredArtworkTarget = _heroDeferredArtworkTarget;
        ImageSource? heroDeferredArtworkSource = _heroDeferredArtworkSource;
        if (_heroFloatingCard is not null)
            _heroFloatingCard.Visibility = Visibility.Collapsed;
        ResetHeroTransitionState();
        if (heroDeferredArtworkTarget is not null && heroDeferredArtworkSource is not null && ReferenceEquals(_activeDetailArtworkTarget, heroDeferredArtworkTarget))
        {
            heroDeferredArtworkTarget.Background = new ImageBrush
            {
                ImageSource = heroDeferredArtworkSource,
                Stretch = Stretch.Fill
            };
            SetDetailHeroPlaceholderVisibility(heroDeferredArtworkTarget, visible: false);
        }
    }

    private void CancelHeroTransition(bool force = false)
    {
        if (!force && _heroAnimationStarted)
            return;
        CollapseInactiveDetailViews();
        _heroTransitionGeneration++;
        foreach (var (element, opacity) in _heroHiddenElements)
            element.Opacity = opacity;
        RestoreGridCardArtworkHosts(_heroSourceList);
        RestoreGridCardArtworkHosts(_heroDestinationList);
        _heroHiddenElements.Clear();
        ResetHeroTransitionState();
    }

    private static double EvalHeroCubicBezier(double progress, double x1, double y1, double x2, double y2)
    {
        if (progress <= 0.0) return 0.0;
        if (progress >= 1.0) return 1.0;
        double low = 0.0;
        double high = 1.0;
        double t = progress;
        for (int i = 0; i < 24; i++)
        {
            t = (low + high) / 2.0;
            double inv = 1.0 - t;
            double x = 3.0 * inv * inv * t * x1 + 3.0 * inv * t * t * x2 + t * t * t;
            if (x < progress) low = t;
            else high = t;
        }
        double invT = 1.0 - t;
        return 3.0 * invT * invT * t * y1 + 3.0 * invT * t * t * y2 + t * t * t;
    }

    private void ResetHeroVisual()
    {
        _playlistMorphFlightActive = false;
        ClearActiveFlightHooks();
        _playlistHeroFlightGen++;
        StopPlaylistMorphAnimations();
        PlaylistMorphBorder.Opacity = 0.0;
        RestorePlaylistMorphFadedTexts();
        RestorePlaylistMorphCard();
        try
        {
            if (string.Equals(_currentRoute.Page, "playlist_detail", StringComparison.OrdinalIgnoreCase))
                ResetPlaylistDetailVisuals(_routeOverlayView ?? (RouteContentHost.Content as FrameworkElement));
        }
        catch { }
        if (_heroRadiusRenderHandler is not null)
        {
            CompositionTarget.Rendering -= _heroRadiusRenderHandler;
            _heroRadiusRenderHandler = null;
        }
        if (_heroSourceConcealRenderingHandler is not null)
        {
            CompositionTarget.Rendering -= _heroSourceConcealRenderingHandler;
            _heroSourceConcealRenderingHandler = null;
        }
        if (_heroDeferredStartRenderingHandler is not null)
        {
            CompositionTarget.Rendering -= _heroDeferredStartRenderingHandler;
            _heroDeferredStartRenderingHandler = null;
        }
        if (_heroScrollViewer is not null && _heroScrollViewChangingHandler is not null)
        {
            _heroScrollViewer.ViewChanging -= _heroScrollViewChangingHandler;
            _heroScrollViewChangingHandler = null;
        }
        if (_heroFloatingVisual is not null)
        {
            _heroFloatingVisual.StopAnimation("Translation");
            _heroFloatingVisual.StopAnimation("Scale");
        }
        _heroAnimationBatch = null;
    }

    private void ResetHeroTransitionState()
    {
        ResetHeroVisual();
        for (int i = HeroTransitionCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(HeroTransitionCanvas.Children[i], PlaylistMorphBorder))
                HeroTransitionCanvas.Children.RemoveAt(i);
        }
        _heroFloatingCard = null;
        _heroFloatingVisual = null;
        _heroScrollViewer = null;
        _heroInitialScrollX = 0.0;
        _heroInitialScrollY = 0.0;
        _heroSourceHost = null;
        _heroDestinationHost = null;
        _heroSourceList = null;
        _heroDestinationList = null;
        _heroTargetItem = null;
        _heroImageSource = null;
        _heroItemId = null;
        _heroItemKind = null;
        _heroIsArtist = false;
        _heroIsReverse = false;
        _heroTransitionPending = false;
        _heroAnimationStarted = false;
        _heroReturnResolved = false;
        _heroDestinationResolutionQueued = false;
        _heroStartBounds = default;
        _heroSavedSourceBounds = default;
        _heroReturnContextRouteKey = null;
        _heroTransitionPreparedForNavigation = false;
        _heroDeferredArtworkTarget = null;
        _heroDeferredArtworkSource = null;
        _heroDeferredArtworkPage = null;
    }

    private void HideHeroElement(FrameworkElement element, double? restoreOpacity = null, double hiddenOpacity = 0.0)
    {
        if (!_heroHiddenElements.ContainsKey(element))
            _heroHiddenElements[element] = restoreOpacity ?? element.Opacity;
        element.Opacity = hiddenOpacity;
    }

    private void CreateHeroFloatingCard(Rect bounds)
    {
        for (int i = HeroTransitionCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(HeroTransitionCanvas.Children[i], PlaylistMorphBorder))
                HeroTransitionCanvas.Children.RemoveAt(i);
        }
        UIElement placeholderIcon = CreateHeroPlaceholderIcon(_heroIsArtist, Math.Max(16.0, bounds.Width * 0.242));
        placeholderIcon.Visibility = _heroImageSource is not null ? Visibility.Collapsed : Visibility.Visible;
        var grid = new Grid();
        grid.Children.Add(placeholderIcon);
        grid.Children.Add(new Image
        {
            Source = _heroImageSource,
            Stretch = Stretch.Fill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch
        });
        _heroFloatingScrim = new Border
        {
            Background = new SolidColorBrush(Colors.Black),
            Opacity = 0.0,
            IsHitTestVisible = false
        };
        grid.Children.Add(_heroFloatingScrim);
        _heroFloatingCard = new Border
        {
            Name = "HeroFloatingCard",
            Width = bounds.Width,
            Height = bounds.Height,
            CornerRadius = new CornerRadius(string.Equals(_heroItemKind, "playlist", StringComparison.OrdinalIgnoreCase)
                ? (_heroIsReverse ? 16 : 10)
                : GetHeroCornerRadius(bounds.Width, _heroIsArtist, _heroIsReverse)),
            Background = _heroImageSource is not null ? new SolidColorBrush(Colors.Transparent) : CreateHeroPlaceholderBackground(),
            Visibility = Visibility.Visible,
            Opacity = 1.0,
            Child = grid,
            IsHitTestVisible = false,
            Transitions = new TransitionCollection()
        };
        Canvas.SetLeft(_heroFloatingCard, 0.0);
        Canvas.SetTop(_heroFloatingCard, 0.0);
        Canvas.SetZIndex(_heroFloatingCard, 999);
        ElementCompositionPreview.SetIsTranslationEnabled(_heroFloatingCard, true);
        HeroTransitionCanvas.Children.Add(_heroFloatingCard);
        HeroTransitionCanvas.UpdateLayout();
        _heroFloatingVisual = ElementCompositionPreview.GetElementVisual(_heroFloatingCard);
        _heroFloatingVisual.CenterPoint = Vector3.Zero;
        _heroFloatingVisual.Properties.InsertVector3("Translation", new Vector3((float)bounds.X, (float)bounds.Y, 0f));
        _heroFloatingVisual.Scale = Vector3.One;
        if (_heroIsArtist)
        {
            Compositor compositor = _heroFloatingVisual.Compositor;
            CompositionEllipseGeometry ellipse = compositor.CreateEllipseGeometry();
            ellipse.Center = new Vector2((float)(bounds.Width / 2.0), (float)(bounds.Height / 2.0));
            ellipse.Radius = new Vector2((float)(bounds.Width / 2.0), (float)(bounds.Height / 2.0));
            _heroFloatingVisual.Clip = compositor.CreateGeometricClip(ellipse);
        }
        LogHero($"[HERO] 2.CardCreated: Width={_heroFloatingCard.Width:F1} Height={_heroFloatingCard.Height:F1} Translation=({bounds.X:F1},{bounds.Y:F1}) actualSize=({_heroFloatingCard.ActualWidth:F1},{_heroFloatingCard.ActualHeight:F1}) canvas=({HeroTransitionCanvas.ActualWidth:F1},{HeroTransitionCanvas.ActualHeight:F1}) hasImage={_heroImageSource is not null}");
    }

    private static double GetHeroCornerRadius(double width, bool isArtist, bool isDetailSize) =>
        isArtist ? width / 2.0 : (isDetailSize ? 18.0 : 12.0);

    private static SolidColorBrush CreateHeroPlaceholderBackground() =>
        new(Windows.UI.Color.FromArgb(40, byte.MaxValue, byte.MaxValue, byte.MaxValue));

    private static UIElement CreateGenrePlaceholderIcon(double iconSize)
    {
        var child = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load("<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"M3,11 C3.55,11 4,11.45 4,12 L4,13 C4,13.55 3.55,14 3,14 C2.45,14 2,13.55 2,13 L2,12 C2,11.45 2.45,11 3,11 Z M7,7 C7.55,7 8,7.45 8,8 L8,16 C8,16.55 7.55,17 7,17 C6.45,17 6,16.55 6,16 L6,8 C6,7.45 6.45,7 7,7 Z M11,4 C11.55,4 12,4.45 12,5 L12,19 C12,19.55 11.55,20 11,20 C10.45,20 10,19.55 10,19 L10,5 C10,4.45 10.45,4 11,4 Z M15,8 C15.55,8 16,8.45 16,9 L16,16 C16,16.55 15.55,17 15,17 C14.45,17 14,16.55 14,16 L14,9 C14,8.45 14.45,8 15,8 Z M19,6 C19.55,6 20,6.45 20,7 L20,18 C20,18.55 19.55,19 19,19 C18.45,19 18,18.55 18,18 L18,7 C18,6.45 18.45,6 19,6 Z M23,10 C23.55,10 24,10.45 24,11 L24,14 C24,14.55 23.55,15 23,15 C22.45,15 22,14.55 22,14 L22,11 C22,10.45 22.45,10 23,10 Z\" Fill=\"#FF6C63FF\" Stretch=\"Uniform\" />");
        return new Viewbox
        {
            Width = iconSize,
            Height = iconSize,
            Child = child,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
    }

    private static UIElement CreateHeroPlaceholderIcon(bool isArtist, double iconSize)
    {
        UIElement child = isArtist
            ? new FontIcon
            {
                Glyph = "\ue77b",
                FontSize = 62.0,
                Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(170, byte.MaxValue, byte.MaxValue, byte.MaxValue)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            }
            : new TextBlock
            {
                Text = "♫",
                FontSize = 25.0,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };
        return new Viewbox
        {
            Width = iconSize,
            Height = iconSize,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Child = child
        };
    }

    private static void SetDetailHeroPlaceholderVisibility(Border artwork, bool visible)
    {
        if (artwork.Child is UIElement child)
            child.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void LogHero(string message) =>
        System.Diagnostics.Debug.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {message}");

    private void SetHeroFloatingImageSource(ImageSource? source)
    {
        if (source is null || _heroFloatingCard is null || _heroImageSource is not null || source is BitmapImage { PixelWidth: <= 0 })
            return;
        _heroImageSource = source;
        if (_heroFloatingCard.Child is not Grid grid)
            return;
        _heroFloatingCard.Background = new SolidColorBrush(Colors.Transparent);
        foreach (UIElement child in grid.Children)
        {
            if (child is Image image)
                image.Source = source;
            else
                child.Visibility = Visibility.Collapsed;
        }
    }

    private Rect GetHeroBounds(FrameworkElement element)
    {
        if (element.ActualWidth <= 0.0 || element.ActualHeight <= 0.0)
            return new Rect(0f, 0f, 0f, 0f);
        try
        {
            return element.TransformToVisual(HeroTransitionCanvas).TransformBounds(new Rect(0.0, 0.0, element.ActualWidth, element.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            return new Rect(0f, 0f, 0f, 0f);
        }
    }

    private static bool IsValidHeroBounds(Rect bounds) =>
        double.IsFinite(bounds.X) && double.IsFinite(bounds.Y) && double.IsFinite(bounds.Width) && double.IsFinite(bounds.Height) && bounds.Width > 0.0 && bounds.Height > 0.0;

    private static string FormatHeroBounds(Rect bounds) =>
        $"({bounds.X:F1},{bounds.Y:F1},{bounds.Width:F1},{bounds.Height:F1})";

    private static ImageSource? GetHeroImageSource(FrameworkElement artwork)
    {
        if (artwork is Border { Background: ImageBrush { ImageSource: { } imageSource } })
            return imageSource;
        if (artwork is Image { Source: { } source })
            return source;
        return FindDescendants<Image>(artwork).FirstOrDefault(candidate => candidate.Source is not null)?.Source;
    }

    private static void RestoreGridCardArtworkHosts(ListView? list)
    {
        if (list is null) return;
        for (int i = 0; i < list.Items.Count; i++)
        {
            if (list.ContainerFromIndex(i) is ListViewItem root
                && FindDescendantByName(root, "CardArtworkHost") is { } frameworkElement)
                frameworkElement.Opacity = 1.0;
        }
    }

    private static FrameworkElement? FindDescendantByName(DependencyObject root, string name)
    {
        if (root is FrameworkElement frameworkElement && string.Equals(frameworkElement.Name, name, StringComparison.Ordinal))
            return frameworkElement;
        return FindDescendants<FrameworkElement>(root).FirstOrDefault(element => string.Equals(element.Name, name, StringComparison.Ordinal));
    }

    private static string LibraryTabTitle(string tab) => tab switch
    {
        "songs" => "Tracks",
        "artists" => "Artists",
        "albums" => "Albums",
        "genres" => "Genres",
        "folders" => "Folders",
        _ => "Tracks"
    };

    private static string CountLabel(int count, string singular) =>
        $"{count} {(count == 1 ? singular : singular + "s")}";

    private void UpdateLibrarySubtitle(string tab, int itemCount)
    {
        WindowTitleSubtitle.Text = tab == "songs"
            ? CountLabel(itemCount, "track")
            : tab == "folders"
                ? CountLabel(_cachedLibraryTrackCount ??= _navigation.Database.GetAllCounts().TrackCount, "track")
                : $"{itemCount} {LibraryTabTitle(tab).ToLowerInvariant()}";
    }

    private static string RouteKey(NavigationState state)
    {
        bool isTrackOrFolder = (state.Page == "library" && (state.Tab == "songs" || state.Tab == "folders"))
            || state.Page is "favorites" or "recent" or "recent_add" or "most_played" or "folders" or "folder_detail";
        string layout = isTrackOrFolder ? state.TrackLayout : "list";
        return $"{state.Page}|{state.Tab}|{state.Key}|{state.Id}|{state.DetailTab}|{layout}";
    }

    private IReadOnlyList<MusicTrack> CurrentlyDisplayedTracks()
    {
        if (RouteContentHost.Content is not DependencyObject root)
            return Array.Empty<MusicTrack>();
        if (FindDescendants<ListView>(root).FirstOrDefault()?.ItemsSource is not IEnumerable<ArtworkNavigationItem> source)
            return Array.Empty<MusicTrack>();
        return source.Select(row => row.Track).OfType<MusicTrack>().ToList();
    }

    private static string HeroDetailContextKey(NavigationState state) =>
        $"{state.Page}|{state.Key}|{state.Id}";

    private void InvalidatePlaylistRouteViews()
    {
        string[] prefixes = ["playlists|", "playlist_detail|"];
        foreach (string key in _routeViews.Keys.Where(text => prefixes.Any(prefix => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray())
            _routeViews.Remove(key);
        foreach (string key in _routeRefresh.Keys.Where(text => prefixes.Any(prefix => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray())
            _routeRefresh.Remove(key);
        foreach (string key in _routeSearchApply.Keys.Where(text => prefixes.Any(prefix => text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))).ToArray())
            _routeSearchApply.Remove(key);
    }

    private static Brush? GetBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value) ? value as Brush : null;

    private void AnimateHomeCardScale(FrameworkElement card, float scale) =>
        StartUnifiedScale(card, scale, TimeSpan.FromMilliseconds(200));

    private void LibraryGlassCard_PointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_isDrawerTransitionActive) return;
        if (sender is Border border)
        {
            Border target = FindNamedDescendant<Border>(border, "CardBackground") ?? border;
            target.Background = GetBrush("LibraryCardGlassHoverBrush") ?? target.Background;
            target.BorderBrush = GetBrush("LibraryCardGlassBorderHoverBrush") ?? target.BorderBrush;
        }
    }

    private void LibraryGlassCard_PointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (_isDrawerTransitionActive) return;
        if (sender is Border border)
        {
            Border target = FindNamedDescendant<Border>(border, "CardBackground") ?? border;
            target.Background = GetBrush("LibraryCardGlassBrush") ?? target.Background;
            target.BorderBrush = GetBrush("LibraryCardGlassBorderBrush") ?? target.BorderBrush;
        }
    }

    private async void NewPlaylist_Click(object sender, RoutedEventArgs e)
    {
        List<Playlist> playlists = _navigation.Database.GetAllPlaylists();
        HashSet<string> names = playlists.Select(playlist => playlist.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        string defaultName = "My Playlist";
        if (names.Contains(defaultName))
        {
            int suffix = 1;
            string candidate;
            while (true)
            {
                candidate = $"My Playlist {suffix}";
                if (!names.Contains(candidate))
                    break;
                suffix++;
            }
            defaultName = candidate;
        }
        string? name = await _winUiDialogs.PromptTextValidatedAsync(
            "New playlist",
            "Playlist name",
            defaultName,
            text => playlists.Any(playlist => string.Equals(playlist.Name.Trim(), text.Trim(), StringComparison.OrdinalIgnoreCase)) ? "Playlist name already exists" : null);
        if (!string.IsNullOrWhiteSpace(name))
        {
            try
            {
                _navigation.CreatePlaylist(name);
                _shell.ShowStatusBar("Playlist created", 2400);
                InvalidatePlaylistRouteViews();
                await RefreshPlaylistsPopupItemsAsync();
                await RenderRouteAsync(_currentRoute);
            }
            catch (Exception ex)
            {
                await Dialogs.ShowMessageAsync("Playlist", ex.Message);
            }
        }
    }

    private static FontIcon MenuIcon(string glyph, bool danger = false) => new()
    {
        Glyph = glyph,
        FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
        FontSize = 16.0,
        Foreground = new SolidColorBrush(danger ? Windows.UI.Color.FromArgb(255, 255, 92, 92) : Windows.UI.Color.FromArgb(255, 208, 215, 229))
    };

    private void AddPlaylistContextMenu(FrameworkElement target, LibraryNavigationItem? item = null)
    {
        if (item is not null)
        {
            target.ContextFlyout = CreateMenu(item);
            return;
        }
        if (target is not ListView list)
            return;
        list.RightTapped += (_, args) =>
        {
            if (args.OriginalSource is FrameworkElement { DataContext: ArtworkNavigationItem dataContext })
            {
                LibraryNavigationItem item2 = dataContext.Item;
                if (item2.Kind == "playlist")
                {
                    args.Handled = true;
                    CreateMenu(item2).ShowAt(list, args.GetPosition(list));
                }
            }
        };
        MenuFlyout CreateMenu(LibraryNavigationItem selected)
        {
            var menuFlyout = new MenuFlyout();
            var playItem = new MenuFlyoutItem { Text = "Play", Icon = MenuIcon("\ue768") };
            playItem.Click += async (_, _) =>
            {
                List<MusicTrack> tracks = (await _navigation.LoadAsync(new NavigationState("playlist_detail", "songs", null, selected.Id, selected.Title), CancellationToken.None))
                    .Items.Select(x => x.Track).OfType<MusicTrack>().ToList();
                if (tracks.Count > 0)
                    _player.PlayTrack(tracks[0], tracks);
            };
            var renameItem = new MenuFlyoutItem { Text = "Rename", Icon = MenuIcon("\ue70f") };
            renameItem.Click += async (_, _) =>
            {
                List<Playlist> playlists = _navigation.Database.GetAllPlaylists();
                string? name = await _winUiDialogs.PromptTextValidatedAsync(
                    "Rename playlist",
                    "Playlist name",
                    selected.Title,
                    candidate => playlists.Any(playlist => playlist.Id != selected.Id && string.Equals(playlist.Name.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase)) ? "Playlist name already exists" : null);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    try
                    {
                        _navigation.RenamePlaylist(selected.Id, name);
                        InvalidatePlaylistRouteViews();
                        await RefreshPlaylistsPopupItemsAsync();
                        await RenderRouteAsync(_currentRoute);
                    }
                    catch (Exception ex)
                    {
                        await Dialogs.ShowMessageAsync("Playlist", ex.Message);
                    }
                }
            };
            var deleteItem = new MenuFlyoutItem
            {
                Text = "Delete",
                Icon = MenuIcon("\ue74d", danger: true),
                Foreground = MenuDangerBrush
            };
            deleteItem.Click += async (_, _) =>
            {
                if (await Dialogs.ConfirmAsync("Delete playlist", "Delete “" + selected.Title + "”?"))
                {
                    _navigation.DeletePlaylist(selected.Id);
                    InvalidatePlaylistRouteViews();
                    await RefreshPlaylistsPopupItemsAsync();
                    await RenderRouteAsync(_currentRoute);
                }
            };
            menuFlyout.Items.Add(playItem);
            menuFlyout.Items.Add(renameItem);
            menuFlyout.Items.Add(new MenuFlyoutSeparator());
            menuFlyout.Items.Add(deleteItem);
            return menuFlyout;
        }
    }

    private void AddFolderContextMenu(ListView list)
    {
        list.RightTapped += (_, args) =>
        {
            if (args.OriginalSource is FrameworkElement { DataContext: ArtworkNavigationItem dataContext }
                && dataContext.Item.Kind == "folder"
                && dataContext.Item.Folder is { } folder)
            {
                args.Handled = true;
                var menuFlyout = new MenuFlyout();
                var openItem = new MenuFlyoutItem
                {
                    Text = "Open",
                    Icon = MenuIcon("\ue8b7"),
                    Padding = new Thickness(12.0, 8.0, 12.0, 8.0),
                    Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"]
                };
                string directory = dataContext.Item.Key;
                openItem.Click += (_, _) => NavigateToFolderLevel(directory);
                menuFlyout.Items.Add(openItem);
                if (folder.IsManaged)
                {
                    var removeItem = new MenuFlyoutItem
                    {
                        Text = "Remove Folder",
                        Icon = MenuIcon("\ue8b7", danger: true),
                        Foreground = MenuDangerBrush,
                        Padding = new Thickness(12.0, 8.0, 12.0, 8.0),
                        Style = (Style)Application.Current.Resources["AlignedMenuFlyoutItemStyle"]
                    };
                    removeItem.Click += async (_, _) => await RemoveManagedFolderAsync(folder);
                    menuFlyout.Items.Add(removeItem);
                }
                menuFlyout.ShowAt(list, args.GetPosition(list));
            }
        };
    }

    private async Task RemoveManagedFolderAsync(FolderItem folder)
    {
        if (!await Dialogs.ConfirmAsync("Remove folder", "Remove \"" + folder.Name + "\" from the library?\n\nFiles will not be deleted from disk."))
            return;
        try
        {
            HashSet<int> removedIds = (await Task.Run(() => _navigation.RemoveManagedFolder(folder.Id))).Select(track => track.Id).ToHashSet();
            MusicTrack? currentTrack = _player.CurrentTrack;
            bool currentTrackRemoved = currentTrack is not null && removedIds.Contains(currentTrack.Id);
            for (int index = _player.Queue.Count - 1; index >= 0; index--)
            {
                if (removedIds.Contains(_player.Queue[index].Id))
                    _player.RemoveFromQueue(index);
            }
            if (currentTrackRemoved || _navigation.Database.GetAllCounts().TrackCount == 0)
            {
                _playback.Stop();
                _audioEngine.Unload();
                _player.ClearQueue();
                _player.CurrentTrack = null;
                _player.CurrentTrackTitle = "No track playing";
                _player.CurrentTrackArtist = "Select a track from your library";
                _player.CurrentTrackAlbum = string.Empty;
                _player.IsCurrentFavorite = false;
                _player.IsPlaying = false;
                _player.PositionSeconds = 0.0;
                _player.PositionText = "0:00";
                _player.DurationSeconds = 0.0;
                _player.DurationText = "0:00";
                NowPlayingSurface?.SetArtwork(null);
                Interlocked.Increment(ref _playbackArtworkGeneration);
                PlaybackArtwork.Source = null;
            }
            _routeViews.Clear();
        _cachedLibraryTrackCount = null;
            _heroSourceContexts.Clear();
            _routeRefresh.Clear();
            _routeSearchApply.Clear();
            await RebuildLibraryTabViewsAsync(_startupCancellation.Token);
            _shell.ShowStatusBar("Removed '" + folder.Name + "' from library", 2400);
        }
        catch (Exception ex)
        {
            await Dialogs.ShowMessageAsync("Remove folder", ex.Message);
        }
    }

    private void RefreshWallpaperPreview()
    {
        string? path = ThemeService.ResolveWallpaper(_editingWallpaper)?.SourcePath;
        ShellContent.Appearance.PreviewOverlay.Opacity = Math.Clamp((double)_editingDim / 255.0, 0.0, 1.0);
        ShellContent.Appearance.SetPreviewBlurRadius((double)_editingBlur * 0.5);
        if (!string.Equals(path, _scheduledPreviewPath, StringComparison.OrdinalIgnoreCase))
        {
            _scheduledPreviewPath = path;
            ScheduleImage(path);
        }
    }

    private void ScheduleImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _queuedPreviewImage = new PreviewImageRequest(path);
        _previewFrameTimer ??= CreatePreviewFrameTimer();
        if (!_previewFrameTimer.IsRunning)
            _previewFrameTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreatePreviewFrameTimer()
    {
        var timer = _uiDispatcher.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.IsRepeating = false;
        timer.Tick += PreviewFrameTimer_Tick;
        return timer;
    }

    private void PreviewFrameTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (_previewWorkerRunning)
        {
            _previewCancellation?.Cancel();
            return;
        }
        PreviewImageRequest? queuedPreviewImage = _queuedPreviewImage;
        _queuedPreviewImage = null;
        if (queuedPreviewImage is not null)
        {
            var cancellation = _previewCancellation = new CancellationTokenSource();
            _previewWorkerRunning = true;
            _ = RunPreviewImageRequestAsync(queuedPreviewImage, cancellation);
        }
    }

    private async Task RunPreviewImageRequestAsync(PreviewImageRequest request, CancellationTokenSource cancellation)
    {
        try
        {
            await LoadBackdropAsync(request.Path, cancellation.Token);
        }
        finally
        {
            if (_previewCancellation == cancellation)
                _previewCancellation = null;
            cancellation.Dispose();
            _previewWorkerRunning = false;
            if (_queuedPreviewImage is not null && _previewFrameTimer is { IsRunning: false })
                _previewFrameTimer.Start();
        }
    }

    private async Task LoadBackdropAsync(string? path, CancellationToken token)
    {
        try
        {
            if (path is not null)
            {
                Microsoft.Graphics.Canvas.CanvasBitmap bitmap = await WallpaperLayer.GetCachedSurfaceAsync(path, token);
                if (!token.IsCancellationRequested)
                {
                    WallpaperLayer.SetPreviewSurface(bitmap);
                    ShellContent.Appearance.SetPreviewBitmap(bitmap, (double)_editingBlur * 0.5);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"Theme editor preview load failed for '{path}': {ex}");
            System.Diagnostics.Debug.WriteLine($"[ThemePreview] Processed wallpaper was not published for '{path}': {ex}");
        }
    }

    private void CancelPreview()
    {
        _previewFrameTimer?.Stop();
        _queuedPreviewImage = null;
        _previewCancellation?.Cancel();
        _previewCancellation?.Dispose();
        _previewCancellation = null;
        _scheduledPreviewPath = null;
    }

    private void RestoreAndActivate()
    {
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } overlappedPresenter)
            overlappedPresenter.Restore();
        Activate();
    }

    private void CloseFromTray() => Close();

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _startupCancellation.Cancel();
        _novaRingStopped.TrySetResult(true); // never leave a waiter blocked on a closed window
        if (_shellReady)
            DetachTitleBarRegionEvents();
        CancelPreview();
        WallpaperLayer.WallpaperLuminanceChanged -= WallpaperLuminance_Changed;
        WallpaperLayer.SetThemeService(null);
        WallpaperLayer.CancelPendingLoad();
        if (_shellReady && ContentFrame.Content is Pages.ShellPage)
            ShellContent.Appearance.PageLoaded -= AppearancePage_Loaded;
        _routeNavigationCts?.Cancel();
        CancelArtworkLoads();
        _sidebarToggleUnlockTimer?.Stop();
        _isSidebarToggleBusy = false;
        if (_themes is not null) _themes.Changed -= OnThemeChanged;
        if (_player is not null)
        {
            _player.PropertyChanged -= OnPlayerPropertyChanged;
            _player.TrackChanged -= OnPlayerTrackChanged;
        }
        _shell?.Dispose();
        _audioEngine?.Dispose();
        _images?.Dispose();
        _navigation?.Dispose();
        _tray?.Dispose();
        _windowsIntegration?.Dispose();
        _platform.Dispose();
        _themes?.Dispose();
        _startupCancellation.Dispose();
    }

    private static readonly Brush MenuDangerBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 92, 92));

    private sealed record HomeShortcut(string Title, string Target, string Count)
    {
        public string IconBrushKey => Target switch
        {
            "songs" => "Home.IconSongs",
            "folders" => "Home.IconFolders",
            "favorites" => "Home.IconFavorites",
            "recent" => "Home.IconRecent",
            "recent_add" => "Home.IconRecentAdd",
            _ => "Home.IconMostPlayed"
        };

        public string IconData => Target switch
        {
            "songs" => "M18.85,2.00 L9.54,3.74 L8.76,4.34 L8.64,17.20 L7.44,16.83 L6.35,16.83 L5.39,17.08 L4.13,17.98 L3.65,18.94 L3.65,19.84 L4.13,20.86 L4.91,21.52 L6.41,22.00 L7.32,22.00 L8.64,21.64 L9.72,20.74 L10.08,19.96 L10.14,9.09 L10.62,8.43 L18.07,6.80 L18.79,7.05 L18.85,15.03 L17.83,14.67 L16.38,14.67 L15.00,15.21 L14.04,16.29 L13.86,17.62 L14.16,18.40 L14.82,19.12 L16.38,19.78 L17.29,19.84 L18.67,19.54 L19.33,19.18 L20.05,18.40 L20.35,17.62 L20.35,2.96 L19.93,2.24 L19.45,2.00 L18.91,2.00 Z",
            "folders" => "M3,5 C3,3.9 3.9,3 5,3 L9.6,3 C10.4,3 11.1,3.4 11.6,4.1 L12.9,5.9 C13.2,6.3 13.6,6.5 14,6.5 L19,6.5 C20.1,6.5 21,7.4 21,8.5 L21,18 C21,19.1 20.1,20 19,20 L5,20 C3.9,20 3,19.1 3,18 Z M5,8.5 L19,8.5 L19,18 L5,18 Z",
            "favorites" => "M12,21.35 L10.55,20.03 C5.4,15.36 2,12.27 2,8.5 C2,5.41 4.42,3 7.5,3 C9.24,3 10.91,3.81 12,5.08 C13.09,3.81 14.76,3 16.5,3 C19.58,3 22,5.41 22,8.5 C22,12.27 18.6,15.36 13.45,20.03 Z",
            "recent" => "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M12,4 C16.42,4 20,7.58 20,12 C20,16.42 16.42,20 12,20 C7.58,20 4,16.42 4,12 C4,7.58 7.58,4 12,4 Z M11.5,6 C11.5,5.45 11.95,5 12.5,5 C13.05,5 13.5,5.45 13.5,6 L13.5,11.8 L16.85,13.8 C17.32,14.08 17.47,14.7 17.18,15.16 C16.9,15.63 16.29,15.78 15.82,15.5 L12,13.2 C11.69,13.01 11.5,12.68 11.5,12.32 Z",
            "recent_add" => "M38,24v-6h-4v6h-6v4h6v6h4v-6h6v-4H38z M22,34c-6.6,0-12-5.4-12-12s5.4-12 12-12c2.4,0 4.7,0.7 6.6,2l2.9-2.9C28.6,7 25.4,6 22,6C13.2,6 6,13.2 6,22s7.2,16 16,16c3.4,0 6.6-1 9.5-3.1l-2.9-2.9C26.7,33.3 24.4,34 22,34z",
            _ => "M12,2 C6.48,2 2,6.48 2,12 L2,18 C2,19.66 3.34,21 5,21 L6.5,21 C7.33,21 8,20.33 8,19.5 L8,14.5 C8,13.67 7.33,13 6.5,13 L4,13 L4,12 C4,7.58 7.58,4 12,4 C16.42,4 20,7.58 20,12 L20,13 L17.5,13 C16.67,13 16,13.67 16,14.5 L16,19.5 C16,20.33 16.67,21 17.5,21 L19,21 C20.66,21 22,19.66 22,18 L22,12 C22,6.48 17.52,2 12,2 Z"
        };

        public static string PlaylistIconData => "M3,4 C3,3.45 3.45,3 4,3 L15,3 C15.55,3 16,3.45 16,4 C16,4.55 15.55,5 15,5 L4,5 C3.45,5 3,4.55 3,4 Z M3,9 C3,8.45 3.45,8 4,8 L13,8 C13.55,8 14,8.45 14,9 C14,9.55 13.55,10 13,10 L4,10 C3.45,10 3,9.55 3,9 Z M3,14 C3,13.45 3.45,13 4,13 L11,13 C11.55,13 12,13.45 12,14 C12,14.55 11.55,15 11,15 L4,15 C3.45,15 3,14.55 3,14 Z M16,11.5 C15.45,11.15 14.75,11.55 14.75,12.2 L14.75,19.8 C14.75,20.45 15.45,20.85 16,20.5 L21.8,16.7 C22.3,16.35 22.3,15.65 21.8,15.3 Z";
    }

    private sealed record PreviewImageRequest(string Path);
}

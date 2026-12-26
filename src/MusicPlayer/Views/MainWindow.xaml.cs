using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using MusicPlayer.Library;
using MusicPlayer.Lyrics;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.Diagnostics;
using MusicPlayer.Utilities;
using MusicPlayer.ViewModels;
using MusicPlayer.Views.Controls;

namespace MusicPlayer.Views
{
    public partial class MainWindow : Window
    {

        // Windows messages handled in WndProc. WM_TRAYICON has to match the value
        // SystemTrayService stores in NOTIFYICONDATA.uCallbackMessage.
        private const int WM_TRAYICON = 0x800;
        private const int WM_HOTKEY = 0x0312;
        private const int WM_DEVICECHANGE = 0x0219;
        private const int DBT_DEVNODES_CHANGED = 0x0007;

        private WindowsIntegrationService? _winIntegration;
        private SystemTrayService? _trayService;
        private bool _servicesInitialized;
        private List<Playlist> _playlistNameValidationSnapshot = new();

        /// <summary>The shell view model this window drives.</summary>
        public MainViewModel? ViewModel { get; set; }
        private readonly SpeakerIconAnimator _miniPlayerSpeakerAnimator;
        private FrameworkElement? _lastClosedContextMenuTarget;
        private DateTime _lastClosedContextMenuUtc = DateTime.MinValue;
        private FrameworkElement? _suppressContextMenuReopen;
        private long _lastClosedTicks;
        private long _lastContextMenuClosedTick;
        private long _lastGlobalContextMenuClosedTick;
        private FrameworkElement? _lastGlobalContextMenuPlacementTarget;

        // Universal toggle-dismiss guard (covers EVERY ContextMenu, including
        // declarative right-click menus that bypass ShowTrackContextMenu):
        // class handler on ContextMenu.ClosedEvent records close time + target;
        // class handler on ButtonBase.ClickEvent (runs BEFORE instance Click
        // handlers) swallows the pending Click when it is the dismiss click.
        // Foolproof dismiss-click state machine (zero coordinate/DPI/timer math):
        // a menu closed by a mouse press always has Mouse.LeftButton == Pressed
        // inside Closed; the very next ButtonBase.Click is that same press being
        // replayed onto the window underneath and must be swallowed exactly once.
        private static bool _suppressNextClickFromMenuDismiss;

        private void OnAnyContextMenuClosed(object sender, RoutedEventArgs e)
        {
            _lastGlobalContextMenuClosedTick = Environment.TickCount64;
            _lastGlobalContextMenuPlacementTarget = (sender as ContextMenu)?.PlacementTarget as FrameworkElement;
            if (Mouse.LeftButton == MouseButtonState.Pressed)
            {
                _suppressNextClickFromMenuDismiss = true;
                // If the press lands on empty space (no Click follows), reset
                // right after the current input cycle so the flag never leaks.
                Dispatcher.CurrentDispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Background,
                    new Action(() => _suppressNextClickFromMenuDismiss = false));
            }
        }

        private ButtonBase? _lastMenuTriggerButton;
        private FrameworkElement? _activeFlyoutTrigger;

        // Non-modal Popup flyout (WinUI MenuFlyout parity): unlike ContextMenu
        // it does not hold Win32 subtree capture, so hover/click on buttons
        // underneath stays alive while it is open. Toggle-dismiss is handled
        // natively: a press on the active trigger closes it here (pre-Click)
        // with Handled=true so Button.Click can never re-open it.
        private void ActionFlyout_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ActionFlyoutLayer.Visibility != Visibility.Visible) return;
            if (IsInsideElement(e.OriginalSource, ActionFlyoutCard)) return; // menu item click proceeds
            if (_activeFlyoutTrigger != null && IsInsideElement(e.OriginalSource, _activeFlyoutTrigger))
            {
                CloseActionFlyout();
                e.Handled = true; // toggle-dismiss: swallow this press so Click never re-opens
                return;
            }
            CloseActionFlyout(); // anywhere else: close, but let this click reach its target
        }

        private void ActionFlyout_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ActionFlyoutLayer.Visibility != Visibility.Visible) return;
            if (IsInsideElement(e.OriginalSource, ActionFlyoutCard)) return;
            CloseActionFlyout(); // right-click elsewhere proceeds unhandled
        }

        private void CloseActionFlyout()
        {
            if (ActionFlyoutLayer.Visibility != Visibility.Visible) return;
            var trigger = _activeFlyoutTrigger;
            ActionFlyoutLayer.Visibility = Visibility.Collapsed;
            _activeFlyoutTrigger = null;
            if (trigger != null)
            {
                _lastClosedContextMenuTarget = trigger;
                _lastClosedContextMenuUtc = DateTime.UtcNow;
                NoteMenuClosedOnAnchor(trigger);
            }
        }

        private Button ActionFlyoutItem(string text, string iconKey, Action onClick, bool danger = false)
        {
            var iconBrush = danger
                ? new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x5C, 0x5C))
                : new SolidColorBrush(Color.FromArgb(0xFF, 0xD0, 0xD7, 0xE5));
            var icon = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource(iconKey),
                Stretch = Stretch.Uniform,
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            if (iconKey is "EyeOutlineGeometry" or "EyeOffOutlineGeometry")
            {
                // Eye / eye-off are stroke vectors (same as the Folders
                // breadcrumb): fill would turn the open outline into a blob.
                icon.Fill = null;
                icon.Stroke = iconBrush;
                icon.StrokeThickness = 1.8;
                icon.StrokeStartLineCap = PenLineCap.Round;
                icon.StrokeEndLineCap = PenLineCap.Round;
                icon.StrokeLineJoin = PenLineJoin.Round;
            }
            else
            {
                icon.Fill = iconBrush;
            }
            var label = new TextBlock
            {
                Text = text,
                FontSize = 13,
                Foreground = danger ? new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0x5C, 0x5C)) : Brushes.White,
                VerticalAlignment = VerticalAlignment.Center
            };
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(icon);
            panel.Children.Add(label);
            var item = new Button
            {
                Content = panel,
                Style = (Style)FindResource("ActionFlyoutItemStyle"),
            };
            item.Click += (_, _) =>
            {
                CloseActionFlyout();
                onClick();
            };
            return item;
        }

        private void ActionFlyoutSeparator()
            => ActionFlyoutItemsHost.Children.Add(new Separator { Style = (Style)FindResource("TrackContextMenuSeparatorStyle") });

        private void ShowActionFlyout(FrameworkElement? anchor, PlacementMode placement)
        {
            ActionFlyoutLayer.Visibility = Visibility.Visible;
            ActionFlyoutCard.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            ActionFlyoutLayer.UpdateLayout();
            double cardW = ActionFlyoutCard.ActualWidth > 0 ? ActionFlyoutCard.ActualWidth : ActionFlyoutCard.DesiredSize.Width;
            double cardH = ActionFlyoutCard.ActualHeight > 0 ? ActionFlyoutCard.ActualHeight : ActionFlyoutCard.DesiredSize.Height;
            double hostW = ActionFlyoutLayer.ActualWidth > 0 ? ActionFlyoutLayer.ActualWidth : ActualWidth;
            double hostH = ActionFlyoutLayer.ActualHeight > 0 ? ActionFlyoutLayer.ActualHeight : ActualHeight;

            double left, top;
            if (anchor != null && placement != PlacementMode.MousePoint)
            {
                Point topLeft = anchor.TranslatePoint(new Point(0, 0), ActionFlyoutLayer);
                left = topLeft.X + anchor.ActualWidth - cardW; // right edges aligned
                if (left < 8) left = topLeft.X;
                top = topLeft.Y + anchor.ActualHeight + 4; // directly below the button
                if (placement == PlacementMode.Top || top + cardH > hostH - 8)
                    top = topLeft.Y - cardH - 4; // flip above
            }
            else
            {
                Point mousePt = Mouse.GetPosition(ActionFlyoutLayer);
                left = mousePt.X;
                top = mousePt.Y;
            }
            left = Math.Clamp(left, 8, Math.Max(8, hostW - cardW - 8));
            top = Math.Clamp(top, 8, Math.Max(8, hostH - cardH - 8));
            Canvas.SetLeft(ActionFlyoutCard, left);
            Canvas.SetTop(ActionFlyoutCard, top);
            _activeFlyoutTrigger = anchor;
        }

        // Dismiss-click test with ZERO PlacementTarget dependency: the menu
        // closed <500ms ago AND the physical cursor is inside this button AND
        // this button is the recorded trigger (or no trigger was recorded,
        // e.g. declarative right-click menus). A different button fails the
        // identity check and opens normally on its first click.
        private bool IsDismissClickOnSameButton(ButtonBase? clicked)
        {
            if (clicked == null || _lastGlobalContextMenuClosedTick == 0) return false;
            if (Environment.TickCount64 - _lastGlobalContextMenuClosedTick >= 500) return false;
            bool sameOrUnknown = _lastMenuTriggerButton == null
                || ReferenceEquals(clicked, _lastMenuTriggerButton);
            if (!sameOrUnknown) return false;
            return IsCursorInsideElement(clicked);
        }

        private void OnAnyButtonClickPreviewGuard(object sender, RoutedEventArgs e)
        {
            if (_suppressNextClickFromMenuDismiss)
            {
                _suppressNextClickFromMenuDismiss = false;
                _lastMenuTriggerButton = null;
                e.Handled = true; // the replayed dismiss click: swallow it exactly once
                return;
            }
            if (sender is not ButtonBase clickedButton) return;
            if (!IsDismissClickOnSameButton(clickedButton)) return;
            _lastMenuTriggerButton = null;
            e.Handled = true; // dismiss click: no Click handler may re-open the menu
        }

        private static bool IsAncestorOf(DependencyObject ancestor, DependencyObject? descendant)
        {
            for (DependencyObject? node = descendant; node != null; node = VisualTreeHelper.GetParent(node))
            {
                if (ReferenceEquals(node, ancestor)) return true;
            }
            return false;
        }

        private bool IsCursorInsideElement(FrameworkElement element)
        {
            if (!GetCursorPos(out var cursor)) return false;
            Point topLeft = element.PointToScreen(new Point(0, 0));
            Point bottomRight = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
            double minX = Math.Min(topLeft.X, bottomRight.X), maxX = Math.Max(topLeft.X, bottomRight.X);
            double minY = Math.Min(topLeft.Y, bottomRight.Y), maxY = Math.Max(topLeft.Y, bottomRight.Y);
            return cursor.X >= minX && cursor.X <= maxX && cursor.Y >= minY && cursor.Y <= maxY;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Win32Point lpPoint);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct Win32Point
        {
            public int X;
            public int Y;
        }

        // Infallible dismiss-click check: a ContextMenu that just closed
        // (<350ms ago) while the PHYSICAL cursor (Win32 GetCursorPos - immune
        // to WPF capture-release staleness and anchor/sender reference
        // mismatches) sits inside this button's screen bounds means the
        // pending Click is the very click that dismissed the menu.
        private bool WasDismissClickOnAnchor(FrameworkElement? anchor)
        {
            if (anchor == null || _lastContextMenuClosedTick == 0) return false;
            if (Environment.TickCount64 - _lastContextMenuClosedTick >= 350) return false;
            if (!GetCursorPos(out var cursor)) return false;
            Point topLeft = anchor.PointToScreen(new Point(0, 0));
            Point bottomRight = anchor.PointToScreen(new Point(anchor.ActualWidth, anchor.ActualHeight));
            double minX = Math.Min(topLeft.X, bottomRight.X), maxX = Math.Max(topLeft.X, bottomRight.X);
            double minY = Math.Min(topLeft.Y, bottomRight.Y), maxY = Math.Max(topLeft.Y, bottomRight.Y);
            return cursor.X >= minX && cursor.X <= maxX && cursor.Y >= minY && cursor.Y <= maxY;
        }

        // Popup/ContextMenu close hit-test: when a menu closes BECAUSE its
        // trigger was clicked, WPF's popup HwndSource capture means the
        // window's PreviewMouseDown may never see that press. The Closed
        // handler therefore checks the cursor position directly - if it is
        // over the anchor that opened the menu, the imminent Click on that
        // anchor is a dismiss-click and must be suppressed.
        private bool IsCursorOverAnchor(FrameworkElement? anchor)
        {
            if (anchor == null || !anchor.IsVisible) return false;
            if (anchor.IsMouseOver) return true;
            if (anchor.ActualWidth <= 0 || anchor.ActualHeight <= 0) return false;
            var pos = Mouse.GetPosition(anchor);
            return pos.X >= 0 && pos.X <= anchor.ActualWidth
                && pos.Y >= 0 && pos.Y <= anchor.ActualHeight;
        }

        private void NoteMenuClosedOnAnchor(FrameworkElement? anchor)
        {
            _lastClosedTicks = Environment.TickCount64;
            _lastContextMenuClosedTick = Environment.TickCount64; // unconditional, every ContextMenu close
            if (IsCursorOverAnchor(anchor))
                _suppressContextMenuReopen = anchor;
        }
        private readonly SpeakerIconAnimator _fullPlayerSpeakerAnimator;
    // Shared-element (hero) transition state between the artists grid and the
    // artist detail page, so the reverse animation lands on the same circle.
    private Point _artistTransitionSourcePos;
    private Size _artistTransitionSourceSize;
    private Point _artistTransitionTargetPos;
    private Size _artistTransitionTargetSize;
    private string _artistTransitionArtistName = string.Empty;
    private bool _isAlbumTransition;
    private MusicTrack? _albumTransitionTrack;
    // Target album/artist of the in-flight forward hero â€” the reveal gate waits
    // until the async album load for THESE values has landed (see IsAlbumDataReady).
    private string _albumTransitionAlbumName = string.Empty;
    private string _albumTransitionArtist = string.Empty;
    private bool _isBackTransitioning;
    private bool _heroTransitionPending;
    // Set by FullPlayer/bottom-sheet (non-hero) Artist/Album menu actions;
    // consumed by the CurrentView handler to run the drill-in entrance.
    private bool _pendingFullPlayerDetailEntrance;
    private long _fullPlayerEntranceGen;
    // Playlist hero morph state (card -> PlaylistDetail and back).
    private bool _playlistHeroEntered;
    private bool _playlistOpenedFromPopup;
    private int _playlistHeroId = -1;
    private FrameworkElement? _playlistHeroSourceTile;
    private FrameworkElement? _playlistHeroSourceRight;
    private FrameworkElement? _playlistMorphCard;
    private Transform? _playlistMorphCardPrevTransform;
    private Point _playlistMorphCardPrevOrigin;
    private ScaleTransform? _playlistMorphCardScale;
    private TranslateTransform? _playlistMorphCardTranslate;
    private long _playlistHeroGen;
    private double _playlistMorphFromScaleX = 1;
    private double _playlistMorphToScaleX = 1;
    private double _playlistMorphFromRadius = 10;
    private double _playlistMorphToRadius = 12;
    private FrameworkElement? _playlistMorphLiveTarget;
    private Rect _playlistMorphFromRect;
    private Rect _playlistMorphToRect;
    private double _playlistMorphDurationMs = 300;
    private long _playlistMorphTrackingGen;
    private double _playlistMorphLostAtT = -1;
    private double _playlistMorphLandDim;
    private double _playlistMorphLandFraction = 1;
    private readonly System.Diagnostics.Stopwatch _playlistMorphTrackingWatch = new();
    // Cached tracking transforms: refreshed only when the target's layout
    // version changes (sidebar toggle / scroll layout passes), never via
    // per-frame UpdateLayout/tree walks — see MeasurePlaylistMorphTracked.
    private GeneralTransform? _morphTrackTransform;
    private GeneralTransform? _morphViewportTransform;
    private GeneralTransform? _morphOverlayTransform;
    private ScrollViewer? _morphViewportScroller;
    private int _morphLayoutVersion;
    private int _morphCachedLayoutVersion = -1;
    private EventHandler? _morphLayoutHandler;
    private bool _artistDetailEnteredViaHero;
    private bool _albumDetailEnteredViaHero;
    // Current navigation generation (see NavGate): every view change mints a new
    // one; fire-and-forget timers capture it and no-op when stale, so a delayed
    // callback can never corrupt a superseding navigation.
    private long _navGen;
    // Stashed artist hero state, saved when an album hero starts FROM the artist
    // detail page: the album entry overwrites the shared hero slot (name/pos/flags),
    // which would otherwise "steal" the artist's own reverse animation. Restored
    // when the album reverse lands back on the artist page (see StartReverseTransition).
    private (string Name, Point Pos, Size Size, bool IsAlbum, MusicTrack? Track, bool ArtistViaHero, bool AlbumViaHero)? _stashedArtistHero;
    // Source card temporarily hidden while the reverse hero flies toward it,
    // so the morphing overlay never doubles with the real card underneath.
    private FrameworkElement? _hiddenReverseTargetArt;
    private readonly List<FrameworkElement> _hiddenReverseCardTexts = new();
    private System.Windows.Threading.DispatcherTimer? _heroUnblockTimer;
    private FrameworkElement? _hiddenForwardHeroSource;
    private FrameworkElement? _hiddenForwardHeroText;

    private Point _queueDragStart;
    private bool _queuePressActive;
    private bool _queueIsDragging;
    private bool _queueIsSwiping;
    private bool _queueSwipeConsumed;
    private QueueDragVisual? _queueDragVisual;
    private Border? _queueDropIndicatorLine;
    private MusicTrack? _queueDraggedTrack;
    private int _queueDragFromIndex = -1;
    private int _queueDragOriginalIndex = -1;
    private int _queueCurrentDropIndex;
    private FrameworkElement? _queueCapturedElement;
    private bool _isCleaningUpDrag;
    private bool _isCommittingDrop;
    private bool _isTransferringCapture; // Suppresses LostMouseCapture during DragStart capture transfer
    private long _queueDropCooldownUntil;
    private int _lastDisplacedTargetIndex = -1;
    // Cached TranslateTransform per-border: found once on first access, never searched again.
    // ConditionalWeakTable holds only weak refs so containers collected by GC are released.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Border, TranslateTransform>
        _translateCache = new();
    // Cached VirtualizingStackPanel of the QueueListBox (realized containers live here).
    private VirtualizingStackPanel? _queueVsp;
    // Shared easing â€” allocated once, never recreated per animation.
    private static readonly System.Windows.Media.Animation.QuinticEase _gapEasing =
        new() { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
    // O(1) trackâ†’index lookup for the duration of a drag.
    // Built once at DragStart (O(n)), eliminates the per-recycled-container
    // Queue.IndexOf(track) O(n) scan that fired every frame during auto-scroll.
    private readonly Dictionary<MusicTrack, int> _queueIndexCache = new(256);
    // Cached at DragStart â€” QueueListBox position in QueueDragCanvas space.
    // Re-reading TranslatePoint every frame via layout-sensitive ScaleTransform
    // produces jitter that makes posInListBox.Y unstable (oscillation root cause).
    private double _queueListTopCache = double.NaN;
    private double _queueListLeftCache = double.NaN;
    private double _queueEstimatedOffset = double.NaN;
    // Row pitch of the queue list, measured from a realized row at drag start.
    // It used to be a hard-coded 60 while the rows were actually 58px apart, so the
    // gap index drifted further the longer the row was dragged (2px of error per
    // row, and a whole row off near every boundary). Measuring it keeps the drop
    // index locked to the real layout even if the row height changes again.
    private double _queueRowPitch = 48.0;
    // Deadband around a row boundary where the gap index does not switch, so
    // pointer jitter cannot flip the target back and forth.
    private const double _queueGapDeadband = 8.0;
    // Gap rate-limiter: only commit a new targetIndex when it has been stable for
    // at least 2 consecutive UpdateQueueDragVisual calls. Prevents single-frame
    // oscillations from triggering displacement animations in opposite directions.
    private int _queuePendingTargetIndex = -1;
    private int _queuePendingTargetStable = 0;
    // Cached pointer (canvas coords), fed ONLY by routed mouse events. Reading
    // Mouse.GetPosition while the pointer is outside the window returns a stale
    // near-top point, which snapped the card back to the source row mid-drag.
    private Point _queueDragCanvasMouse = new Point(double.NaN, double.NaN);

    // Physical-cursor arbitration. GetCursorPos comes straight from the OS and
    // is always correct, unlike WPF's routed coords: once the source row's
    // container is recycled mid-drag the detached container answers
    // e.GetPosition with its OLD slot (the source row) â€” feeding the card a
    // stale position even though the cursor is at the bottom. That exact read
    // (cardListY=214 = source row) is what snapped the card back. So the CARD
    // position is derived from the OS cursor via PointFromScreen â€” WPF event
    // coords are never consulted while dragging.
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(ref NativePOINT lpPoint);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct NativePOINT { public int X; public int Y; }

    private bool TryGetPhysicalPoint(out Point screen, out bool outside, out double winY)
    {
        screen = default; outside = true; winY = double.NaN;
        try
        {
            var nat = new NativePOINT();
            if (!GetCursorPos(ref nat)) return false;
            screen = new Point(nat.X, nat.Y);
            Point tl = PointToScreen(new Point(0, 0));
            double h = ActualHeight, w = ActualWidth;
            winY = nat.Y - tl.Y;
            outside = !(nat.X >= tl.X - 2 && nat.X <= tl.X + w + 2 && nat.Y >= tl.Y - 2 && nat.Y <= tl.Y + h + 2);
            return true;
        }
        catch { return false; }
    }

    // â”€â”€ Frame-pacing: single CompositionTarget.Rendering loop drives marquee,
    //     lyrics scroll glide, and queue auto-scroll. Elapsed-time based => speed
    //     stays identical on 60/120/144 Hz. Subscription lifecycle:
    //       - First animation starts  â†’ subscribe
    //       - Every vsync while active â†’ update animation using elapsed time
    //       - Last animation finishes â†’ unsubscribe immediately
    private EventHandler? _perfRenderHandler;
    private long _lastPerfTicks;
    private static readonly double _perfTicksPerMs = Stopwatch.Frequency / 1000.0;
    private bool _miniMarqueeActive;
    private bool _fpMarqueeActive;
    private bool _lyricsScrollActive;
    private bool _queueAutoScrollActive;
    // Accumulated scroll velocity (rows per 25ms base tick). Increases while
    // held at top/bottom edge (acceleration), decays when released (deceleration).
    private double _queueScrollVelocity = 0.0;
    private int    _queueScrollDir      = 0; // last scroll direction (-1 up, +1 down)

    public MainWindow()
    {
InitializeComponent();
       // Clicking a nav Button gives it keyboard focus, which raises
       // RequestBringIntoView and makes the ScrollViewer jump instantly -
       // overriding SmoothScrollSidebarTo. Block it at the buttons (the
       // event target, before ScrollContentPresenter can act); clipped
       // selections are revealed by the smooth scroll instead.
       foreach (var navButton in new[] { NavHome, NavSongs, NavFolders, NavPlaylists, NavFavorites, NavRecent, NavEqualizer, NavSoundEffects, NavThemes, NavSleepTimer })
           navButton.RequestBringIntoView += SidebarNavButton_RequestBringIntoView;
       AllSongsTabStrip.Tabs = new[] { "Tracks", "Artists", "Albums", "Genres", "Folders" };
       AllSongsTabStrip.SelectionChanged += AllSongsTabStrip_SelectionChanged;
       ThemeCategoryTabStrip.SelectionChanged += ThemeCategoryTabStrip_SelectionChanged;
       ArtistDetailTabStrip.SelectionChanged += ArtistDetailTabStrip_SelectionChanged;
       ArtistDetailTabStrip.Tabs = new[] { "Tracks 0", "Albums 0" };
       ThemeCategoryTabStrip.TargetContent = ThemeWallpaperGridHost;
       ArtistDetailTabStrip.TargetContent = ArtistDetailContentHost;
       _trackTableViews = new TrackTableView?[]
       {
           AllSongsListBox, FavoritesList, RecentPlayList, RecentAddList, MostPlayedList,
           ArtistDetailList, FolderDetailList, AlbumDetailListBox, AlbumMusicList, PlaylistDetailList, GenreDetailList
       };
   _miniPlayerSpeakerAnimator = new SpeakerIconAnimator(MiniSpeakerBodyPath, MiniSpeakerWave1Path, MiniSpeakerWave2Path, MiniSpeakerMutePath);
   _fullPlayerSpeakerAnimator = new SpeakerIconAnimator(FullPlayerSpeakerBodyPath, FullPlayerSpeakerWave1Path, FullPlayerSpeakerWave2Path, FullPlayerSpeakerMutePath);
   SpeedPitchPopup.Placement = PlacementMode.Custom;
   SpeedPitchPopup.CustomPopupPlacementCallback = SpeedPitchPopup_CustomPlacementCallback;
   SpeedPitchPopup.Closed += (_, _) =>
   {
       _speedPitchPopupLastClosedUtc = DateTime.UtcNow;
       NoteMenuClosedOnAnchor(SpeedPitchPopup.PlacementTarget as FrameworkElement);
       DetachSpeedPitchOutsideClick();
   };
   PreviewMouseLeftButtonDown += ActionFlyout_PreviewMouseLeftButtonDown;
   PreviewMouseRightButtonDown += ActionFlyout_PreviewMouseRightButtonDown;
   EventManager.RegisterClassHandler(typeof(ContextMenu), ContextMenu.ClosedEvent, new RoutedEventHandler(OnAnyContextMenuClosed), true);
   EventManager.RegisterClassHandler(typeof(ButtonBase), ButtonBase.ClickEvent, new RoutedEventHandler(OnAnyButtonClickPreviewGuard), true);
   MusicPlayer.Diagnostics.ScrollProbe.Attach(this);
   MusicPlayer.Diagnostics.FpsTelemetry.Start();
   Closed += (_, _) => MusicPlayer.Diagnostics.FpsTelemetry.Stop();
   SmoothScrollHelper.Initialize();
   DataContextChanged += OnDataContextChanged;
   Loaded += OnWindowLoaded;
   Deactivated += OnWindowDeactivated;

        Activated += OnWindowActivated;
        StateChanged += OnWindowStateChanged;
        PreviewMouseUp += Window_PreviewMouseUp;
        LostMouseCapture += Window_LostMouseCapture;
        // Any real activity marks the interaction clock: background jobs
        // (wallpaper thumbs, artist face-crop upgrade) gate and cancel on it,
        // so returning to the app after a pause must be visible to those gates
        // â€” previously ONLY wheel/tab/navigation marked it, which let heavy
        // jobs keep running under the user's first clicks (return-lag).
        PreviewMouseMove += (_, _) => SmoothScrollHelper.MarkInteraction();
        PreviewMouseDown += (_, _) => SmoothScrollHelper.MarkInteraction();
        PreviewMouseDown += Window_PreviewMouseDown;
        PreviewKeyDown   += (_, _) => SmoothScrollHelper.MarkInteraction();
        PreviewKeyDown   += (_, e) =>
        {
            if (e.Key == Key.Escape && PlaylistAddSongsOverlay.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                HidePlaylistAddSongsOverlay();
            }
            else if (e.Key == Key.Escape && ActionFlyoutLayer.Visibility == Visibility.Visible)
            {
                e.Handled = true;
                CloseActionFlyout();
            }
            else if (e.Key == Key.Escape && SpeedPitchPopup.IsOpen)
            {
                e.Handled = true;
                CloseSpeedPitchPopupImmediate();
            }
            else if (e.Key == Key.Escape && ViewModel?.ShowLrcEditOverlay == true)
            {
                // Same cancel path as the card's Cancel / close buttons.
                e.Handled = true;
                ViewModel.CancelLrcEditCommand.Execute(null);
            }
            else if (e.Key == Key.Escape
                     && Keyboard.FocusedElement is TextBox { Name: var focusedName }
                     && focusedName.EndsWith("SearchBox", StringComparison.Ordinal))
            {
                // Escape clears the query; an empty query restores the full list.
                e.Handled = true;
                if (ViewModel != null)
                {
                    ViewModel.SearchQuery = string.Empty;
                    ViewModel.SearchResults.Clear();
                }
            }
        };

        // Debounce the marquee re-measure on resize: Start*Marquee calls UpdateLayout(),
        // a synchronous full-tree layout pass. Running that on every SizeChanged event
        // (dozens per second while dragging the resize border) freezes the whole window.
        _resizeMarqueeTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        _resizeMarqueeTimer.Tick += (_, _) =>
        {
            _resizeMarqueeTimer.Stop();
            StartMiniTitleMarquee();
            StartFpTitleMarquee();
        };
        AttachGridTransitions();
        SizeChanged += (_, _) =>
        {
            _resizeMarqueeTimer.Stop();
            if (!_isInSizeMove && !_sidebarAnimInProgress)
            {
                _resizeMarqueeTimer.Start();
                MarkGlassBackdropDirty();
            }
        };
        LocationChanged += Window_LocationChanged;

        // Single reusable timer for the "pause auto-follow after user scrolls
        // lyrics" behavior. Created once instead of allocating a new timer on
        // every ScrollChanged event (wheel scrolling used to allocate one per tick).
        _lyricsUserScrollPause = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(3)
        };
        _lyricsUserScrollPause.Tick += (_, _) =>
        {
            _lyricsUserScrollPause.Stop();
            ScrollLyricsToCurrent();
        };
    }

    private void OnDataContextChanged(object? sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldVm)
        {
            oldVm.PropertyChanged -= OnViewModelPropertyChanged;
            oldVm.PropertyChanged -= OnBackgroundPropertyChanged;
            oldVm.Toasts.CollectionChanged -= Toasts_CollectionChanged;
            ClearToastPills();
            oldVm.WallpaperSettingsCommitted -= OnWallpaperSettingsCommitted;
            oldVm.Queue.CollectionChanged -= OnQueueCollectionChanged;
            oldVm.WallpaperCategories.CollectionChanged -= OnWallpaperCategoriesChanged;
            oldVm.ScrollToCurrentTrackRequested -= OnScrollToCurrentTrackRequested;
            oldVm.AddToPlaylistRequested -= ShowAddToPlaylistModal;
            oldVm.AddToPlaylistCompleted -= HideAddToPlaylistModal;
            oldVm.Playlists.CollectionChanged -= AddToPlaylistPlaylistsChanged;
        }
        if (e.NewValue is MainViewModel newVm)
        {
            ViewModel = newVm;
            SynchronizeHeaderTabs(newVm);
            UpdateAdaptiveHeaderLayout();
            Converters.ArtistImageConverter.SharedViewModel = newVm;
            newVm.PropertyChanged += OnViewModelPropertyChanged;
            _miniPlayerSpeakerAnimator.Update(newVm.Volume, animate: false);
            UpdateSpeedPitchTriggerLabels();
            _fullPlayerSpeakerAnimator.Update(newVm.Volume, animate: false);
            newVm.Queue.CollectionChanged += OnQueueCollectionChanged;
            newVm.WallpaperCategories.CollectionChanged += OnWallpaperCategoriesChanged;
            newVm.ScrollToCurrentTrackRequested += OnScrollToCurrentTrackRequested;
            newVm.AddToPlaylistRequested += ShowAddToPlaylistModal;
            newVm.AddToPlaylistCompleted += HideAddToPlaylistModal;
            newVm.Playlists.CollectionChanged += AddToPlaylistPlaylistsChanged;
            newVm.PropertyChanged += OnBackgroundPropertyChanged;
            newVm.Toasts.CollectionChanged += Toasts_CollectionChanged;
            for (int toastIndex = 0; toastIndex < newVm.Toasts.Count; toastIndex++)
                ShowToastPill(newVm.Toasts[toastIndex], toastIndex);
            newVm.WallpaperSettingsCommitted += OnWallpaperSettingsCommitted;
            if (!newVm.IsInitializing && LoadingOverlay != null && _initialWallpaperReady)
            {
                TryCompleteStartupPresentation();
            }
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
            {
                _bgDirty = true;
                _glassDirty = true;
                EnsureBlurCache();
                UpdateAdaptiveSliderContrast();
                UpdateAdaptiveTableSurface();
            });
            RestoreWindowState();
        }
    }

    /// <summary>Publishes k for the adaptive table surfaces: the wallpaper
    /// alpha drives it while a wallpaper is active; otherwise k = 0 keeps
    /// the native table look untouched.</summary>
    private void UpdateAdaptiveTableSurface(double? previewAlpha = null)
    {
        if (ViewModel is not { } vm)
        {
            Views.Controls.AdaptiveTableSurface.Update(0, false);
            return;
        }
        // A wallpaper is rendered behind the UI whenever one is selected;
        // without one, k stays 0 (native contrast).
        bool isWallpaperTheme = !string.IsNullOrEmpty(vm.BackgroundImagePath);
        // While the Theme Editor slider moves, its preview value is the live
        // one; otherwise the committed WallpaperAlpha (both 0..255).
        Views.Controls.AdaptiveTableSurface.Update(previewAlpha ?? vm.WallpaperAlpha, isWallpaperTheme);
    }

    private void OnWallpaperSettingsCommitted(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnWallpaperSettingsCommitted(sender, e)));
            return;
        }
        LogHelper.LogInfo("[WallpaperPerf] ConfirmRequested");
        _bgDirty = true;
        _glassDirty = true;
        _blurApplyRequestTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        long gen = ViewModel?.ThemeApplyGeneration ?? 0;
        RebuildBlurCache(success => ViewModel?.NotifyThemeApplyCompleted(gen, success));
    }

    private void OnBackgroundPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnBackgroundPropertyChanged(sender, e)));
            return;
        }

        if (ViewModel?.IsThemeCommitting == true)
        {
            // Coalesce: single apply handled by WallpaperSettingsCommitted.
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.BackgroundImagePath))
        {
            // Actual wallpaper selection must not wait for the 200ms debounce:
            // kick the (async, generation-guarded) rebuild immediately. The
            // ShowWallpaperPreview is now a no-op, so no temporary thumbnail is painted.
            _bgDirty = true;
            RebuildBlurCache();
        }
        else if (e.PropertyName == nameof(MainViewModel.WallpaperBlur))
        {
            // Explicit apply: rebuild immediately (no debounce).
            _bgDirty = true;
            _blurApplyRequestTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            LogHelper.LogInfo("[WallpaperPerf] ApplyRequested");
            RebuildBlurCache();
            // The TopBar/Sidebar glass surfaces sample the same live pipeline:
            // refresh them in the same pass (blur is part of the glass cache
            // key) instead of leaving the stale snapshot until a wallpaper
            // change, resize, or restart.
            _glassDirty = true;
            RebuildGlassBackdropCache();
        }
        else if (e.PropertyName == nameof(MainViewModel.ThemeEditAlpha))
        {
            // Theme Editor slider drag: live k preview, same 0..255 range.
            UpdateAdaptiveTableSurface(ViewModel?.ThemeEditAlpha);
        }
        else if (e.PropertyName == nameof(MainViewModel.WallpaperAlpha))
        {
            UpdateAdaptiveTableSurface();
            _ = ApplyWallpaperAlphaToBackgroundAsync();
            if (Dispatcher.CheckAccess())
            {
                RebuildGlassBackdropCache();
                if (_glassBackdropCache == null || !ReferenceEquals(_glassCacheSource, _glassWallpaperSource))
                {
                    _glassDirty = true;
                    EnsureBlurCache();
                }
                else
                {
                    _glassDirty = false;
                }
            }
            else
            {
                _glassDirty = true;
                EnsureBlurCache();
            }
        }
    }

    private void Window_LocationChanged(object? sender, EventArgs e)
    {
        CloseSpeedPitchPopupImmediate();
        var dpi = VisualTreeHelper.GetDpi(this);
        if (Math.Abs(dpi.DpiScaleX - _glassCacheDpiX) > 0.001 ||
            Math.Abs(dpi.DpiScaleY - _glassCacheDpiY) > 0.001)
        {
            MarkGlassBackdropDirty();
        }
    }

    private bool _bgDirty;
    private System.Windows.Threading.DispatcherTimer? _bgBlurTimer;
    private bool _glassDirty;
    private bool _initialWallpaperReady;
    private bool _startupPresentationCompleted;
    private ImageSource? _glassWallpaperSource;
    private ImageSource? _glassCacheSource;
    private ImageSource? _wallpaperDisplaySource;
    private BitmapSource? _glassBackdropCache;
    private VisualBrush? _headerGlassBrush;
    private VisualBrush? _sidebarGlassBrush;
    private VisualBrush? _brandGlassBrush;
    private double _glassCacheWidth;
    private double _glassCacheHeight;
    private double _glassCacheDpiX;
    private double _glassCacheDpiY;
    private double _glassCacheAlpha = double.NaN;
    private double _glassCacheBlur = double.NaN;
    private long _wallpaperAlphaApplyGeneration;

    private bool _isInSizeMove;

    private void MarkGlassBackdropDirty()
    {
        if (_isInSizeMove) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(MarkGlassBackdropDirty));
            return;
        }
        _glassDirty = true;
        EnsureBlurCache();
    }

    private void EnsureBlurCache()
    {
        if (_bgBlurTimer == null)
        {
            _bgBlurTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _bgBlurTimer.Tick += (_, _) =>
            {
                _bgBlurTimer.Stop();
                if (_bgDirty)
                {
                    _bgDirty = false;
                    RebuildBlurCache();
                }
                if (_glassDirty)
                {
                    _glassDirty = false;
                    RebuildGlassBackdropCache();
                }
            };
        }
        _bgBlurTimer.Stop();
        _bgBlurTimer.Start();
    }

    private void SetWallpaperSources(ImageSource displaySource, ImageSource glassSource, double wallpaperLuminance = 0.58)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => SetWallpaperSources(displaySource, glassSource, wallpaperLuminance)));
            return;
        }

        _wallpaperDisplaySource = displaySource;
        _wallpaperLuminance = wallpaperLuminance;
        UpdateAdaptiveSliderContrast();
        if (BackgroundImage != null && BackgroundImage.Source == null)
        {
            BackgroundImage.Source = displaySource;
        }
        _ = ApplyWallpaperAlphaToBackgroundAsync();
        // Always re-evaluate the glass surfaces here: a blur/alpha-only
        // rebuild reuses the same decoded wallpaper instance (decode cache
        // hit), so gating on a reference change would skip exactly those
        // updates and leave the TopBar/Sidebar showing the stale glass
        // snapshot. RebuildGlassBackdropCache self-gates on its validity key
        // (source / size / DPI / alpha / blur), so this stays a no-op when
        // nothing relevant changed.
        _glassWallpaperSource = glassSource;
        {
            // Synchronize the glass surfaces with the new wallpaper source right
            // away instead of waiting for the 200ms debounce, so no stale glass
            // remains over the new background. Heavy decode stays off-thread;
            // only the (already necessary) RenderTargetBitmap pass runs here.
            if (Dispatcher.CheckAccess())
            {
                RebuildGlassBackdropCache();
                if (_glassBackdropCache == null || !ReferenceEquals(_glassCacheSource, _glassWallpaperSource))
                {
                    _glassDirty = true;
                    EnsureBlurCache();
                }
                else
                {
                    _glassDirty = false;
                }
            }
            else
            {
                _glassDirty = true;
                EnsureBlurCache();
            }
        }

        // Signal startup wallpaper readiness on the first successful commit.
        if (!_initialWallpaperReady)
        {
            _initialWallpaperReady = true;
            Dispatcher.BeginInvoke(new Action(TryCompleteStartupPresentation));
        }


    }

    private async Task ApplyWallpaperAlphaToBackgroundAsync()
    {
        if (!Dispatcher.CheckAccess())
        {
            var operation = Dispatcher.InvokeAsync(ApplyWallpaperAlphaToBackgroundAsync);
            await operation.Task.Unwrap();
            return;
        }

        var source = _wallpaperDisplaySource;
        if (source == null) return;

        long generation = ++_wallpaperAlphaApplyGeneration;
        double alpha = ViewModel?.WallpaperAlphaOpacity ?? 0;
        if (alpha <= 0)
        {
            BackgroundImage.Source = source;
            return;
        }

        if (source is not BitmapSource bitmap)
        {
            LogHelper.LogError(
                "[Wallpaper] alpha composition requires a bitmap source",
                new InvalidOperationException($"Unsupported wallpaper source type: {source.GetType().FullName}"));
            return;
        }

        try
        {
            var composited = await Task.Run(() => WallpaperAlphaCompositor.Apply(bitmap, alpha));
            if (generation != _wallpaperAlphaApplyGeneration ||
                !ReferenceEquals(source, _wallpaperDisplaySource) ||
                Math.Abs(alpha - (ViewModel?.WallpaperAlphaOpacity ?? 0)) > 0.000001)
            {
                return;
            }

            BackgroundImage.Source = composited;
        }
        catch (Exception ex)
        {
            LogHelper.LogError("[Wallpaper] failed to apply wallpaper alpha", ex);
        }
    }

    private void RebuildGlassBackdropCache()
    {
        long probeStart = SidebarPerfProbe.BeginGlassRebuild();
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RebuildGlassBackdropCache));
            SidebarPerfProbe.EndGlassRebuild(probeStart, actual: false, skipped: true);
            return;
        }

        if (RootBorder == null || BackgroundImage == null)
        {
            SidebarPerfProbe.EndGlassRebuild(probeStart, actual: false, skipped: true);
            return;
        }

        // Live GPU path: the TopBar/Sidebar surfaces sample the BackgroundImage
        // element directly through a VisualBrush (see UpdateGlassSurfaceBrush),
        // so they repaint in the exact same frame the main canvas swaps its
        // blurred/alpha-composited source — no off-thread RenderTargetBitmap
        // render and no debounce. A "rebuild" here only re-points the brush
        // viewboxes at current bounds and refreshes the validity fields the
        // dirty-checks in the alpha/wallpaper handlers consult.
        if (BackgroundImage.Source is BitmapSource bitmap)
            _glassBackdropCache = bitmap;
        _glassCacheSource = _glassWallpaperSource;
        var dpi = VisualTreeHelper.GetDpi(this);
        _glassCacheWidth = RootBorder.ActualWidth;
        _glassCacheHeight = RootBorder.ActualHeight;
        _glassCacheDpiX = dpi.DpiScaleX;
        _glassCacheDpiY = dpi.DpiScaleY;
        _glassCacheAlpha = ViewModel?.WallpaperAlphaOpacity ?? 0;
        _glassCacheBlur = ViewModel?.WallpaperBlur ?? 0;
        UpdateGlassSurfaceBrushes();
        SidebarPerfProbe.EndGlassRebuild(probeStart, actual: true, skipped: false);
    }

    private void UpdateGlassSurfaceBrushes()
    {
        if (RootBorder == null ||
            RootBorder.ActualWidth <= 0 || RootBorder.ActualHeight <= 0)
        {
            return;
        }

        UpdateGlassSurfaceBrush(HeaderGlassSurface, ref _headerGlassBrush);
        UpdateGlassSurfaceBrush(SidebarBorder, ref _sidebarGlassBrush);
        UpdateGlassSurfaceBrush(SidebarBrandGlass, ref _brandGlassBrush);
    }

    private void UpdateGlassSurfaceBrush(Border? surface, ref VisualBrush? brush)
    {
        if (surface == null || !surface.IsLoaded || RootBorder == null || BackgroundImage == null) return;

        string probeSurface = ReferenceEquals(surface, HeaderGlassSurface) ? "header"
            : ReferenceEquals(surface, SidebarBorder) ? "sidebar"
            : ReferenceEquals(surface, SidebarBrandGlass) ? "brand" : "other";
        long probeStart = SidebarPerfProbe.BeginSurfaceUpdate(probeSurface);
        long setupStart = probeStart != 0 ? Stopwatch.GetTimestamp() : 0;

        // Live VisualBrush sampling the main wallpaper element: the brush
        // repaints whenever BackgroundImage repaints (blur/alpha/wallpaper
        // swap), so TopBar/Sidebar update on the exact same GPU frame as the
        // main canvas with zero debounce and no off-thread render pass.
        // ViewboxUnits=Absolute + Viewport relative to bounds maps the sampled
        // sub-rect (in BackgroundImage local coordinates, which coincide with
        // RootBorder coordinates) onto the full surface.
        bool imageAssigned = false;
        brush ??= new VisualBrush
        {
            Visual = BackgroundImage,
            Stretch = Stretch.Fill,
            TileMode = TileMode.None,
            ViewboxUnits = BrushMappingMode.Absolute,
            ViewportUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewport = new Rect(0, 0, 1, 1)
        };
        if (!ReferenceEquals(surface.Background, brush))
        {
            surface.Background = brush;
            imageAssigned = true;
        }

        long imageTicks = 0;
        long setupTicks = setupStart != 0 ? Stopwatch.GetTimestamp() - setupStart : 0;

        long transformStart = probeStart != 0 ? Stopwatch.GetTimestamp() : 0;
        var origin = surface.TransformToAncestor(RootBorder).Transform(new Point(0, 0));
        long transformTicks = transformStart != 0 ? Stopwatch.GetTimestamp() - transformStart : 0;

        var viewbox = new Rect(
            origin.X,
            origin.Y,
            surface.ActualWidth,
            surface.ActualHeight);

        bool viewboxSet = false;
        bool viewboxChanged = false;
        long viewboxTicks = 0;
        if (SidebarPerfProbe.FreezeGlassViewboxDuringMotion && SidebarPerfProbe.IsMotionActive)
        {
            // Diagnostic C only: keep the last valid glass sample mapping for the
            // duration of the motion. The final UpdateGlassSurfaceBrushes() after
            // EndMotion() restores the exact mapping.
            SidebarPerfProbe.RecordViewboxSkipped();
        }
        else
        {
            viewboxChanged = brush.Viewbox != viewbox;
            long viewboxStart = probeStart != 0 ? Stopwatch.GetTimestamp() : 0;
            brush.Viewbox = viewbox;
            viewboxSet = true;
            viewboxTicks = viewboxStart != 0 ? Stopwatch.GetTimestamp() - viewboxStart : 0;
        }

        SidebarPerfProbe.EndSurfaceUpdate(probeStart, transformTicks, viewboxTicks,
            imageTicks, setupTicks, viewboxChanged, viewboxSet, imageAssigned);
    }

    private void SidebarGlassSurface_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isInSizeMove || _sidebarAnimInProgress) return;
        // Refresh the glass sample mapping whenever the sidebar (or the surfaces sharing
        // this pipeline) resizes — INCLUDING while the drawer width animation is running.
        // UpdateGlassSurfaceBrush only sets brush Viewbox/Background properties (no layout
        // invalidation), so per-frame refresh during the 280ms toggle is cheap and keeps
        // the frosted sample and its dark tint regions aligned with the animated surface
        // instead of stretching the stale region and snapping on completion.
        long probeStart = SidebarPerfProbe.BeginGlassHandler(sender);
        UpdateGlassSurfaceBrushes();
        SidebarPerfProbe.EndGlassHandler(probeStart);
    }

    private System.Windows.Media.ImageSource? _solidWallpaperFallback;
    // Generation guard for async wallpaper loads: only the latest requested
    // wallpaper may apply its result — a stale decode finishing late must never
    // overwrite a newer selection.
    private long _bgGen;
    private long _blurApplyRequestTicks;
    private readonly System.Collections.Generic.List<(long Gen, System.Action<bool> Callback)> _themeRebuildCallbacks = new();
    private readonly object _themeRebuildCallbacksLock = new();
    private System.Threading.CancellationTokenSource? _wallpaperRebuildCts;
    private string _lastRebuiltWallpaperPath = string.Empty;

    private void MonitorDispatcherOperation(System.Windows.Threading.DispatcherOperation op, long gen)
    {
        if (op.Status == System.Windows.Threading.DispatcherOperationStatus.Aborted)
        {
            CompleteThemeRebuildCallback(gen, false);
            return;
        }
        if (op.Status == System.Windows.Threading.DispatcherOperationStatus.Completed)
            return;

        System.EventHandler? completedHandler = null;
        System.EventHandler? abortedHandler = null;
        Action finalize = () =>
        {
            if (completedHandler != null) op.Completed -= completedHandler;
            if (abortedHandler != null) op.Aborted -= abortedHandler;
            if (op.Status != System.Windows.Threading.DispatcherOperationStatus.Completed)
                CompleteThemeRebuildCallback(gen, false);
        };
        completedHandler = (s, e) => finalize();
        abortedHandler = (s, e) => finalize();
        op.Completed += completedHandler;
        op.Aborted += abortedHandler;

        if (op.Status == System.Windows.Threading.DispatcherOperationStatus.Aborted)
            finalize();
    }

    private void CompleteThemeRebuildCallback(long gen, bool success)
    {
        System.Action<bool>? cb = null;
        lock (_themeRebuildCallbacksLock)
        {
            for (int i = _themeRebuildCallbacks.Count - 1; i >= 0; i--)
            {
                if (_themeRebuildCallbacks[i].Gen == gen)
                {
                    cb = _themeRebuildCallbacks[i].Callback;
                    _themeRebuildCallbacks.RemoveAt(i);
                    break;
                }
            }
        }
        if (cb != null)
        {
            try { cb(success); }
            catch { }
        }
    }

    private void RebuildBlurCache(System.Action<bool>? onComplete = null)
    {
        // Dispatcher affinity: settings/theme paths raise this off the UI thread
        // (LoadSettings runs on ThreadPool). Touching live visuals from there throws
        // and was swallowed → black background until a resize rebuilt on UI thread.
        if (!Dispatcher.CheckAccess())
        {
            LogHelper.LogInfo("[Wallpaper] rebuild: marshaling to UI thread");
            try
            {
                Dispatcher.BeginInvoke(new Action(() => RebuildBlurCache(onComplete)));
            }
            catch
            {
                try { onComplete?.Invoke(false); } catch { }
            }
            return;
        }
        long gen = ++_bgGen;

        // Supersede any previous pending theme rebuild callbacks.
        List<long> staleGens;
        lock (_themeRebuildCallbacksLock)
        {
            staleGens = _themeRebuildCallbacks.Select(x => x.Gen).Distinct().ToList();
        }
        foreach (var staleGen in staleGens)
            CompleteThemeRebuildCallback(staleGen, false);

        if (onComplete != null)
        {
            lock (_themeRebuildCallbacksLock)
            {
                _themeRebuildCallbacks.Add((gen, onComplete));
            }
        }
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        var oldCts = _wallpaperRebuildCts;
        var cts = new System.Threading.CancellationTokenSource();
        _wallpaperRebuildCts = cts;
        try { oldCts?.Cancel(); } catch { }
        var token = cts.Token;
        MusicPlayer.Models.WallpaperItem? targetItem = null;
        try
        {
            var vm = ViewModel;
            if (vm == null)
            {
                // No ViewModel yet — apply solid fallback so the loading overlay
                // can eventually dismiss, and retry when DataContext is set.
                ApplySolidWallpaperFallback();
                CompleteThemeRebuildCallback(gen, false);
                return;
            }

            string path = vm.BackgroundImagePath;
            double blurRadius = vm.WallpaperBlur;
            bool wantBlur = blurRadius >= 0.5;

            var resolvedCurrent = WallpaperCatalog.Resolve(path);
            targetItem = vm.Wallpapers.FirstOrDefault(w => w.IsSelected)
                ?? (resolvedCurrent != null ? vm.Wallpapers.FirstOrDefault(w => string.Equals(w.StableId, resolvedCurrent.Id, StringComparison.OrdinalIgnoreCase)) : null)
                ?? vm.Wallpapers.FirstOrDefault(w =>
                    string.Equals(w.ResourceUri, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(w.FilePath, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(w.StableId, path, StringComparison.OrdinalIgnoreCase));

            bool isNewWallpaperLoad = !string.Equals(path, _lastRebuiltWallpaperPath, StringComparison.OrdinalIgnoreCase) || (targetItem != null && targetItem.IsLoading);
            if (isNewWallpaperLoad)
            {
                _lastRebuiltWallpaperPath = path;
                if (targetItem != null)
                {
                    targetItem.IsLoading = true;
                    targetItem.LoadProgress = targetItem.LoadProgress > 0 ? targetItem.LoadProgress : 5;
                    targetItem.HasLoadError = false;
                }
            }

            // Resolve which URI to load (cheap stat only): user file â†’ bundled default.
            string? primary = null;
            string kind = "none";
            if (!string.IsNullOrEmpty(path))
            {
                if (path.StartsWith("pack:", StringComparison.OrdinalIgnoreCase))
                {
                    primary = path;
                    kind = "pack";
                }
                else if (System.IO.File.Exists(path))
                {
                    primary = path;
                    kind = "file";
                }
                else
                {
                    LogHelper.LogInfo($"[Wallpaper] resolve: file not found '{DescribeWallpaperPath(path)}' â†’ trying default");
                }
            }
            const string fallbackPack = "pack://application:,,,/wallpaper/defaut/bg_005.png";
            LogHelper.LogInfo($"[Wallpaper] rebuild start: kind={kind} blur={(wantBlur ? blurRadius.ToString("0") : "off")} {DescribeWallpaperPath(path)}");

            // Heavy decode off the UI thread (4K JPEGs stall it for 100ms+).
            // The original is decoded at full quality (sane cap); the blur works
            // on a small render of it â€” never a downscaled replacement.
            int decodeW = ComputeWallpaperDecodeWidth();
            string? primaryCopy = primary;
            string kindCopy = kind;
            long queueTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            System.Threading.Tasks.Task.Run(() =>
            {
                if (token.IsCancellationRequested) return;
                long queueMs = (long)ElapsedMs(queueTicks);
                string cacheKey = (primaryCopy ?? "") + "|" + decodeW;
                BitmapImage? decoded = null;
                if (primaryCopy != null && TryGetCachedWallpaper(cacheKey, out decoded))
                {
                    LogHelper.LogInfo($"[Wallpaper] cache hit: {kindCopy} {decoded!.PixelWidth}x{decoded!.PixelHeight}");
                    try { Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen != _bgGen || targetItem == null) return;
                        targetItem.LoadProgress = 55;
                    })); } catch { }
                }
                else
                {
                    try { Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen != _bgGen || targetItem == null) return;
                        targetItem.LoadProgress = 20;
                    })); } catch { }
                    decoded = (primaryCopy != null)
                        ? TryDecodeWallpaper(primaryCopy, decodeW, kindCopy)
                        : null;
                    if (decoded != null) StoreCachedWallpaper(cacheKey, decoded);
                    try { Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen != _bgGen || targetItem == null) return;
                        targetItem.LoadProgress = 60;
                    })); } catch { }
                }
                if (decoded == null)
                {
                    try { Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (gen != _bgGen || targetItem == null) return;
                        targetItem.LoadProgress = 50;
                    })); } catch { }
                    decoded = TryDecodeWallpaper(fallbackPack, decodeW, "pack-default");
                    if (decoded != null) kindCopy = "pack-default";
                }
                LogHelper.LogInfo($"[Wallpaper] decode ready: queueMs={queueMs} {kindCopy} {(decoded != null ? $"{decoded.PixelWidth}x{decoded.PixelHeight}" : "null")}");
                BitmapImage? finalDecoded = decoded;
                // Decoded bitmap instances are frozen, so pixel access is safe on this worker.
                // Carry only the resulting scalar across to the UI dispatcher.
                double finalLuminance = finalDecoded is null
                    ? 0.58
                    : AdaptiveSliderContrast.EstimateLuminance(finalDecoded);
                string finalKind = kindCopy;
                if (token.IsCancellationRequested) return;
                System.Windows.Threading.DispatcherOperation? finalDecodeOp = null;
                try
                {
                    finalDecodeOp = Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (gen != _bgGen)
                    {
                        LogHelper.LogInfo($"[Wallpaper] rebuild: stale result discarded ({finalKind})");
                        if (targetItem != null)
                        {
                            targetItem.IsLoading = false;
                            targetItem.HasLoadError = false;
                            targetItem.LoadProgress = 0;
                        }
                        return;
                    }
                    if (finalDecoded == null)
                    {
                        LogHelper.LogInfo($"[Wallpaper] rebuild: no usable source ({DescribeWallpaperPath(path)}) â†’ solid fallback");
                        ApplySolidWallpaperFallback();
                        if (targetItem != null)
                        {
                            targetItem.HasLoadError = true;
                            targetItem.IsLoading = false;
                        }
                        CompleteThemeRebuildCallback(gen, false);
                        return;
                    }
                    if (!wantBlur)
                    {
                        if (targetItem != null) targetItem.LoadProgress = 90;
                        SetWallpaperSources(finalDecoded, finalDecoded, finalLuminance);
                        if (targetItem != null)
                        {
                            targetItem.LoadProgress = 100;
                            targetItem.IsLoading = false;
                        }
                        LogHelper.LogInfo($"[Wallpaper] rebuild ok: kind={finalKind} sharp {finalDecoded.PixelWidth}x{finalDecoded.PixelHeight} appliedMs={ElapsedMs(t0):0}");
                        CompleteThemeRebuildCallback(gen, true);
                        return;
                    }
                    int dw = (int)ActualWidth, dh = (int)ActualHeight;
                    if (dw < 10 || dh < 10)
                    {
                        // Not laid out yet — show the sharp original now; defer blur until
                        // dimensions become valid, with a bounded retry (no hang).
                        if (targetItem != null) targetItem.LoadProgress = 90;
                        SetWallpaperSources(finalDecoded, finalDecoded, finalLuminance);
                        if (targetItem != null)
                        {
                            targetItem.LoadProgress = 100;
                            targetItem.IsLoading = false;
                        }
                        LogHelper.LogInfo($"[Wallpaper] rebuild: not laid out yet, showing original ({finalKind})");
                        _bgDirty = true;
                        int layoutAttempts = 0;
                        var layoutTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                        EventHandler layoutTick = null!;
                        layoutTick = (_, _) =>
                        {
                            layoutAttempts++;
                            if (_bgGen != gen)
                            {
                                layoutTimer.Stop();
                                layoutTimer.Tick -= layoutTick;
                                return;
                            }
                            if (!IsLoaded)
                            {
                                layoutTimer.Stop();
                                layoutTimer.Tick -= layoutTick;
                                CompleteThemeRebuildCallback(gen, false);
                                return;
                            }
                            if (ActualWidth >= 10 && ActualHeight >= 10)
                            {
                                layoutTimer.Stop();
                                layoutTimer.Tick -= layoutTick;
                                // Transfer the pending callback to a fresh rebuild now
                                // that dimensions are valid.
                                lock (_themeRebuildCallbacksLock)
                                {
                                    for (int ci = _themeRebuildCallbacks.Count - 1; ci >= 0; ci--)
                                    {
                                        if (_themeRebuildCallbacks[ci].Gen == gen)
                                            _themeRebuildCallbacks.RemoveAt(ci);
                                    }
                                }
                                RebuildBlurCache(onComplete);
                            }
                            else if (layoutAttempts >= 40)
                            {
                                layoutTimer.Stop();
                                layoutTimer.Tick -= layoutTick;
                                CompleteThemeRebuildCallback(gen, false);
                            }
                        };
                        layoutTimer.Tick += layoutTick;
                        layoutTimer.Start();
                        return;
                    }
                    try
                    {

                        var dpi = VisualTreeHelper.GetDpi(this);
                        double dpiScaleX = dpi.DpiScaleX;
                        double dpiScaleY = dpi.DpiScaleY;
                        if (dpiScaleX <= 0 || double.IsNaN(dpiScaleX)) dpiScaleX = 1.0;
                        if (dpiScaleY <= 0 || double.IsNaN(dpiScaleY)) dpiScaleY = 1.0;

                        // Render at full display resolution (physical pixels, capped for memory).
                        const int maxRenderPx = 2560;
                        int pxW = (int)(dw * dpiScaleX);
                        int pxH = (int)(dh * dpiScaleY);
                        double scale = 1.0;
                        if (pxW > maxRenderPx || pxH > maxRenderPx)
                        {
                            scale = Math.Min((double)maxRenderPx / pxW, (double)maxRenderPx / pxH);
                            pxW = Math.Max((int)(pxW * scale), 160);
                            pxH = Math.Max((int)(pxH * scale), 160);
                        }
                        else
                        {
                            pxW = Math.Max(pxW, 160);
                            pxH = Math.Max(pxH, 160);
                        }

                        double renderDpiX = 96.0 * dpiScaleX;
                        double renderDpiY = 96.0 * dpiScaleY;

                        double capScale = (dw * dpiScaleX > 0) ? (double)pxW / (dw * dpiScaleX) : 1.0;
                        if (capScale > 1.0) capScale = 1.0;
                        double blurRadiusEffective = blurRadius * capScale;

                        string preparedKey = (path ?? "") + "|" + blurRadius.ToString("0.###") + "|" + pxW + "x" + pxH + "|" + dpiScaleX.ToString("0.###") + "x" + dpiScaleY.ToString("0.###");
                        string blurKey = preparedKey + "|v" + WallpaperBlurEngine.AlgorithmVersion;
                        if (BlurResultCache.TryGet(blurKey, out var cachedBlur2) && cachedBlur2 != null)
                        {
                            if (targetItem != null) targetItem.LoadProgress = 85;
                            SetWallpaperSources(cachedBlur2, finalDecoded, finalLuminance);
                            if (targetItem != null)
                            {
                                targetItem.LoadProgress = 100;
                                targetItem.IsLoading = false;
                            }
                            LogHelper.LogInfo($"[Wallpaper] rebuild ok: kind={finalKind} blur cached {pxW}x{pxH} appliedMs={ElapsedMs(t0):0}");
                            CompleteThemeRebuildCallback(gen, true);
                            return;
                        }
                        if (TryGetPreparedBlur(preparedKey, out var cachedBlur) && cachedBlur != null)
                        {
                            if (targetItem != null) targetItem.LoadProgress = 85;
                            SetWallpaperSources(cachedBlur, finalDecoded, finalLuminance);
                            if (targetItem != null)
                            {
                                targetItem.LoadProgress = 100;
                                targetItem.IsLoading = false;
                            }
                            LogHelper.LogInfo($"[Wallpaper] rebuild ok: kind={finalKind} blur cached {pxW}x{pxH} appliedMs={ElapsedMs(t0):0}");
                            CompleteThemeRebuildCallback(gen, true);
                            return;
                        }
                        if (targetItem != null) targetItem.LoadProgress = 70;
                        var worker = new System.Threading.Thread(() =>
                        {
                            BitmapSource? result = null;
                            try
                            {
                                long t0w = System.Diagnostics.Stopwatch.GetTimestamp();
                                int r = Math.Max(1, (int)Math.Ceiling(blurRadiusEffective));
                                int padW = pxW + 2 * r;
                                int padH = pxH + 2 * r;
                                double padWidthDip = padW * 96.0 / renderDpiX;
                                double padHeightDip = padH * 96.0 / renderDpiY;
                                LogHelper.LogInfo($"[WallpaperPerf] radius={blurRadiusEffective:0.##} pad={padW}x{padH} r={r}");

                                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                                var baseRtb = new RenderTargetBitmap(padW, padH, renderDpiX, renderDpiY, PixelFormats.Pbgra32);
                                var v = new DrawingVisual();
                                using (var ctx = v.RenderOpen())
                                {
                                    var ib = new ImageBrush(finalDecoded) { Stretch = Stretch.UniformToFill };
                                    ctx.DrawRectangle(ib, null, new Rect(0, 0, padWidthDip, padHeightDip));
                                }
                                baseRtb.Render(v);
                                baseRtb.Freeze();
                                long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                                LogHelper.LogInfo($"[WallpaperPerf] BaseRender={(t2-t1)*1000.0/System.Diagnostics.Stopwatch.Frequency:0.0}ms");

                                long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                                var blurredImg = new System.Windows.Controls.Image
                                {
                                    Source = baseRtb,
                                    Stretch = Stretch.Fill,
                                    Width = padWidthDip,
                                    Height = padHeightDip,
                                    Effect = new BlurEffect { Radius = blurRadiusEffective, RenderingBias = RenderingBias.Quality }
                                };
                                blurredImg.Measure(new Size(padWidthDip, padHeightDip));
                                blurredImg.Arrange(new Rect(0, 0, padWidthDip, padHeightDip));

                                var padBlurred = new RenderTargetBitmap(padW, padH, renderDpiX, renderDpiY, PixelFormats.Pbgra32);
                                padBlurred.Render(blurredImg);
                                padBlurred.Freeze();
                                long t4 = System.Diagnostics.Stopwatch.GetTimestamp();
                                LogHelper.LogInfo($"[WallpaperPerf] BlurEffect+Render={(t4-t3)*1000.0/System.Diagnostics.Stopwatch.Frequency:0.0}ms");

                                long t5 = System.Diagnostics.Stopwatch.GetTimestamp();
                                var crop = new CroppedBitmap(padBlurred, new Int32Rect(r, r, pxW, pxH));
                                crop.Freeze();
                                result = crop;
                                long t6 = System.Diagnostics.Stopwatch.GetTimestamp();
                                LogHelper.LogInfo($"[WallpaperPerf] Crop+Freeze={(t6-t5)*1000.0/System.Diagnostics.Stopwatch.Frequency:0.0}ms");
                                StorePreparedBlur(preparedKey, result);
                                LogHelper.LogInfo($"[WallpaperPerf] TotalWorker={(t6-t0w)*1000.0/System.Diagnostics.Stopwatch.Frequency:0.0}ms");
                            }
                            catch (Exception blurEx)
                            {
                                LogHelper.LogError("[Wallpaper] rebuild: blur stage failed, showing original", blurEx);
                                // result remains null; unified worker result path handles fallback + failure.
                            }

                            System.Windows.Threading.DispatcherOperation? workerResultOp = null;
                            try
                            {
                                workerResultOp = Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (gen != _bgGen)
                                {
                                    // Stale worker result: do not apply, do not change newer result.
                                    return;
                                }
                                if (result != null)
                                {
                                    if (targetItem != null) targetItem.LoadProgress = 90;
                                    SetWallpaperSources(result, finalDecoded, finalLuminance);
                                    if (targetItem != null)
                                    {
                                        targetItem.LoadProgress = 100;
                                        targetItem.IsLoading = false;
                                    }
                                    LogHelper.LogInfo($"[Wallpaper] rebuild ok: kind={finalKind} blur {pxW}x{pxH} dpi={dpiScaleX:0.##} radius={blurRadiusEffective:0.##} appliedMs={ElapsedMs(t0):0}");
                                    CompleteThemeRebuildCallback(gen, true);
                                }
                                else
                                {
                                    if (targetItem != null) targetItem.LoadProgress = 90;
                                    SetWallpaperSources(finalDecoded, finalDecoded, finalLuminance);
                                    if (targetItem != null)
                                    {
                                        targetItem.LoadProgress = 100;
                                        targetItem.IsLoading = false;
                                    }
                                    // Blur failed: fallback shown, but report failure.
                                    CompleteThemeRebuildCallback(gen, false);
                                }
                            }));
                            }
                            catch
                            {
                                CompleteThemeRebuildCallback(gen, false);
                            }
                            if (workerResultOp != null)
                                MonitorDispatcherOperation(workerResultOp, gen);
                        });
                        worker.SetApartmentState(System.Threading.ApartmentState.STA);
                        worker.Start();
                    }
                    catch (Exception blurEx)
                    {
                        LogHelper.LogError("[Wallpaper] rebuild: blur stage failed, showing original", blurEx);
                        System.Windows.Threading.DispatcherOperation? blurExOp = null;
                        try
                        {
                            blurExOp = Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (gen != _bgGen) return;
                            SetWallpaperSources(finalDecoded, finalDecoded, finalLuminance);
                            if (targetItem != null)
                            {
                                targetItem.HasLoadError = true;
                                targetItem.IsLoading = false;
                            }
                            CompleteThemeRebuildCallback(gen, false);
                        }));
                        }
                        catch
                        {
                            CompleteThemeRebuildCallback(gen, false);
                        }
                        if (blurExOp != null)
                            MonitorDispatcherOperation(blurExOp, gen);
                    }
                }));
                }
                catch
                {
                    CompleteThemeRebuildCallback(gen, false);
                }
                if (finalDecodeOp != null)
                    MonitorDispatcherOperation(finalDecodeOp, gen);
            });
        }
        catch (Exception ex)
        {
            LogHelper.LogError("[Wallpaper] rebuild failed", ex);
            ApplySolidWallpaperFallback();
            if (targetItem != null)
            {
                targetItem.HasLoadError = true;
                targetItem.IsLoading = false;
            }
            CompleteThemeRebuildCallback(gen, false);
        }

    }
    // Decode cache is now shared & memory-budgeted (see WallpaperDecodeCache).
    private static bool TryGetCachedWallpaper(string key, out BitmapImage? image)
        => MusicPlayer.Utilities.WallpaperDecodeCache.TryGet(key, out image);

    private static void StoreCachedWallpaper(string key, BitmapImage image)
        => MusicPlayer.Utilities.WallpaperDecodeCache.Store(key, image);

    // Prepared blur cache: avoids re-running the expensive RenderTargetBitmap blur
    // pass for an identical source/size/DPI/blur combination.
    private sealed class PreparedBlurEntry { public BitmapSource Image = null!; public long Ticks; }
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, PreparedBlurEntry> _preparedBlurCache
        = new(System.StringComparer.OrdinalIgnoreCase);
    private static readonly object _preparedBlurGate = new();
    private const int PreparedBlurMaxEntries = 6;

    private static bool TryGetPreparedBlur(string key, out BitmapSource? image)
    {
        image = null;
        lock (_preparedBlurGate)
        {
            if (_preparedBlurCache.TryGetValue(key, out var e) && e.Image != null)
            {
                e.Ticks = System.Diagnostics.Stopwatch.GetTimestamp();
                image = e.Image;
                return true;
            }
        }
        return false;
    }

    private static void StorePreparedBlur(string key, BitmapSource image)
    {
        if (image == null) return;
        lock (_preparedBlurGate)
        {
            _preparedBlurCache[key] = new PreparedBlurEntry { Image = image, Ticks = System.Diagnostics.Stopwatch.GetTimestamp() };
            while (_preparedBlurCache.Count > PreparedBlurMaxEntries)
            {
                string? oldest = null; long oldestTicks = long.MaxValue;
                foreach (var kv in _preparedBlurCache)
                {
                    if (kv.Value.Ticks < oldestTicks) { oldestTicks = kv.Value.Ticks; oldest = kv.Key; }
                }
                if (oldest == null) break;
                _preparedBlurCache.TryRemove(oldest, out _);
            }
        }
    }

    private BitmapImage? TryDecodeWallpaper(string uri, int maxWidth, string kindForLog)
    {
        long d0 = System.Diagnostics.Stopwatch.GetTimestamp();
        System.IO.Stream? stream = null;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bi.DecodePixelWidth = maxWidth;
            if (uri.StartsWith("pack:", StringComparison.OrdinalIgnoreCase))
            {
                stream = MusicPlayer.Utilities.PackResourceLoader.GetStream(uri);
                if (stream != null)
                {
                    bi.StreamSource = stream;
                }
                else
                {
                    bi.UriSource = new Uri(uri, UriKind.Absolute);
                }
            }
            else
            {
                bi.UriSource = new Uri(uri, UriKind.Absolute);
            }
            bi.EndInit();
            bi.Freeze();
            if (bi.PixelWidth <= 0 || bi.PixelHeight <= 0)
            {
                LogHelper.LogInfo($"[Wallpaper] decode: zero-size image ({kindForLog})");
                return null;
            }
            LogHelper.LogInfo($"[Wallpaper] decode ok: ({kindForLog}) {bi.PixelWidth}x{bi.PixelHeight} decodeMs={ElapsedMs(d0):0}");
            return bi;
        }
        catch (Exception ex)
        {
            LogHelper.LogError($"[Wallpaper] decode failed ({kindForLog}) afterMs={ElapsedMs(d0):0}", ex);
            return null;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    // Display-sized decode target: actual background area clamped to screen size.
    // Decoding beyond display size is invisible once stretched (UniformToFill downscales on GPU anyway);
    // matching screen width saves up to 85% GPU texture bandwidth and avoids frame drops during scrolling.
    private int ComputeWallpaperDecodeWidth()
    {
        return MusicPlayer.Utilities.WallpaperDecodeCache.GetDisplayDecodeWidth();
    }

    // Last-resort background: a tiny cached bitmap stretched to a solid theme
    // color. Cannot fail to display (no decode, no file, no GPU-heavy work).
    private void ApplySolidWallpaperFallback()
    {
        try
        {
            if (_solidWallpaperFallback == null)
            {
                const int s = 2;
                var rt = new RenderTargetBitmap(s, s, 96, 96, PixelFormats.Pbgra32);
                var dv = new DrawingVisual();
                using (var ctx = dv.RenderOpen())
                    ctx.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x1B, 0x2A, 0x3A)), null, new Rect(0, 0, s, s));
                rt.Render(dv);
                rt.Freeze();
                _solidWallpaperFallback = rt;
            }
            SetWallpaperSources(_solidWallpaperFallback, _solidWallpaperFallback);
            LogHelper.LogInfo("[Wallpaper] rebuild: solid fallback applied");
        }
        catch (Exception ex)
        {
            LogHelper.LogError("[Wallpaper] solid fallback failed", ex);
        }
    }

    private static string DescribeWallpaperPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "(empty)";
        if (path.StartsWith("pack:", StringComparison.OrdinalIgnoreCase)) return path;
        try { return "file:" + System.IO.Path.GetFileName(path); }
        catch { return "file:(unprintable)"; }
    }

    private static double ElapsedMs(long t0) =>
        (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;


    private void OnQueueCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        QueueRefreshRequested();
    }

    private bool _queueRefreshPending;
    // Coalesces the queue-highlight refresh so bursts of CollectionChanged /
    // IsPlaying events collapse into a single pass per dispatcher cycle.
    private void QueueRefreshRequested()
    {
        if (_queueRefreshPending) return;
        _queueRefreshPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _queueRefreshPending = false;
            RefreshQueueHighlight();
        });
    }

    // â”€â”€ Frame-pacing loop â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    // Drives the marquee (mini + full player), the lyrics scroll glide and the
    // queue auto-scroll from a single vsync-aligned CompositionTarget.Rendering
    // callback. All motion is a function of elapsed time, not timer ticks, so
    // speed is identical at any refresh rate.
    private void EnsurePerfRenderActive()
    {
        if (_perfRenderHandler != null) return;
        _lastPerfTicks = Stopwatch.GetTimestamp();
        _perfRenderHandler = OnAnimationRenderingFrame;
        System.Windows.Media.CompositionTarget.Rendering += _perfRenderHandler;
    }

    private void StopPerfRender()
    {
        if (_perfRenderHandler != null)
        {
            System.Windows.Media.CompositionTarget.Rendering -= _perfRenderHandler;
            _perfRenderHandler = null;
        }
        if (_perfSampleCount > 0)
        {
            double avgMs = _perfSampleTotalMs / _perfSampleCount;
            double avgFps = 1000.0 / avgMs;
            LogHelper.LogInfo($"PERF anim-loop ended: frames = {_perfSampleCount}, avgFrameMs = {avgMs:0.00}, avgFps = {avgFps:0.0}, maxFrameMs = {_perfSampleMaxMs:0.00}");
            _perfSampleCount = 0;
            _perfSampleTotalMs = 0;
            _perfSampleMaxMs = 0;
        }
    }

    private void OnAnimationRenderingFrame(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dtMs = (now - _lastPerfTicks) / _perfTicksPerMs;
        _lastPerfTicks = now;
        if (dtMs > 100.0) dtMs = 100.0; // clamp after long stalls (alt-tab, sleep)

        _perfSampleCount++;
        _perfSampleTotalMs += dtMs;
        if (_perfSampleMaxMs < dtMs) _perfSampleMaxMs = dtMs;

        bool anyActive = false;

        if (_miniMarqueeActive)
        {
            anyActive = true;
            if (!AdvanceMarquee(dtMs, MiniTitleTransform, ref _marqueeOffset, _marqueeSingleTextWidth,
                    ref _marqueePauseRemainingMs))
            {
                _miniMarqueeActive = false;
            }
        }

        if (_fpMarqueeActive)
        {
            anyActive = true;
            if (!AdvanceMarquee(dtMs, FpTitleTransform, ref _fpMarqueeOffset, _fpMarqueeSingleTextWidth,
                    ref _fpMarqueePauseRemainingMs))
            {
                _fpMarqueeActive = false;
            }
        }

        if (_lyricsScrollActive)
        {
            anyActive = true;
            if (!AdvanceLyricsScroll()) _lyricsScrollActive = false;
        }

        if (_queueAutoScrollActive)
        {
            anyActive = true;
            AdvanceQueueAutoScroll(dtMs);
        }

        if (!anyActive) StopPerfRender();
    }

    private long _perfSampleCount;
    private double _perfSampleTotalMs;
    private double _perfSampleMaxMs;

    // Returns true while the marquee should keep running.
    // Scrolls the text ONCE from right to left, then stops and resets to position 0.
    // This keeps CompositionTarget.Rendering active only during the scroll, not forever.
    private static bool AdvanceMarquee(double dtMs, TranslateTransform? transform,
        ref double offset, double singleTextWidth, ref double pauseRemainingMs)
    {
        if (transform == null) return false;

        if (pauseRemainingMs > 0)
        {
            pauseRemainingMs -= dtMs;
            return true;
        }

        offset -= MarqueeSpeed * (dtMs / 1000.0);
        double loopPoint = -(singleTextWidth + 60);
        if (offset <= loopPoint)
        {
            // One full scroll complete â€” reset and stop.
            offset = 0;
            transform.X = 0;
            return false;
        }

        transform.X = offset;
        return true;
    }

    private const double MarqueePauseMs = 2000; // PauseTicks(125) @16ms

    // Custom caption buttons wired to SystemCommands (WindowChrome provides the
    // drag band; the buttons are IsHitTestVisibleInChrome).
    private void CaptionMinimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void CaptionMaximizeRestore_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CaptionClose_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);



    private void RootBorder_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateNativeCaptionButtonCutout();
        MarkGlassBackdropDirty();
        UpdateGlassSurfaceBrushes();
    }

    private void UpdateNativeCaptionButtonCutout()
    {
        if (RootBorder == null) return;
        RootBorder.Clip = null;
        if (WallpaperBackdropGrid != null) WallpaperBackdropGrid.Clip = null;
        if (HeaderGlassLayer != null) HeaderGlassLayer.Clip = null;
    }

    private void TryCompleteStartupPresentation()
    {
        if (_startupPresentationCompleted) return;
        if (LoadingOverlay == null) return;

        var vm = ViewModel;
        bool servicesReady = vm != null && !vm.IsInitializing;
        bool wallpaperReady = _initialWallpaperReady;

        if (!servicesReady || !wallpaperReady) return;

        _startupPresentationCompleted = true;

        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(250)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        fade.Completed += (_, _) =>
        {
            LoadingOverlay.Visibility = Visibility.Collapsed;
            // Stop the perpetual pulsing-dot storyboards.
            LoadingDot1.BeginAnimation(OpacityProperty, null);
            LoadingDot2.BeginAnimation(OpacityProperty, null);
            LoadingDot3.BeginAnimation(OpacityProperty, null);
        };
        LoadingOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private void RootBorder_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isInSizeMove || _sidebarAnimInProgress) return;
        UpdateNativeCaptionButtonCutout();
        MarkGlassBackdropDirty();
        UpdateGlassSurfaceBrushes();
        UpdateHeroOverlayClip();
        CloseActionFlyout();
        CloseSpeedPitchPopupImmediate();
        if (AddToPlaylistPopup.IsOpen || _isClosingPlaylistPopup)
            CancelPlaylistPopupCloseAnimation();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        try
        {
            int darkMode = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
        }
        catch { }

        // Remove the DWM-drawn border color (Windows 11+) so no white halo
        // appears around the transparent window, especially on dark wallpapers.
        // DWMWA_COLOR_NONE (0xFFFFFFFE) makes the border fully transparent while
        // preserving the system drop shadow.
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            try
            {
                int borderColor = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColor, sizeof(int));
            }
            catch { }
        }

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);

        // Services may not be ready yet (DI builds in background). Initialize them after DataContext is set.
        if (App.ServiceProvider != null)
            InitializeServices(hwnd);

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            StartMiniTitleMarquee();
            StartFpTitleMarquee();
            UpdateSidebarSelectionIndicator(animate: false);
        });


        // Auto-start scroll diagnostics for perf testing
        SmoothScrollHelper.AutoStartIfPerfTest();

        // Optional self-measured Full Player transition probe (frame pacing).
        // Only runs when MUSICPLAYER_PERFTEST=1 â€” no effect on normal use.
        try
        {
            if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST") == "1")
            {
                if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_NAV_SCENARIOS") == "1")
                {
                    var navTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    navTimer.Tick += async (_, _) =>
                    {
                        navTimer.Stop();
                        try { await RunNavigationScenarioCampaignAsync(); }
                        catch (Exception ex) { LogHelper.LogError("NAV-CAMPAIGN", ex); }
                    };
                    navTimer.Start();
                }
                else if (Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_ALLSONGS") == "1")
                {
                    var allSongsTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    allSongsTimer.Tick += async (_, _) =>
                    {
                        allSongsTimer.Stop();
                        try { await RunAllSongsCampaignAsync(); }
                        catch (Exception ex) { LogHelper.LogError("ALLSONGS-CAMPAIGN", ex); }
                    };
                    allSongsTimer.Start();
                }
                else if (MusicPlayer.Diagnostics.ScrollDiagHarness.IsAutoRun)
                {
                    var diagTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
                    diagTimer.Tick += async (_, _) =>
                    {
                        diagTimer.Stop();
                        try { await RunScrollDiagCampaignAsync(); }
                        catch (Exception ex) { LogHelper.LogError("DIAG-CAMPAIGN", ex); }
                    };
                    diagTimer.Start();
                }

                var probeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
                probeTimer.Tick += (_, _) => { probeTimer.Stop(); RunFullPlayerTransitionProbe(); };
                probeTimer.Start();

                // Periodic scroll diagnostics dump every 3 seconds
                var scrollDiagTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                scrollDiagTimer.Tick += (_, _) =>
                {
                    string diag = SmoothScrollHelper.DumpDiagnostics();
                    long gc0 = System.GC.CollectionCount(0);
                    long mem = System.GC.GetTotalMemory(false) / 1024;
                    diag += $" GC0={gc0} memKB={mem}";
                    LogHelper.LogInfo(diag);
                    System.Diagnostics.Debug.WriteLine(diag);
                };
                scrollDiagTimer.Start();
            }
        }
        catch { }

        // Set default artist image for ArtistImageConverter (grey circle with person icon)
        _defaultArtistImage = CreateDefaultArtistImage();
        Converters.ArtistImageConverter.DefaultArtistImage = _defaultArtistImage;
    }

    private void CacheStaticBackgroundLayers()
    {
        try
        {
            if (WallpaperBackdropGrid != null)
            {
                // Never BitmapCache a full-window wallpaper: the cached surface
                // can retain the pre-maximize frame. LowQuality keeps resampling cheap.
                WallpaperBackdropGrid.CacheMode = null;
                System.Windows.Media.RenderOptions.SetCachingHint(WallpaperBackdropGrid, System.Windows.Media.CachingHint.Unspecified);
                System.Windows.Media.RenderOptions.SetBitmapScalingMode(WallpaperBackdropGrid, System.Windows.Media.BitmapScalingMode.LowQuality);
            }
        }
        catch { }

        try
        {
            if (SmallAlbumArtBorder != null)
                SmallAlbumArtBorder.CacheMode = new System.Windows.Media.BitmapCache();
        }
        catch { }
    }

    internal void LoadContent()
    {
        ContentGrid.Visibility = Visibility.Visible;
    }

    internal void InitializeServices(nint hwnd)
    {
        if (_servicesInitialized) return;
        _servicesInitialized = true;

        _winIntegration = App.ServiceProvider?.GetRequiredService<WindowsIntegrationService>();
        if (_winIntegration != null)
        {
            _winIntegration.SetWindowHandle(hwnd);
            _winIntegration.SetTimelineProvider(() => ViewModel == null ? null : ((TimeSpan, TimeSpan)?)(ViewModel.Position, ViewModel.Duration));
            _winIntegration.PlayPauseRequested += () => ViewModel?.PlayPauseCommand.Execute(null);
            _winIntegration.NextRequested += () => ViewModel?.NextCommand.Execute(null);
            _winIntegration.PreviousRequested += () => ViewModel?.PreviousCommand.Execute(null);
        }

        _trayService = App.ServiceProvider?.GetRequiredService<SystemTrayService>();
        if (_trayService != null)
        {
            _trayService.Initialize(hwnd);
            _trayService.PlayPauseRequested += () => ViewModel?.PlayPauseCommand.Execute(null);
            _trayService.NextRequested += () => ViewModel?.NextCommand.Execute(null);
            _trayService.PreviousRequested += () => ViewModel?.PreviousCommand.Execute(null);
            _trayService.OpenRequested += () => Dispatcher.BeginInvoke((Action)(() => { Show(); WindowState = WindowState.Normal; Activate(); }));
            _trayService.ExitRequested += () => Dispatcher.BeginInvoke((Action)(() => { Application.Current.Shutdown(); }));
        }

        if (ViewModel != null)
            ViewModel.PropertyChanged += OnViewModelTrackChanged;

        RestoreWindowState();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        // NOTE: WM_APPCOMMAND (media keys F9/F10/F11) is intentionally NOT
        // consumed here. If we mark it handled, Windows' own media-key monitor
        // never sees the press and suppresses its native media overlay card.
        // Letting it reach the shell shows the native overlay; playback then
        // responds globally through our SMTC session (ButtonPressed).
        if (msg == WM_HOTKEY)
        {
            handled = true;
            _winIntegration?.HandleHotKey(wParam.ToInt32());
        }
        else if (msg == WM_TRAYICON)
        {
            handled = true;
            _trayService?.HandleCallbackMessage(lParam.ToInt32());
        }
        else if (msg == WM_DEVICECHANGE && wParam == DBT_DEVNODES_CHANGED)
        {
            HandleDeviceChange();
        }
        else if (msg == WM_GETMINMAXINFO)
        {
            WmGetMinMaxInfo(hwnd, lParam);
            handled = true;
        }
        else if (msg == WM_NCHITTEST)
        {
            int screenX = unchecked((short)(long)lParam);
            int screenY = unchecked((short)((long)lParam >> 16));

            if (SidebarBackButton != null && SidebarBackButton.IsVisible)
            {
                try
                {
                    var btnTopLeft = SidebarBackButton.PointToScreen(new Point(0, 0));
                    var btnBottomRight = SidebarBackButton.PointToScreen(new Point(SidebarBackButton.ActualWidth, SidebarBackButton.ActualHeight));
                    
                    if (screenX >= (btnTopLeft.X - 4) && screenX <= (btnBottomRight.X + 4) &&
                        screenY >= (btnTopLeft.Y - 4) && screenY <= (btnBottomRight.Y + 4))
                    {
                        handled = true;
                        return new IntPtr(HTCLIENT);
                    }
                }
                catch { }
            }
        }
        else if (msg == WM_ENTERSIZEMOVE)
        {
            // Suppress per-frame header syncing and glass rebuilds for the whole
            // modal resize loop; real work runs once in OnExitSizeMove.
            _isInSizeMove = true;
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            _isInSizeMove = false;
            OnExitSizeMove();
        }
        return IntPtr.Zero;
    }

    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_NCHITTEST = 0x0084;




    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;

    /// <summary>
    /// No freeze tricks and no Win32 flags. Only BackgroundGradientOverlay keeps
    /// a permanent BitmapCache; all heavy work is deferred to WM_EXITSIZEMOVE.
    /// </summary>
    private void OnExitSizeMove()
    {
        // The glass backdrop is a pre-rendered, frozen bitmap: rebuilding it is
        // scheduled once here (after the modal resize loop ends), never per frame.
        _glassDirty = false;
        RebuildGlassBackdropCache();
        _resizeMarqueeTimer.Stop();
        _resizeMarqueeTimer.Start();
        // One full invalidation at the end of the drag guarantees a clean final
        // frame even when WPF's dirty-rectangle unions missed a region.
        RootBorder?.InvalidateVisual();
    }
    private const int HTCLIENT = 1;
    private const int MinimumWindowWidthDip = 1116;
    private const int MinimumWindowHeightDip = 650;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int x; public int y; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public uint cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(nint hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);




        private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
        private const int DWMWA_BORDER_COLOR = 34;
        private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO lpmi);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(nint hwnd);

    private void WmGetMinMaxInfo(nint hwnd, nint lParam)
        {
            // This message fires on EVERY resize step. Keep the work minimal and
            // never log here - console/file I/O on the UI thread was measurable.
            try
            {
                var mmi = System.Runtime.InteropServices.Marshal.PtrToStructure<MINMAXINFO>(lParam);
                var dpi = GetDpiForWindow(hwnd);
                if (dpi == 0) dpi = 96;
                mmi.ptMinTrackSize.x = (int)Math.Ceiling(MinimumWindowWidthDip * dpi / 96.0);
                mmi.ptMinTrackSize.y = (int)Math.Ceiling(MinimumWindowHeightDip * dpi / 96.0);

                nint monitor = MonitorFromWindow(hwnd, 2);
                if (monitor != nint.Zero)
                {
                    var mi = new MONITORINFO();
                    mi.cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(MONITORINFO));
                    if (GetMonitorInfo(monitor, ref mi))
                    {
                        var work = mi.rcWork;
                        var mon = mi.rcMonitor;
                        mmi.ptMaxPosition.x = work.Left - mon.Left;
                        mmi.ptMaxPosition.y = work.Top - mon.Top;
                        mmi.ptMaxSize.x = work.Right - work.Left;
                        mmi.ptMaxSize.y = work.Bottom - work.Top;
                    }
                }
                System.Runtime.InteropServices.Marshal.StructureToPtr(mmi, lParam, true);
            }
            catch { }
        }

    private void HandleDeviceChange()
    {
        Dispatcher.BeginInvoke((Action)(() =>
        {
            if (ViewModel == null) return;
            var engine = App.ServiceProvider?.GetRequiredService<Audio.AudioEngine>();
            if (engine == null) return;

            bool wasPlaying = engine.IsPlaying;
            var devices = Audio.AudioEngine.GetOutputDevices();
            if (devices.Count == 0) return;

            bool currentDeviceAvailable = devices.Any(d => d.Id == engine.DeviceNumber);
            if (!currentDeviceAvailable && engine.DeviceNumber >= 0)
            {
                engine.DeviceNumber = devices[0].Id;
            }
        }));
    }

    private bool _windowStateApplied;

    private void RestoreWindowState()
    {
        if (_windowStateApplied) return;
        MainViewModel? viewModel = ViewModel;
        if (viewModel == null) return;
        ApplyPersistedWindowState(
            viewModel.GetWindowSetting("WindowWidth", 1280.0),
            viewModel.GetWindowSetting("WindowHeight", 720.0),
            viewModel.GetWindowSetting("WindowX", double.NaN),
            viewModel.GetWindowSetting("WindowY", double.NaN),
            viewModel.GetWindowSettingBool("WindowMaximized", false));
    }

    internal void ApplyPersistedWindowState(double width, double height, double x, double y, bool maximized)
    {
        _windowStateApplied = true;
        try
        {
            if (width >= MinWidth) Width = width;
            if (height >= MinHeight) Height = height;
            if (!double.IsNaN(x) && !double.IsNaN(y))
            {
                double virtualScreenLeft = SystemParameters.VirtualScreenLeft;
                double virtualScreenTop = SystemParameters.VirtualScreenTop;
                double virtualScreenWidth = SystemParameters.VirtualScreenWidth;
                double virtualScreenHeight = SystemParameters.VirtualScreenHeight;
                if (x >= virtualScreenLeft && x + 200.0 <= virtualScreenLeft + virtualScreenWidth &&
                    y >= virtualScreenTop && y + 100.0 <= virtualScreenTop + virtualScreenHeight)
                {
                    Left = x;
                    Top = y;
                    WindowStartupLocation = WindowStartupLocation.Manual;
                }
            }
            if (maximized) WindowState = WindowState.Maximized;
        }
        catch { }
    }

    private bool _isClosing;
    private bool _allowFinalClose;

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowFinalClose) return; // final close: do not cancel
        if (_isClosing) { e.Cancel = true; return; } // reentrant: ignore
        _isClosing = true;
        e.Cancel = true;
        try
        {
            try { CancelQueueDrag("WindowClosing"); } catch { }
            try { _trayService?.RemoveIcon(); } catch { }
            try
            {
                if (ViewModel != null)
                {
                    Task<MusicPlayer.ViewModels.ApplicationShutdownResult> shutdown = ViewModel.ShutdownAsync();
                    Task finished = await Task.WhenAny(shutdown, Task.Delay(TimeSpan.FromSeconds(25)));
                    if (finished != shutdown)
                    {
                        LogHelper.LogError("MainWindow: shutdown did not finish within the window fallback deadline", new TimeoutException());
                    }
                    else
                    {
                        MusicPlayer.ViewModels.ApplicationShutdownResult result = await shutdown;
                        if (!result.CanDisposeServiceProvider)
                        {
                            LogHelper.LogError(
                                "MainWindow: shutdown incomplete; ServiceProvider retained.",
                                new InvalidOperationException($"Pending={string.Join(",", result.PendingOperations)}; Retained={string.Join(",", result.RetainedResources)}"));
                        }
                    }
                }
            }
            catch { }
            try { SaveWindowState(); } catch { }
        }
        finally
        {
            _allowFinalClose = true;
            try { Close(); } catch { }
        }

        // Shutdown is handled by App.OnExit (single owner for service disposal).
        // No forced kill: previously a 3s watchdog called Environment.Exit(0)
        // which could truncate in-flight DB/audio disposal. Disposal is now
        // bounded (AudioEngine.Dispose joins its worker with a 3s timeout).
    }

    private void SaveWindowState()
    {
        MainViewModel? viewModel = ViewModel;
        if (viewModel == null) return;
        try
        {
            bool isMaximized = WindowState == WindowState.Maximized;
            viewModel.SetWindowSetting("WindowMaximized", isMaximized);
            if (!isMaximized)
            {
                viewModel.SetWindowSetting("WindowWidth", ActualWidth);
                viewModel.SetWindowSetting("WindowHeight", ActualHeight);
                viewModel.SetWindowSetting("WindowX", Left);
                viewModel.SetWindowSetting("WindowY", Top);
            }
        }
        catch { }
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.SearchQuery = string.Empty;
            ViewModel.SearchResults.Clear();
        }
    }

    private void SearchBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        AnimateCloseZoom();
    }

    private void AllSongsCard_Click(object sender, RoutedEventArgs e) => ViewModel?.NavigateCommand.Execute("songs");
    private void AllSongsCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("songs");
    private void FoldersCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("folders");
    private void FavoritesCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("favorites");
    private void AlbumsCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("albums");
    private void ArtistsCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("artists");
    private void GenresCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("genres");
    private void RecentPlayCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("recent");
    private void RecentAddCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("recent_add");
    private void MostPlayCard_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("most_played");

    private void AllSongsTabStrip_SelectionChanged(object? sender, EventArgs e)
    {
        int index = AllSongsTabStrip.SelectedIndex;
        if (index >= 0 && index < AllSongTabNames.Length)
            SwitchTab(AllSongTabNames[index]);
    }

    private void ThemeCategoryTabStrip_SelectionChanged(object? sender, EventArgs e)
    {
        int index = ThemeCategoryTabStrip.SelectedIndex;
        var categories = ViewModel?.WallpaperCategories;
        if (categories != null && index >= 0 && index < categories.Count)
        {
            ViewModel?.SelectWallpaperCategoryCommand.Execute(categories[index]);
        }
    }

    private void ArtistDetailTabStrip_SelectionChanged(object? sender, EventArgs e)
    {
        int newIndex = ArtistDetailTabStrip.SelectedIndex;
        string tab = newIndex == 1 ? "albums" : "tracks";
        RestoreDetailTrackLists();
        if (newIndex == 0) QueueDetailTrackListRealization(ArtistDetailList);

        if (ViewModel == null)
            return;
        if (tab == ViewModel.ArtistDetailActiveTab)
            return;

        ArtistDetailTabStrip.TargetContent = ArtistDetailContentHost;
        // Binding-driven Visibility only; local WPF values would override triggers.
        ViewModel.ArtistDetailActiveTab = tab;
    }

    private static readonly string[] AllSongTabNames = { "songs", "artists", "albums", "genres", "folders" };

    private void SynchronizeHeaderTabs(MainViewModel viewModel)
    {
        int index = Array.IndexOf(AllSongTabNames, viewModel.CurrentTab);
        if (index < 0)
            index = 0;
        AllSongsTabStrip.SelectedIndex = index;
        _previousTabIndex = index;

        var themeTabLabels = viewModel.WallpaperCategories
            .Select(category => category.ToUpperInvariant())
            .ToArray();
        if (!ThemeCategoryTabStrip.Tabs.SequenceEqual(themeTabLabels, StringComparer.Ordinal))
            ThemeCategoryTabStrip.Tabs = themeTabLabels;

        int categoryIndex = -1;
        for (int i = 0; i < viewModel.WallpaperCategories.Count; i++)
        {
            if (string.Equals(viewModel.WallpaperCategories[i], viewModel.SelectedWallpaperCategory, StringComparison.Ordinal))
            {
                categoryIndex = i;
                break;
            }
        }
        ThemeCategoryTabStrip.SelectedIndex = categoryIndex < 0 && viewModel.WallpaperCategories.Count > 0 ? 0 : categoryIndex;

        ArtistDetailTabStrip.SelectedIndex = viewModel.ArtistDetailActiveTab == "albums" ? 1 : 0;
    }

    private void OnWallpaperCategoriesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnWallpaperCategoriesChanged(sender, e)));
            return;
        }

        if (ViewModel is { } viewModel)
            SynchronizeHeaderTabs(viewModel);
    }

    private void UpdateAdaptiveHeaderLayout()
    {
        var view = ViewModel?.CurrentView;
        if (string.IsNullOrEmpty(view) || TopBarControls == null)
            return;

        bool isTabbed = view is "songs" or "theme";
        bool hasActions = view switch
        {
            "songs" or "theme" or "theme_edit" or "playlists" or "folders" or "hidden_folders" or "hidden_files" => true,
            "artist_detail" or "album_detail" or "genre_detail" or "playlist_detail" => false,
            _ => ViewModel?.IsNonTrackListSearchableView == true
        };
        double headerHeight = isTabbed ? 112 : hasActions ? 84 : 72;

        TopBarControls.Height = headerHeight;
        TopBarTitleArea.RowDefinitions[0].Height = new GridLength(isTabbed ? 52 : headerHeight);
        TopBarTitleArea.RowDefinitions[1].Height = new GridLength(isTabbed ? 60 : 0);
        TopBarActionsGrid.RowDefinitions[0].Height = new GridLength(isTabbed ? 52 : 32);
        TopBarActionsGrid.RowDefinitions[1].Height = new GridLength(isTabbed ? 60 : hasActions ? 52 : 40);
        TopBarActionHost.Margin = isTabbed
            ? new Thickness(0, 0, 24, 14)
            : new Thickness(0, 0, 24, 10);
        TopBarActionHost.Visibility = hasActions ? Visibility.Visible : Visibility.Collapsed;

        double titleFontSize = isTabbed ? 22 : hasActions ? 25 : 26;
        foreach (var textBlock in TopBarTitleStack.Children.OfType<TextBlock>())
        {
            if (!ReferenceEquals(textBlock, TopBarTrackCount))
                textBlock.FontSize = titleFontSize;
        }
        TopBarTrackCount.FontSize = 13;
    }

    private int _previousTabIndex;
    private bool _isTabSliding;
    private string? _pendingTab;
    private long _tabTransitionId;
    private long _tracksProbeSampleId;

    private Grid? GetTabContent(string tab) => tab switch
    {
        "songs" => TabContent_Songs,
        "artists" => TabContent_Artists,
        "albums" => TabContent_Albums,
        "genres" => TabContent_Genres,
        "folders" => TabContent_Folders,
        _ => TabContent_Songs
    };

    private void SwitchTab(string newTab)
    {
        var vm = ViewModel;
        if (vm == null || vm.CurrentTab == newTab || _isTabSliding)
        {
            // A click that lands mid-slide is not dropped: the latest requested
            // tab is remembered and switched to as soon as the running slide
            // finishes, so rapid tab browsing always ends on the tab the user
            // last clicked (intermediate clicks coalesce into that one slide).
            if (_isTabSliding && vm != null && vm.CurrentTab != newTab)
            {
                _pendingTab = newTab;
                if (SmoothScrollHelper.ProfilingEnabled)
                    LogHelper.LogInfo($"TAB-QUEUE requested={newTab} current={vm.CurrentTab}");
            }
            return;
        }

        long switchStarted = SmoothScrollHelper.ProfilingEnabled ? Stopwatch.GetTimestamp() : 0L;
        int artistCountBefore = newTab == "artists" ? vm.Artists.Count : -1;
        int artistVisualsBefore = newTab == "artists" ? GetItemsPanelChildCount(TabContent_Artists) : -1;
        string? songsMode = newTab == "songs" ? (IsSongsGridView ? "grid" : "list") : null;
        int trackCountBefore = newTab == "songs" ? vm.DisplayedTracks.Count : -1;

        // NOTE: LoadTabData is intentionally called AFTER the animation below,
        // not here â€” building the WrapPanel items while the slide animation runs
        // causes the animation to stutter. Data is loaded once the tab is visible.

        int newIndex = newTab switch { "songs" => 0, "artists" => 1, "albums" => 2, "genres" => 3, "folders" => 4, _ => 0 };
        int oldIndex = _previousTabIndex;
        bool movingRight = newIndex > oldIndex;

        var outgoing = GetTabContent(vm.CurrentTab);
        var incoming = GetTabContent(newTab);

        if (outgoing == null || incoming == null || TabSlideHost == null) return;

        AlbumArtUiProbe? imageProbe = newTab == "songs" && songsMode == "grid"
            ? BeginTracksImageProbe("tab-switch", songsMode)
            : null;
        bool incomingWasLoaded = incoming.IsLoaded;
        bool incomingMeasureValid = incoming.IsMeasureValid;
        bool incomingArrangeValid = incoming.IsArrangeValid;
        long transitionId = ++_tabTransitionId;
        Action? stopTracksLayoutProbe = null;
        Action<string>? finishImageProbe = null;
        Action<string>? finishPanelProbe = null;
        long tracksProbeStarted = 0L;
        long tracksProbeSampleId = 0L;

        _isTabSliding = true;
        ResetAllGridTransitionStates();
        SmoothScrollHelper.BeginTabSlide(newTab, songsMode);
        ClearColumnSelection();
        vm.CurrentTab = newTab;

        if (newTab == "artists" && SmoothScrollHelper.ProfilingEnabled)
        {
            ItemsControl? artistsItems = FindVisualChild<ItemsControl>(TabContent_Artists);
            BalancedItemsPanel? artistsPanel = artistsItems != null
                ? FindVisualChild<BalancedItemsPanel>(artistsItems)
                : null;
            string panelState = vm.Artists.Count == 0
                ? "empty"
                : artistsPanel?.Children.Count > 0 ? "warm" : "cold";
            finishPanelProbe = StartBalancedPanelProbe(artistsPanel, "artists", "artists", panelState);
        }

        foreach (var panel in new[] { TabContent_Songs, TabContent_Artists, TabContent_Albums, TabContent_Genres, TabContent_Folders })
        {
            panel.Visibility = Visibility.Collapsed;
            // Returning to a tab must never inherit blocked input from an
            // interrupted transition (e.g. FullPlayer -> detail -> back).
            panel.IsHitTestVisible = true;
            if (ReferenceEquals(panel, incoming)) continue;
            // Interrupted slides must not leave a composition layer on a hidden tab.
            panel.RenderTransform = Transform.Identity;
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.Opacity = 1;
        }
        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (incoming.Visibility != Visibility.Visible) return;
            var scroller = FindVisualChild<ScrollViewer>(incoming);
            var items = scroller != null ? FindVisualChild<ItemsControl>(scroller) : FindVisualChild<ItemsControl>(incoming);
            if (items != null)
            {
                if (!double.IsNaN(items.Width))
                    items.Width = double.NaN;
                items.HorizontalAlignment = HorizontalAlignment.Stretch;
                var panel = FindVisualChild<VirtualizingBalancedPanel>(items);
                panel?.SetTransitionFrozen(false, double.NaN, relayout: true);
            }
        }));
        TabSlideHost.IsHitTestVisible = true;

        var dur = TimeSpan.FromMilliseconds(170);

        const double slideDistance = 24;
        double incomingStart = movingRight ? slideDistance : -slideDistance;

        var incomingTransform = new TranslateTransform(incomingStart, 0);
        incoming.RenderTransform = incomingTransform;
        incoming.Opacity = 0.25;

        if (newTab == "songs" && SmoothScrollHelper.ProfilingEnabled)
        {
            ItemsControl? itemsControl = FindTracksItemsControl(songsMode!);
            if (itemsControl != null)
            {
                tracksProbeSampleId = ++_tracksProbeSampleId;
                stopTracksLayoutProbe = StartTracksLayoutProbe(
                    itemsControl,
                    songsMode!,
                    tracksProbeSampleId,
                    out tracksProbeStarted,
                    imageProbe,
                    out finishImageProbe,
                    out finishPanelProbe);
            }
            else
            {
                LogHelper.LogInfo($"TAB-ITEMS songs mode={songsMode} stage=show sample=missing itemsControl=missing");
                imageProbe?.Complete("items-control-missing");
                finishPanelProbe?.Invoke("items-control-missing");
            }
        }

        // The slide distance comes from the already-measured host, so the incoming
        // page does not need a forced synchronous measure before its animation.
        // Making it visible invalidates layout; Loaded priority lets WPF process
        // that layout naturally before the slide begins.
        long prepT0 = SmoothScrollHelper.ProfilingEnabled ? Stopwatch.GetTimestamp() : 0L;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () =>
        {
            if (transitionId != _tabTransitionId || !_isTabSliding)
            {
                finishImageProbe?.Invoke("transition-superseded");
                finishPanelProbe?.Invoke("transition-superseded");
                // This slide never started, but SwitchTab already dimmed/
                // translated the incoming panel. If it is no longer the
                // current target, restore neutral state so it cannot sit
                // blank/input-blocked at 0.25 opacity on its next visit.
                if (!ReferenceEquals(incoming, GetTabContent(vm.CurrentTab)))
                {
                    incomingTransform.BeginAnimation(TranslateTransform.XProperty, null);
                    incomingTransform.X = 0;
                    incoming.RenderTransform = Transform.Identity;
                    incoming.BeginAnimation(UIElement.OpacityProperty, null);
                    incoming.Opacity = 1;
                    incoming.IsHitTestVisible = true;
                }
                return;
            }
            if (SmoothScrollHelper.ProfilingEnabled)
            {
                stopTracksLayoutProbe?.Invoke();
                if (newTab == "songs" && songsMode != null)
                    LogTracksLayoutSnapshot("ready", songsMode, incoming, FindTracksItemsControl(songsMode), tracksProbeStarted, tracksProbeSampleId);

                int artistCountAfter = newTab == "artists" ? vm.Artists.Count : -1;
                int artistVisualsAfter = newTab == "artists" ? GetItemsPanelChildCount(TabContent_Artists) : -1;
                LogHelper.LogInfo(
                    $"TAB-READY {newTab} mode={songsMode ?? "-"} waitMs={(Stopwatch.GetTimestamp() - prepT0) * 1000.0 / Stopwatch.Frequency:0.0} sliding={_isTabSliding} " +
                    $"size={incoming.ActualWidth:0.0}x{incoming.ActualHeight:0.0} loaded={incomingWasLoaded} " +
                    $"measureValid={incomingMeasureValid}->{incoming.IsMeasureValid} arrangeValid={incomingArrangeValid}->{incoming.IsArrangeValid} " +
                    $"tracks={trackCountBefore} artists={artistCountBefore}->{artistCountAfter} " +
                    $"visuals={artistVisualsBefore}->{artistVisualsAfter} relMs={SmoothScrollHelper.TabRelMs():0}");
            }
            var inAnim = MotionTokens.SplineAnimation(incomingStart, 0, dur, 0.16, 1.0, 0.3, 1.0);
            var fadeAnim = MotionTokens.SplineAnimation(0.25, 1.0, dur, 0.16, 1.0, 0.3, 1.0);

            inAnim.Completed += (_, _) =>
            {
                if (transitionId != _tabTransitionId || !_isTabSliding) return;

                stopTracksLayoutProbe?.Invoke();
                if (newTab == "songs" && songsMode == "grid")
                    finishImageProbe?.Invoke("animation-complete-before-first-render");
                finishPanelProbe?.Invoke("animation-complete-before-first-render");
                incomingTransform.BeginAnimation(TranslateTransform.XProperty, null);
                incomingTransform.X = 0;
                incoming.RenderTransform = Transform.Identity;
                incoming.BeginAnimation(UIElement.OpacityProperty, null);
                incoming.Opacity = 1;
                TabSlideHost.RenderTransform = Transform.Identity; // never leave an active slide layer behind
                _isTabSliding = false;
                AlbumArtLoader.SetScrollingActive(false);

                // Load data only after the actual slide completes, so a delayed
                // layout/animation start cannot be overtaken by a fixed timeout.
                vm.LoadTabData(newTab);
                // First visit to a not-yet-realized tab (e.g. Artists after
                // FullPlayer -> Artist Detail -> Back): force realization now
                // that items populate, instead of waiting for scroll/recycle.
                incoming.InvalidateMeasure();
                incoming.InvalidateArrange();
                if (SmoothScrollHelper.ProfilingEnabled)
                {
                    LogHelper.LogInfo($"TAB-ANIM-COMPLETE {newTab} relMs={SmoothScrollHelper.TabRelMs():0}");
                    LogHelper.LogInfo($"TAB-LOADKICK {newTab} relMs={SmoothScrollHelper.TabRelMs():0}");
                }

                var pending = _pendingTab;
                _pendingTab = null;
                if (pending != null && pending != vm.CurrentTab)
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                        new Action(() => SwitchTab(pending)));
            };

            incomingTransform.BeginAnimation(TranslateTransform.XProperty, inAnim);
            incoming.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
        });

        _previousTabIndex = newIndex;
        if (SmoothScrollHelper.ProfilingEnabled)
        {
            double switchMs = (Stopwatch.GetTimestamp() - switchStarted) * 1000.0 / Stopwatch.Frequency;
            LogHelper.LogInfo(
                $"TAB-SWITCH {newTab} mode={songsMode ?? "-"} syncMs={switchMs:0.0} " +
                $"tracks={trackCountBefore} loaded={incomingWasLoaded} measureValid={incomingMeasureValid} arrangeValid={incomingArrangeValid}");
        }
    }

    private ItemsControl? FindTracksItemsControl(string mode) =>
        mode == "grid"
            ? SongsGridScroller.Content as ItemsControl
            : AllSongsListBox?.InnerListBox;

    private AlbumArtUiProbe? BeginTracksImageProbe(string trigger, string mode)
    {
        if (!SmoothScrollHelper.ProfilingEnabled || mode != "grid") return null;

        var itemsControl = FindTracksItemsControl(mode);
        if (itemsControl == null) return null;

        string state = itemsControl.ItemContainerGenerator.Status == GeneratorStatus.ContainersGenerated
            && CountGeneratedContainers(itemsControl) > 0
                ? "warm"
                : "cold";
        return AlbumArtLoader.BeginUiImageProbe(trigger, mode, state);
    }

    private Action<string>? StartBalancedPanelProbe(
        BalancedItemsPanel? panel,
        string key,
        string transition,
        string state)
    {
        if (!SmoothScrollHelper.ProfilingEnabled) return null;

        BalancedItemsPanel.LayoutDiagnosticProbe probe =
            BalancedItemsPanel.StartDiagnosticProbe(panel, key, transition, state);
        bool completed = false;
        EventHandler? rendering = null;
        Action<string> finish = reason =>
        {
            if (completed) return;
            completed = true;
            if (rendering != null)
                System.Windows.Media.CompositionTarget.Rendering -= rendering;

            long firstRenderTimestamp = reason == "first-render-callback"
                ? Stopwatch.GetTimestamp()
                : 0L;
            LogHelper.LogInfo(probe.Complete(reason, firstRenderTimestamp));
        };

        rendering = (_, _) => finish("first-render-callback");
        System.Windows.Media.CompositionTarget.Rendering += rendering;
        return finish;
    }

    private void BeginTracksSurfaceProbe(string path, string mode, AlbumArtUiProbe? imageProbe = null)
    {
        if (!SmoothScrollHelper.ProfilingEnabled) return;

        ItemsControl? itemsControl = FindTracksItemsControl(mode);
        if (itemsControl == null)
        {
            LogHelper.LogInfo($"TAB-TRACKS path={path} mode={mode} phase=start itemsControl=missing");
            return;
        }

        long sampleId = ++_tracksProbeSampleId;
        imageProbe ??= BeginTracksImageProbe(path, mode);
        Action stopProbe = StartTracksLayoutProbe(
            itemsControl,
            mode,
            sampleId,
            out long started,
            imageProbe,
            out Action<string> finishImageProbe,
            out Action<string>? finishPanelProbe);
        LogHelper.LogInfo($"TAB-TRACKS path={path} mode={mode} phase=start sample={sampleId}");

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            LogHelper.LogInfo(
                $"TAB-TRACKS path={path} mode={mode} phase=ready sample={sampleId} " +
                $"elapsedMs={(Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency:0.0}");
            LogTracksLayoutSnapshot("ready", mode, TabContent_Songs, itemsControl, started, sampleId);

            var settleTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(800)
            };
            settleTimer.Tick += (_, _) =>
            {
                settleTimer.Stop();
                stopProbe();
                finishImageProbe("settled-before-first-render");
                finishPanelProbe?.Invoke("settled-before-first-render");
                LogHelper.LogInfo(
                    $"TAB-TRACKS path={path} mode={mode} phase=settled sample={sampleId} " +
                    $"elapsedMs={(Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency:0.0} " +
                    $"currentView={ViewModel?.CurrentView}");
                LogTracksLayoutSnapshot("settled", mode, TabContent_Songs, itemsControl, started, sampleId);
            };
            settleTimer.Start();
        }));
    }

    private Action StartTracksLayoutProbe(
        ItemsControl itemsControl,
        string mode,
        long sampleId,
        out long started,
        AlbumArtUiProbe? imageProbe,
        out Action<string> finishImageProbe,
        out Action<string>? finishPanelProbe)
    {
        long probeStarted = Stopwatch.GetTimestamp();
        started = probeStarted;
        EventHandler? statusChanged = null;
        EventHandler? layoutUpdated = null;
        EventHandler? rendering = null;
        Action<string> completeImageProbe = reason =>
        {
            if (imageProbe == null) return;
            LogHelper.LogInfo(imageProbe.Complete(reason));
            imageProbe = null;
            if (rendering != null)
                System.Windows.Media.CompositionTarget.Rendering -= rendering;
        };
        finishImageProbe = completeImageProbe;
        var generator = itemsControl.ItemContainerGenerator;
        string state = generator.Status == GeneratorStatus.ContainersGenerated
            && CountGeneratedContainers(itemsControl) > 0
                ? "warm"
                : "cold";
        LogTracksLayoutSnapshot($"show state={state}", mode, TabContent_Songs, itemsControl, probeStarted, sampleId);

        bool generatorStartLogged = false;

        statusChanged = (_, _) =>
        {
            if (!generatorStartLogged)
            {
                generatorStartLogged = true;
                LogTracksLayoutSnapshot("generator-start", mode, TabContent_Songs, itemsControl, probeStarted, sampleId);
            }

            if (generator.Status == GeneratorStatus.ContainersGenerated)
            {
                generator.StatusChanged -= statusChanged;
                LogTracksLayoutSnapshot("generator-complete", mode, TabContent_Songs, itemsControl, probeStarted, sampleId);
            }
        };
        layoutUpdated = (_, _) =>
        {
            itemsControl.LayoutUpdated -= layoutUpdated;
            LogTracksLayoutSnapshot("layout", mode, TabContent_Songs, itemsControl, probeStarted, sampleId);
        };
        rendering = (_, _) =>
        {
            System.Windows.Media.CompositionTarget.Rendering -= rendering;
            LogTracksLayoutSnapshot("first-render", mode, TabContent_Songs, itemsControl, probeStarted, sampleId);
            completeImageProbe("first-render-callback");
        };

        generator.StatusChanged += statusChanged;
        itemsControl.LayoutUpdated += layoutUpdated;
        System.Windows.Media.CompositionTarget.Rendering += rendering;
        BalancedItemsPanel? balancedPanel = mode == "grid"
            ? FindVisualChild<BalancedItemsPanel>(itemsControl)
            : null;
        finishPanelProbe = mode == "grid"
            ? StartBalancedPanelProbe(balancedPanel, "tracks-grid", "tracks-grid", state)
            : null;

        return () =>
        {
            generator.StatusChanged -= statusChanged;
            itemsControl.LayoutUpdated -= layoutUpdated;
            if (imageProbe == null)
                System.Windows.Media.CompositionTarget.Rendering -= rendering;
        };
    }

    private static void LogTracksLayoutSnapshot(
        string stage,
        string mode,
        FrameworkElement tab,
        ItemsControl? itemsControl,
        long started,
        long sampleId)
    {
        int sourceCount = itemsControl?.Items.Count ?? 0;
        int generatedCount = itemsControl != null ? CountGeneratedContainers(itemsControl) : 0;
        string generatorStatus = itemsControl?.ItemContainerGenerator.Status.ToString() ?? "missing";
        int panelChildren = itemsControl != null ? GetItemsPanelChildCount(itemsControl) : 0;
        double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;

        LogHelper.LogInfo(
            $"TAB-ITEMS songs mode={mode} stage={stage} sample={sampleId} elapsedMs={elapsedMs:0.0} " +
            $"source={sourceCount} generated={generatedCount} panelChildren={panelChildren} generator={generatorStatus} " +
            $"tabMeasure={tab.IsMeasureValid} tabArrange={tab.IsArrangeValid} " +
            $"itemsMeasure={itemsControl?.IsMeasureValid ?? false} itemsArrange={itemsControl?.IsArrangeValid ?? false}");
    }

    private static int CountGeneratedContainers(ItemsControl itemsControl)
    {
        int count = 0;
        for (int i = 0; i < itemsControl.Items.Count; i++)
        {
            if (itemsControl.ItemContainerGenerator.ContainerFromIndex(i) != null)
                count++;
        }
        return count;
    }

    private static int GetItemsPanelChildCount(ItemsControl? itemsControl)
    {
        if (itemsControl == null) return 0;
        var presenter = FindVisualChild<ItemsPresenter>(itemsControl);
        var panel = presenter != null ? FindVisualChild<Panel>(presenter) : null;
        return panel?.Children.Count ?? FindVisualChild<BalancedItemsPanel>(itemsControl)?.Children.Count ?? 0;
    }

    private static int GetItemsPanelChildCount(DependencyObject? root)
    {
        if (root == null) return 0;
        if (root is BalancedItemsPanel panel) return panel.Children.Count;
        if (root is VirtualizingBalancedPanel virtualizingPanel) return virtualizingPanel.Children.Count;
        if (root is not System.Windows.Media.Visual && root is not System.Windows.Media.Media3D.Visual3D) return 0;

        int childCount = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < childCount; i++)
        {
            int count = GetItemsPanelChildCount(VisualTreeHelper.GetChild(root, i));
            if (count > 0) return count;
        }
        return 0;
    }

    private void FolderRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border card && card.DataContext is FolderItem folder)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("folders", "folder_detail", "Enter");
            // Inside All Songs → Folders the drill happens in-tab (header and
            // tab strip stay); elsewhere it opens the standalone detail page.
            if (ViewModel?.IsAllSongsFoldersTabActive == true)
                ViewModel.OpenFolderInAllSongsTab(folder.Path);
            else
                ViewModel?.NavigateToFolder(folder.Path);
        }
    }

    private void AddManagedFolderFromDetail_Click(object sender, RoutedEventArgs e)
        => ViewModel?.AddManagedFolderCommand.Execute(null);

    private void FolderDetailSubfolder_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FolderItem folder }) return;
        if (ViewModel?.IsAllSongsFoldersTabActive == true)
            ViewModel.OpenFolderInAllSongsTab(folder.Path);
        else
            ViewModel?.NavigateToFolder(folder.Path);
    }

    private void FolderCrumb_Click(object sender, RoutedEventArgs e)
    {
        bool inTabDrill = ViewModel?.IsAllSongsFoldersTabActive == true;
        if (sender is FrameworkElement { Tag: string path } && !string.IsNullOrWhiteSpace(path))
        {
            if (inTabDrill) ViewModel!.OpenFolderInAllSongsTab(path);
            else ViewModel?.NavigateToFolder(path);
        }
        else if (inTabDrill)
            ViewModel?.CloseAllSongsFolderDrill();
        else
            ViewModel?.NavigateCommand.Execute("folders");
    }

    private void FolderCrumb_Root_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.IsAllSongsFolderDrilled == true)
            ViewModel.CloseAllSongsFolderDrill();
        else
            ViewModel?.NavigateCommand.Execute("folders");
    }

    // Same removal the dedicated view's former X button invoked, now via
    // right-click on square folder cards in both folder views. Folder is
    // resolved from PlacementTarget.DataContext (ContextMenu lives in a
    // separate popup visual tree).
    private void FolderContextRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<FolderItem>(sender) is { } folder)
            ViewModel?.RemoveManagedFolderCommand.Execute(folder);
    }

    private void GenreRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border card || card.DataContext is not MusicTrack { Genre: { Length: > 0 } genre }) return;
        ViewModel?.NavigateToGenre(genre);
    }

    private void AlbumRow_Click(object sender, MouseButtonEventArgs e)
    {
        // Recover from any interrupted previous flight: a stale source lock
        // or stuck back-transition flag must never make cards unclickable
        // (second-click failure after returning to ArtistDetail/Artists).
        if (_hiddenForwardHeroSource != null) RestoreHiddenForwardHeroSource();
        if (_isBackTransitioning && ArtistTransitionOverlay.Visibility != Visibility.Visible)
            _isBackTransitioning = false;
        if (_isBackTransitioning) return;
        if (sender is not Border { DataContext: MusicTrack dataContext } border) return;
        BeginAlbumHeroFromCard(border, dataContext);
    }

    // Shared forward hero into the album detail page, used by the albums-grid
    // cards (AlbumRow_Click) and the artist-page album cards (ArtistAlbum_Click).
    // Captures the card's art box + in-memory image, hides the detail page, and
    // flies the shared-element overlay to the 280px art target â€” all
    // synchronously inside the click so the first rendered frame already morphs.
    private void BeginAlbumHeroFromCard(Border border, MusicTrack dataContext)
    {
        // Recover from any interrupted previous flight: a stale source lock
        // or stuck back-transition flag must never make cards unclickable
        // (second-click failure after returning to ArtistDetail/Artists).
        if (_hiddenForwardHeroSource != null) RestoreHiddenForwardHeroSource();
        if (_isBackTransitioning && ArtistTransitionOverlay.Visibility != Visibility.Visible)
            _isBackTransitioning = false;
        if (_isBackTransitioning) return;
        _navGen = NavGate.NewNavigation();
        FrameworkElement? square = null;
        if (border.Child is StackPanel sp && sp.Children.Count > 0)
        {
            // Albums-grid cards hold a 150 Grid; artist-page cards hold a
            // 140x140 art Border with the Image inside.
            square = sp.Children[0] as System.Windows.Controls.Grid;
            square ??= sp.Children[0] as Border;
        }
        square ??= border;

        // Stash the artist hero state when detouring from the artist page â€” the
        // lines below overwrite the shared slot with album values. A null stash
        // (album entered from anywhere else) also discards an abandoned detour.
        if (string.Equals(ViewModel?.CurrentView, "artist_detail", StringComparison.Ordinal))
        {
            _stashedArtistHero = (_artistTransitionArtistName, _artistTransitionSourcePos,
                _artistTransitionSourceSize, _isAlbumTransition, _albumTransitionTrack,
                _artistDetailEnteredViaHero, _albumDetailEnteredViaHero);
        }
        else
        {
            _stashedArtistHero = null;
        }

        ResetLibraryCardHoverScale(border);
        _artistTransitionSourcePos = RectInHeroOverlay(square).TopLeft;
        _artistTransitionSourceSize = new Size(square.ActualWidth, square.ActualHeight);
        _artistTransitionArtistName = dataContext.Album;
        _isAlbumTransition = true;
        _albumTransitionTrack = dataContext;
        _albumTransitionAlbumName = dataContext.Album;
        _albumTransitionArtist = dataContext.Artist ?? string.Empty;

        AlbumArtLoader.SetScrollingActive(false);

        // Zero-lag image acquisition from existing in-memory card visual
        ImageSource? imageSource = null;
        if (square is Border sqBorder && sqBorder.Background is ImageBrush ib && ib.ImageSource != null)
        {
            imageSource = ib.ImageSource;
        }
        else if (square is Border sqArtBorder && sqArtBorder.Child is Image sqArtImage && sqArtImage.Source != null)
        {
            // Artist-page 140x140 art box: reuse its in-memory bitmap directly.
            imageSource = sqArtImage.Source;
        }
        else if (square is System.Windows.Controls.Grid sqGrid)
        {
            foreach (var child in sqGrid.Children)
            {
                if (child is Border b && b.Background is ImageBrush bib && bib.ImageSource != null)
                {
                    imageSource = bib.ImageSource;
                    break;
                }
                if (child is Image img && img.Source != null)
                {
                    imageSource = img.Source;
                    break;
                }
            }
        }
        imageSource ??= AlbumArtLoader.Instance?.LoadAlbumArt(dataContext)
            ?? AlbumArtLoader.Instance?.GetDefaultAlbumArt();

        if (imageSource == null) return;

        var sourceRect = RectInHeroOverlay(square);

        FadeOutDepartingCollectionForDetail(
            string.Equals(ViewModel?.CurrentView, "artist_detail", StringComparison.Ordinal)
                ? ArtistDetailAlbumsPanel
                : TabContent_Albums);
        ResetArtistTransition();
        HideForwardHeroSource(square);

        AlbumDetailView.Opacity = 1;
        _heroTransitionPending = true;
        _albumDetailEnteredViaHero = true;

        ViewModel?.NavigateToAlbum(dataContext.Album, dataContext.Artist, dataContext);

        try
        {
            AlbumDetailView.UpdateLayout();
            var target = AlbumDetailArtBorder ?? FindAlbumDetailArt();
            Rect destRect = target != null && target.ActualWidth > 0
                ? RectInHeroOverlay(target)
                : new Rect(48, 56, 256, 256);
            _artistTransitionTargetPos = destRect.TopLeft;
            _artistTransitionTargetSize = destRect.Size;

            AlbumDetailView.Opacity = 1;
            AlbumDetailView.IsHitTestVisible = true;
            if (target != null)
            {
                target.Opacity = 0;
                target.IsHitTestVisible = false;
            }

            LogHelper.LogInfo($"HeroTransition fwd album: src=({sourceRect.X:F1},{sourceRect.Y:F1}) target=({destRect.X:F1},{destRect.Y:F1})");
            _heroTransitionPending = false;
            PlayDetailContentEntrance(AlbumDetailView);
            PlayTrackRowListEntrance(AlbumDetailListBox);
            RunMediaHeroFlight(imageSource, isCircular: false, sourceRect, destRect, 12, 18, 320, () =>
            {
                ResetHeroMediaFlight();
                void Reveal()
                {
                    ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
                    ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
                    ArtistTransitionOverlay.Opacity = 1;
                    RestoreHiddenForwardHeroSource();
                    AlbumDetailView.IsHitTestVisible = true;
                    if (AlbumDetailArtBorder != null)
                    {
                        AlbumDetailArtBorder.BeginAnimation(OpacityProperty, null);
                        AlbumDetailArtBorder.Visibility = Visibility.Visible;
                        AlbumDetailArtBorder.Opacity = 1;
                        AlbumDetailArtBorder.IsHitTestVisible = true;
                    }
                    if (AlbumDetailHeroImage != null)
                    {
                        AlbumDetailHeroImage.BeginAnimation(OpacityProperty, null);
                        AlbumDetailHeroImage.Visibility = Visibility.Visible;
                        AlbumDetailHeroImage.Opacity = 1;
                    }
                }
                if (ViewModel?.CurrentView != "album_detail" || IsAlbumDataReady())
                {
                    Reveal();
                    return;
                }
                var gate = new System.Windows.Threading.DispatcherTimer { Interval = MotionTokens.RevealGatePoll };
                var deadline = DateTime.UtcNow + MotionTokens.RevealGateCap;
                long gateGen = _navGen;
                gate.Tick += (_, _) =>
                {
                    if (!NavGate.IsCurrent(gateGen))
                    {
                        gate.Stop();
                        RestoreHiddenForwardHeroSource();
                        if (AlbumDetailArtBorder != null)
                        {
                            AlbumDetailArtBorder.BeginAnimation(OpacityProperty, null);
                            AlbumDetailArtBorder.Visibility = Visibility.Visible;
                            AlbumDetailArtBorder.Opacity = 1;
                            AlbumDetailArtBorder.IsHitTestVisible = true;
                        }
                        if (AlbumDetailHeroImage != null)
                        {
                            AlbumDetailHeroImage.BeginAnimation(OpacityProperty, null);
                            AlbumDetailHeroImage.Visibility = Visibility.Visible;
                            AlbumDetailHeroImage.Opacity = 1;
                        }
                        return;
                    }
                    if (ViewModel?.CurrentView != "album_detail" || IsAlbumDataReady() || DateTime.UtcNow >= deadline)
                    {
                        gate.Stop();
                        Reveal();
                    }
                };
                gate.Start();
            });
        }
        catch (Exception ex)
        {
            LogHelper.LogError("HeroTransition fwd album failed", ex);
            _heroTransitionPending = false;
            _albumDetailEnteredViaHero = false;
            ResetHeroMediaFlight();
            RestoreHiddenForwardHeroSource();
            ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
            ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
            ArtistTransitionOverlay.Opacity = 1;
            EnsureDetailPageOpacity();
            AlbumDetailView.Opacity = 1;
            AlbumDetailView.IsHitTestVisible = true;
            if (AlbumDetailBackRow != null)
            {
                AlbumDetailBackRow.Opacity = 1;
                AlbumDetailBackRow.RenderTransform = null;
            }
            if (AlbumDetailInfo != null)
            {
                AlbumDetailInfo.Opacity = 1;
                AlbumDetailInfo.RenderTransform = null;
            }
            if (AlbumDetailArtBorder != null)
            {
                AlbumDetailArtBorder.Visibility = Visibility.Visible;
                AlbumDetailArtBorder.Opacity = 1;
                AlbumDetailArtBorder.IsHitTestVisible = true;
            }
            if (AlbumDetailHeroImage != null)
            {
                AlbumDetailHeroImage.Visibility = Visibility.Visible;
                AlbumDetailHeroImage.Opacity = 1;
            }
        }
    }

    private void NewPlaylist_Click(object sender, RoutedEventArgs e) => ShowNewPlaylistOverlay();
    private void NewPlaylist_Click(object sender, MouseButtonEventArgs e) => ShowNewPlaylistOverlay();

    public void ShowNewPlaylistOverlay()
    {
        if (ViewModel == null) return;
        RefreshPlaylistNameValidationSnapshot();
        ViewModel.NewPlaylistName = GetNextPlaylistName();
        ViewModel.ShowNewPlaylistOverlay = true;
        UpdateNewPlaylistNameValidation();
        Dispatcher.BeginInvoke(() =>
        {
            NewPlaylistNameBox?.SelectAll();
            NewPlaylistNameBox?.Focus();
        });
    }

    private void NewPlaylistCancel_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) ViewModel.ShowNewPlaylistOverlay = false;
    }

    private void NewPlaylistConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var name = NewPlaylistNameBox?.Text.Trim();
        if (name != null) ViewModel.NewPlaylistName = name;
        RefreshPlaylistNameValidationSnapshot();
        UpdateNewPlaylistNameValidation();
        if (GetPlaylistNameValidationError(name, null) != null) return;
        _addToPlaylistCreateConfirmed = _returnToAddToPlaylistAfterCreate;
        if (!string.IsNullOrWhiteSpace(name))
            ViewModel.CreatePlaylistCommand.Execute(name);
        ViewModel.ShowNewPlaylistOverlay = false;
    }

    private void RenamePlaylistCancel_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) ViewModel.ShowRenamePlaylistOverlay = false;
    }

    private void RenamePlaylistConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;
        var name = RenamePlaylistNameBox?.Text.Trim();
        if (name != null) ViewModel.RenamePlaylistName = name;
        var p = ViewModel.RenamingPlaylist;
        RefreshPlaylistNameValidationSnapshot();
        UpdateRenamePlaylistNameValidation();
        if (p == null || GetPlaylistNameValidationError(name, p.Id) != null) return;
        ViewModel.ShowRenamePlaylistOverlay = false;
        if (!string.IsNullOrWhiteSpace(name))
            ViewModel.RenamePlaylistCommand.Execute((p, name));
    }

    private void RefreshPlaylistNameValidationSnapshot()
    {
        _playlistNameValidationSnapshot = ViewModel?.GetPlaylistNameValidationSnapshot() ?? new List<Playlist>();
    }

    private string GetNextPlaylistName()
    {
        var existingNames = _playlistNameValidationSnapshot
            .Select(playlist => playlist.Name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        const string baseName = "My Playlist";
        if (!existingNames.Contains(baseName)) return baseName;

        for (int suffix = 1; ; suffix++)
        {
            string candidate = $"{baseName} {suffix}";
            if (!existingNames.Contains(candidate)) return candidate;
        }
    }

    private string? GetPlaylistNameValidationError(string? name, int? excludedPlaylistId)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Playlist name cannot be empty";
        string normalized = name.Trim();
        return _playlistNameValidationSnapshot.Any(playlist =>
                playlist.Id != excludedPlaylistId &&
                string.Equals(playlist.Name.Trim(), normalized, StringComparison.OrdinalIgnoreCase))
            ? "Playlist name already exists"
            : null;
    }

    private void UpdateNewPlaylistNameValidation()
    {
        if (NewPlaylistCreateButton == null || NewPlaylistNameValidation == null) return;
        string? error = GetPlaylistNameValidationError(NewPlaylistNameBox?.Text, null);
        NewPlaylistCreateButton.IsEnabled = error == null;
        NewPlaylistNameValidation.Text = error ?? string.Empty;
        NewPlaylistNameValidation.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateRenamePlaylistNameValidation()
    {
        if (RenamePlaylistConfirmButton == null || RenamePlaylistNameValidation == null) return;
        string? error = GetPlaylistNameValidationError(RenamePlaylistNameBox?.Text, ViewModel?.RenamingPlaylist?.Id);
        RenamePlaylistConfirmButton.IsEnabled = error == null;
        RenamePlaylistNameValidation.Text = error ?? string.Empty;
        RenamePlaylistNameValidation.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void NewPlaylistNameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateNewPlaylistNameValidation();

    private void RenamePlaylistNameBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateRenamePlaylistNameValidation();

    private void NewPlaylistNameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (NewPlaylistCreateButton.IsEnabled)
            NewPlaylistConfirm_Click(NewPlaylistCreateButton, new RoutedEventArgs());
    }

    private void RenamePlaylistNameBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (RenamePlaylistConfirmButton.IsEnabled)
            RenamePlaylistConfirm_Click(RenamePlaylistConfirmButton, new RoutedEventArgs());
    }

    private void FavoritesPlaylist_Click(object sender, MouseButtonEventArgs e) => ViewModel?.NavigateCommand.Execute("favorites");

    private void PlaylistItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PlaylistViewModel dataContext })
            ViewModel?.NavigateToPlaylist(dataContext.Id, dataContext.Name);
    }

    // Opens the New Playlist modal (ZIndex 70) above the still-open
    // Playlists popup (ZIndex 50); ShowPlaylistsOverlay is left untouched.
    private void PlaylistsPopupNew_Click(object sender, RoutedEventArgs e)
    {
        ShowNewPlaylistOverlay();
    }

    private void PlaylistsPopupCard_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement card || card.DataContext is not PlaylistViewModel dataContext)
            return;

        if (ViewModel != null && string.Equals(ViewModel.CurrentView, "playlist_detail", StringComparison.OrdinalIgnoreCase))
        {
            if (ViewModel.CurrentPlaylistId == dataContext.Id)
            {
                // Already viewing this playlist: just dismiss the popup.
                // No morph, no reload, no artwork flicker.
                ViewModel.ShowPlaylistsOverlay = false;
                return;
            }

            // Different playlist from an existing detail page: NO hero flight
            // (the card is inside a modal popup, not the page flow). Reset
            // prior morph state, close popup, switch detail, and play a
            // lightweight fade/micro-slide. Flags stay set so Back still
            // returns to the previous page + reopened popup.
            CleanupPlaylistHero(restoreDetailArt: false);
            _playlistHeroEntered = true;
            _playlistOpenedFromPopup = true;
            _playlistHeroId = dataContext.Id;
            ViewModel.ShowPlaylistsOverlay = false;
            ViewModel.NavigateToPlaylist(dataContext.Id, dataContext.Name);
            AnimatePlaylistDetailSwitch();
            return;
        }

        BeginPlaylistHeroFromCard(card, dataContext, fromPopup: true);
    }

    // iOS-style playlist hero morph (forward): fly the card's artwork tile
    // snapshot from its rect to the PlaylistDetail hero square while the
    // card's right half fades out and the detail body fades/slides in.
    // Any failure falls back to plain navigation with all state restored.
    internal void BeginPlaylistHeroFromCard(FrameworkElement card, PlaylistViewModel playlist, bool fromPopup)
    {
        if (ViewModel == null) return;
        // A previous hero entry whose reverse never ran (user navigated away
        // by sidebar/tab instead of Back) must not disable morphs forever.
        if (_playlistHeroEntered && !string.Equals(ViewModel.CurrentView, "playlist_detail", StringComparison.OrdinalIgnoreCase))
            CleanupPlaylistHero(restoreDetailArt: false);
        if (_playlistHeroEntered || _isBackTransitioning)
        {
            if (fromPopup && ViewModel != null) ViewModel.ShowPlaylistsOverlay = false;
            ViewModel.NavigateToPlaylist(playlist.Id, playlist.Name);
            return;
        }

        try
        {
            // Settle layout and strip the card's hover scale before measuring:
            // a live 1.03 ScaleTransform inflates/offsets the source rect, so
            // the flight would launch from the wrong size and position.
            card.UpdateLayout();
            ResetHomeCardHoverScale(card);

            var tile = FindPlaylistArtTile(card);
            if (tile == null || tile.ActualWidth <= 0 || tile.ActualHeight <= 0)
                throw new InvalidOperationException("playlist art tile not found");

            var snapshot = CapturePlaylistTile(tile, 280);
            if (snapshot == null) throw new InvalidOperationException("playlist tile snapshot failed");

            var sourceRect = RectInOverlay(tile);
            var rightPanel = FindPlaylistRightPanel(card);

            long gen = ++_playlistHeroGen;
            _playlistHeroEntered = true;
            _playlistOpenedFromPopup = fromPopup;
            _playlistHeroId = playlist.Id;
            _playlistHeroSourceTile = tile;
            _playlistHeroSourceRight = rightPanel;

            // Hide only the artwork slot; the whole card container presses,
            // expands and dissolves into the flying tile (unified choreography).
            tile.BeginAnimation(UIElement.OpacityProperty, null);
            tile.Opacity = 0;
            StagePlaylistCardExit(card, fromPopup);

            ViewModel.NavigateToPlaylist(playlist.Id, playlist.Name);

            PlaylistDetailView.UpdateLayout();
            var destTile = PlaylistDetailArtBorder;
            Rect destRect;
            if (destTile != null && destTile.ActualWidth > 0)
            {
                destRect = RectInOverlay(destTile);
            }
            else
            {
                // Guaranteed fallback from known detail layout: inner grid
                // margin (24,12) + tile margin (24,24) at fixed 280x280.
                var viewRect = RectInOverlay(PlaylistDetailView);
                destRect = new Rect(viewRect.X + 48, viewRect.Y + 36, 280, 280);
            }
            var sourceInContent = sourceRect;

            if (destTile != null)
            {
                destTile.BeginAnimation(UIElement.OpacityProperty, null);
                destTile.Opacity = 0;
            }

            FadePlaylistDetailBodyIn(gen);
            // Hide the popup in the SAME frame the tile starts flying: no
            // stacked full-window opacity blending during the morph.
            if (fromPopup && ViewModel != null) ViewModel.ShowPlaylistsOverlay = false;
            StartPlaylistMorph(snapshot, sourceInContent, destRect, TimeSpan.FromMilliseconds(320), reverse: false, fromRadius: 10, toRadius: 16);
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistHero forward fallback: {ex.Message}");
            CleanupPlaylistHero(restoreDetailArt: true);
            if (fromPopup && ViewModel != null) ViewModel.ShowPlaylistsOverlay = false;
            ViewModel.NavigateToPlaylist(playlist.Id, playlist.Name);
        }
    }

    // Lightweight detail->detail switch (different playlist chosen from the
    // popup while already on PlaylistDetail): 200ms opacity fade (CubicEase
    // EaseOut) + 14px micro-slide (project spline) on the inner body grid.
    // No morph tile, no layout-bound animation; completion restores neutral
    // body state via ResetPlaylistDetailBody (generation-guarded).
    private void AnimatePlaylistDetailSwitch()
    {
        long gen = _playlistHeroGen;
        if (PlaylistDetailArtBorder != null)
        {
            PlaylistDetailArtBorder.BeginAnimation(UIElement.OpacityProperty, null);
            PlaylistDetailArtBorder.Opacity = 1;
        }

        var body = PlaylistDetailView != null && VisualTreeHelper.GetChildrenCount(PlaylistDetailView) > 0
            ? VisualTreeHelper.GetChild(PlaylistDetailView, 0) as FrameworkElement
            : null;
        if (body == null) return;

        var translate = new TranslateTransform(14, 0);
        body.RenderTransform = translate;
        body.BeginAnimation(UIElement.OpacityProperty, null);
        body.Opacity = 0;

        var fade = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var slide = MotionTokens.SplineAnimation(14, 0, TimeSpan.FromMilliseconds(200), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        fade.Completed += (_, _) =>
        {
            if (gen != _playlistHeroGen) return;
            ResetPlaylistDetailBody();
        };
        translate.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        body.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    // Unified playlist card choreography (mirrors WinUI timings/easing
    // 1:1): forward press 1.0->0.965 (55ms), then expand/fade ->1.06/+14px/0
    // (135ms); reverse staged at 1.06/+14px/opacity0, contracts in from
    // t=90ms over 210ms, landing settle pulse 0.985 (45ms) -> 1.0 (65ms).
    // TransformGroup around the card center; the card's previous transform
    // (e.g. Home hover ScaleTransform) is restored afterwards with its
    // scale reset to 1 so hover never fights the flight.
    private DoubleAnimationUsingKeyFrames PlaylistCardKeyAnim(double[] values, double[] timesMs)
    {
        var anim = new DoubleAnimationUsingKeyFrames();
        double previousMs = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double ms = Math.Max(timesMs[i], previousMs);
            previousMs = ms;
            if (i == 0)
            {
                anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(values[i], KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
            }
            else
            {
                anim.KeyFrames.Add(new SplineDoubleKeyFrame(
                    values[i],
                    KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
                    new KeySpline(DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y)));
            }
        }
        anim.Duration = TimeSpan.FromMilliseconds(previousMs);
        Timeline.SetDesiredFrameRate(anim, 60);
        return anim;
    }

    private static bool IsPlaylistCardLive(FrameworkElement? card)
    {
        try { return card != null && card.IsLoaded && PresentationSource.FromVisual(card) != null; }
        catch { return false; }
    }

    private void InstallPlaylistCardTransform(FrameworkElement card)
    {
        _playlistMorphCard = card;
        _playlistMorphCardPrevTransform = card.RenderTransform;
        _playlistMorphCardPrevOrigin = card.RenderTransformOrigin;
        _playlistMorphCardScale = new ScaleTransform(1, 1);
        _playlistMorphCardTranslate = new TranslateTransform(0, 0);
        var group = new TransformGroup();
        group.Children.Add(_playlistMorphCardScale);
        group.Children.Add(_playlistMorphCardTranslate);
        card.RenderTransform = group;
        card.RenderTransformOrigin = new Point(0.5, 0.5);
    }

    private void RestorePlaylistMorphCard()
    {
        var card = _playlistMorphCard;
        if (card == null) return;
        var prevTransform = _playlistMorphCardPrevTransform;
        var prevOrigin = _playlistMorphCardPrevOrigin;
        _playlistMorphCard = null;
        _playlistMorphCardScale = null;
        _playlistMorphCardTranslate = null;
        _playlistMorphCardPrevTransform = null;
        try
        {
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 1;
            if (prevTransform is ScaleTransform prevScale)
            {
                prevScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                prevScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                prevScale.ScaleX = 1;
                prevScale.ScaleY = 1;
            }
            else if (prevTransform is TransformGroup prevGroup)
            {
                foreach (var child in prevGroup.Children)
                {
                    if (child is ScaleTransform prevChildScale)
                    {
                        prevChildScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                        prevChildScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                        prevChildScale.ScaleX = 1;
                        prevChildScale.ScaleY = 1;
                    }
                    else if (child is TranslateTransform prevChildTranslate)
                    {
                        prevChildTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                        prevChildTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                        prevChildTranslate.X = 0;
                        prevChildTranslate.Y = 0;
                    }
                }
            }
            card.RenderTransform = prevTransform ?? Transform.Identity;
            card.RenderTransformOrigin = prevOrigin;
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistCardRestore skipped: {ex.Message}");
        }
    }

    private void StagePlaylistCardExit(FrameworkElement card, bool fromPopup)
    {
        // Popup cards belong to an overlay that collapses in the same frame
        // we navigate away: never replace RenderTransform or BeginAnimation
        // on a closing/detached popup item (immediate crash source). The
        // flying hero tile still runs; only the card exit is skipped.
        if (fromPopup || !IsPlaylistCardLive(card)) return;
        try
        {
            InstallPlaylistCardTransform(card);
            var scale = _playlistMorphCardScale!;
            var translate = _playlistMorphCardTranslate!;
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 1;
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            translate.X = 0;
            translate.Y = 0;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, PlaylistCardKeyAnim(new[] { 1.0, 0.965, 1.06 }, new[] { 0.0, 55.0, 190.0 }), HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, PlaylistCardKeyAnim(new[] { 1.0, 0.965, 1.06 }, new[] { 0.0, 55.0, 190.0 }), HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.XProperty, PlaylistCardKeyAnim(new[] { 0.0, 0.0, 14.0 }, new[] { 0.0, 55.0, 190.0 }), HandoffBehavior.SnapshotAndReplace);
            card.BeginAnimation(UIElement.OpacityProperty, PlaylistCardKeyAnim(new[] { 1.0, 1.0, 0.0 }, new[] { 0.0, 55.0, 190.0 }), HandoffBehavior.SnapshotAndReplace);
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistCardExit skipped: {ex.Message}");
            try { RestorePlaylistMorphCard(); } catch { }
        }
    }

    private void StagePlaylistCardReturn(FrameworkElement card, long gen)
    {
        if (!IsPlaylistCardLive(card)) return;
        try
        {
            InstallPlaylistCardTransform(card);
            var scale = _playlistMorphCardScale!;
            var translate = _playlistMorphCardTranslate!;
            card.BeginAnimation(UIElement.OpacityProperty, null);
            scale.ScaleX = 1.06;
            scale.ScaleY = 1.06;
            translate.X = 14;
            translate.Y = 0;
            card.Opacity = 0;
            _ = AnimatePlaylistCardReturnInAsync(card, scale, translate, gen);
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistCardReturn staging skipped: {ex.Message}");
            try { RestorePlaylistMorphCard(); } catch { }
        }
    }

    private async Task AnimatePlaylistCardReturnInAsync(FrameworkElement card, ScaleTransform scale, TranslateTransform translate, long gen)
    {
        await Task.Delay(90);
        if (gen != _playlistHeroGen || !ReferenceEquals(_playlistMorphCard, card)) return;
        if (!IsPlaylistCardLive(card)) return;
        try
        {
        var duration = TimeSpan.FromMilliseconds(210);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionTokens.SplineAnimation(1.06, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y), HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionTokens.SplineAnimation(1.06, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y), HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(TranslateTransform.XProperty, MotionTokens.SplineAnimation(14, 0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y), HandoffBehavior.SnapshotAndReplace);
        card.BeginAnimation(UIElement.OpacityProperty, MotionTokens.SplineAnimation(0.0, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y), HandoffBehavior.SnapshotAndReplace);
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistCardReturnIn skipped: {ex.Message}");
        }
    }

    private void PlayPlaylistCardLandingSettle()
    {
        var card = _playlistMorphCard;
        var scale = _playlistMorphCardScale;
        if (card == null || scale == null || !IsPlaylistCardLive(card))
        {
            try { RestorePlaylistMorphCard(); } catch { }
            return;
        }
        try
        {
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 1;
            if (_playlistMorphCardTranslate != null)
            {
                _playlistMorphCardTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                _playlistMorphCardTranslate.X = 0;
            }
            var pulseX = PlaylistCardKeyAnim(new[] { 1.0, 0.985, 1.0 }, new[] { 0.0, 45.0, 110.0 });
            pulseX.Completed += (_, _) =>
            {
                try { RestorePlaylistMorphCard(); } catch { }
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulseX, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, PlaylistCardKeyAnim(new[] { 1.0, 0.985, 1.0 }, new[] { 0.0, 45.0, 110.0 }), HandoffBehavior.SnapshotAndReplace);
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistCardSettle skipped: {ex.Message}");
            try { RestorePlaylistMorphCard(); } catch { }
        }
    }

    private void FadePlaylistDetailBodyIn(long gen)
    {
        var body = PlaylistDetailView != null && VisualTreeHelper.GetChildrenCount(PlaylistDetailView) > 0
            ? VisualTreeHelper.GetChild(PlaylistDetailView, 0) as FrameworkElement
            : null;
        if (body == null) return;
        var translate = new TranslateTransform(22, 0);
        body.RenderTransform = translate;
        body.BeginAnimation(UIElement.OpacityProperty, null);
        body.Opacity = 0;
        var duration = TimeSpan.FromMilliseconds(260);
        var slide = MotionTokens.SplineAnimation(22, 0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        slide.BeginTime = TimeSpan.FromMilliseconds(40);
        var fade = MotionTokens.SplineAnimation(0.0, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        fade.BeginTime = TimeSpan.FromMilliseconds(40);
        fade.Completed += (_, _) =>
        {
            if (gen != _playlistHeroGen) return;
            translate.BeginAnimation(TranslateTransform.XProperty, null);
            translate.X = 0;
            body.BeginAnimation(UIElement.OpacityProperty, null);
            body.Opacity = 1;
            body.RenderTransform = Transform.Identity;
        };
        translate.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        body.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private void StartPlaylistMorph(ImageSource snapshot, Rect fromRect, Rect toRect, TimeSpan duration, bool reverse, double fromRadius, double toRadius)
    {
        // Transform-only flight: the Border keeps the detail hero's natural
        // size (280x280, CornerRadius 12) and ONLY Scale+Translate animate.
        // No Width/Height layout passes and no per-frame corner loop: the
        // rendered corner radius scales proportionally with the tile (12 at
        // detail size, ~2 at card size) and lands exactly at 12/idle with no
        // snap. RenderTransformOrigin is pinned to (0,0) so scale+translate
        // map the natural rect exactly onto fromRect -> toRect.
        long gen = _playlistHeroGen;
        UpdateHeroOverlayClip();
        ArtistTransitionGrid.Clip = null;
        ArtistTransitionGrid.Visibility = Visibility.Collapsed;
        ArtistTransitionOverlay.Opacity = 1.0;
        ArtistTransitionOverlay.Visibility = Visibility.Visible;

        Rect natural = reverse ? fromRect : toRect;
        var scale = PlaylistMorphScale;
        var translate = PlaylistMorphTranslate;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        translate.BeginAnimation(TranslateTransform.XProperty, null);
        translate.BeginAnimation(TranslateTransform.YProperty, null);
        PlaylistMorphBorder.RenderTransformOrigin = new Point(0, 0);
        PlaylistMorphBorder.Visibility = Visibility.Visible;
        PlaylistMorphBorder.Opacity = 1.0;
        PlaylistMorphScrim.Opacity = 0;
        _playlistMorphLandDim = 0;
        _playlistMorphLandFraction = 1;
        PlaylistMorphBorder.Width = natural.Width;
        PlaylistMorphBorder.Height = natural.Height;
        PlaylistMorphBorder.CornerRadius = new CornerRadius(12);
        Canvas.SetLeft(PlaylistMorphBorder, natural.X);
        Canvas.SetTop(PlaylistMorphBorder, natural.Y);
        PlaylistMorphGlyph.Width = natural.Width * (18.0 / 42.0);
        PlaylistMorphGlyph.Height = natural.Width * (18.0 / 42.0);

        double sx0 = natural.Width > 0 ? fromRect.Width / natural.Width : 1;
        double sy0 = natural.Height > 0 ? fromRect.Height / natural.Height : 1;
        double sx1 = natural.Width > 0 ? toRect.Width / natural.Width : 1;
        double sy1 = natural.Height > 0 ? toRect.Height / natural.Height : 1;
        double tx0 = fromRect.X - natural.X;
        double ty0 = fromRect.Y - natural.Y;
        double tx1 = toRect.X - natural.X;
        double ty1 = toRect.Y - natural.Y;
        scale.ScaleX = sx0;
        scale.ScaleY = sy0;
        _playlistMorphFromScaleX = sx0;
        _playlistMorphToScaleX = sx1;
        _playlistMorphFromRadius = fromRadius;
        _playlistMorphToRadius = toRadius;
        _playlistMorphFromRect = fromRect;
        _playlistMorphToRect = toRect;
        _playlistMorphDurationMs = duration.TotalMilliseconds;
        _playlistMorphTrackingGen = gen;
        _playlistMorphLostAtT = -1;
        PlaylistMorphBorder.CornerRadius = new CornerRadius(fromRadius / Math.Max(sx0, 0.05));
        CompositionTarget.Rendering -= OnPlaylistMorphRendering;
        CompositionTarget.Rendering -= OnPlaylistMorphTrackingRendering;
        translate.X = tx0;
        translate.Y = ty0;

        if (reverse && _playlistMorphLiveTarget != null)
        {
            // Live tracking: drive scale/translate/radius per frame from the
            // moving target card so scrolling mid-return stays landed.
            // Transforms are cached and refreshed only when the target's
            // layout version changes — a sidebar toggle mid-flight bumps it
            // (layout passes during the pane animation) and the next frame
            // re-aims at the new rect with no UpdateLayout/tree-walk stalls.
            StopPlaylistMorphTrackingCache();
            _playlistMorphTrackingWatch.Restart();
            var morphTrack = _playlistMorphLiveTarget;
            _morphLayoutHandler = (_, _) => _morphLayoutVersion++;
            morphTrack.LayoutUpdated += _morphLayoutHandler;
            CompositionTarget.Rendering += OnPlaylistMorphTrackingRendering;
            return;
        }

        CompositionTarget.Rendering += OnPlaylistMorphRendering;
        var sx = MotionTokens.SplineAnimation(sx0, sx1, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        var sy = MotionTokens.SplineAnimation(sy0, sy1, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        var tx = MotionTokens.SplineAnimation(tx0, tx1, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        var ty = MotionTokens.SplineAnimation(ty0, ty1, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        ty.Completed += (_, _) =>
        {
            if (gen != _playlistHeroGen) return;
            if (reverse) CleanupPlaylistHeroAfterReverse(); else CleanupPlaylistHeroAfterForward();
        };
        Timeline.SetDesiredFrameRate(sx, 120);
        Timeline.SetDesiredFrameRate(sy, 120);
        Timeline.SetDesiredFrameRate(tx, 120);
        Timeline.SetDesiredFrameRate(ty, 120);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, sx, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, sy, HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(TranslateTransform.XProperty, tx, HandoffBehavior.SnapshotAndReplace);
        translate.BeginAnimation(TranslateTransform.YProperty, ty, HandoffBehavior.SnapshotAndReplace);
    }

    // Corner-radius compensation driven from CompositionTarget.Rendering.
    // (ScaleTransform.Changed is Freezable.Changed: mutating a DP from inside
    // it re-enters WPF's animation pass and crashes. Rendering fires outside
    // the animation evaluation, so reading the animated ScaleX and updating
    // CornerRadius there is safe.) Guarded: visibility check, change
    // threshold, clamped scale/radius, full try/catch.
    private void OnPlaylistMorphRendering(object? sender, EventArgs e)
    {
        try
        {
            if (PlaylistMorphBorder.Visibility != Visibility.Visible) return;
            double scaleX = Math.Clamp(PlaylistMorphScale.ScaleX, 0.05, 2.0);
            double denominator = _playlistMorphToScaleX - _playlistMorphFromScaleX;
            double t = Math.Abs(denominator) > 0.0001
                ? Math.Clamp((scaleX - _playlistMorphFromScaleX) / denominator, 0.0, 1.0)
                : 1.0;
            double visualRadius = _playlistMorphFromRadius
                + (_playlistMorphToRadius - _playlistMorphFromRadius) * t;
            double compensatedRadius = Math.Clamp(visualRadius / scaleX, 0.0, 140.0);
            if (Math.Abs(PlaylistMorphBorder.CornerRadius.TopLeft - compensatedRadius) > 0.05)
                PlaylistMorphBorder.CornerRadius = new CornerRadius(compensatedRadius);
            PlaylistMorphScrim.CornerRadius = PlaylistMorphBorder.CornerRadius;
            if (t >= 1.0)
                CompositionTarget.Rendering -= OnPlaylistMorphRendering;
        }
        catch { }
    }

    private void OnPlaylistMorphTrackingRendering(object? sender, EventArgs e)
    {
        try
        {
            var track = _playlistMorphLiveTarget;
            if (track == null || PlaylistMorphBorder.Visibility != Visibility.Visible)
            {
                CompositionTarget.Rendering -= OnPlaylistMorphTrackingRendering;
                return;
            }
            double t = Math.Clamp(_playlistMorphTrackingWatch.Elapsed.TotalMilliseconds / Math.Max(1, _playlistMorphDurationMs), 0.0, 1.0);
            double eased = EvalCubicBezier(t, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            bool lost = false;
            double viewportFraction = 1.0;
            if (track.IsLoaded && track.ActualWidth > 0 && track.IsVisible)
            {
                try
                {
                    var (measured, viewport) = MeasurePlaylistMorphTracked(track);
                    viewportFraction = HeroViewportOverlapFraction(measured, viewport);
                    if (viewportFraction <= 0) lost = true;
                    else _playlistMorphToRect = measured;
                }
                catch { lost = true; }
            }
            else lost = true;
            if (lost && _playlistMorphLostAtT < 0) _playlistMorphLostAtT = t;
            double occlusionFactor = 1.0 - viewportFraction;
            double approach = SmoothStep(0.35, 1.0, eased);
            double dimAmount = occlusionFactor * 0.48 * approach;
            double playlistOpacity = 1.0;
            if (_playlistMorphLostAtT >= 0)
            {
                double remaining = Math.Max(0.05, 1.0 - _playlistMorphLostAtT);
                double lostProgress = Math.Clamp((t - _playlistMorphLostAtT) / remaining, 0.0, 1.0);
                playlistOpacity = Math.Clamp(1.0 - lostProgress, 0.0, 1.0);
                dimAmount = Math.Max(dimAmount, lostProgress * 0.65);
            }
            _playlistMorphLandDim = dimAmount;
            _playlistMorphLandFraction = viewportFraction;
            PlaylistMorphBorder.Opacity = playlistOpacity;
            PlaylistMorphScrim.Opacity = dimAmount;

            Rect from = _playlistMorphFromRect;
            Rect to = _playlistMorphToRect;
            double curX = from.X + (to.X - from.X) * eased;
            double curY = from.Y + (to.Y - from.Y) * eased;
            double curW = from.Width + (to.Width - from.Width) * eased;
            double curH = from.Height + (to.Height - from.Height) * eased;
            double scaleX = Math.Clamp(from.Width > 0 ? curW / from.Width : 1.0, 0.05, 2.0);
            double scaleY = Math.Clamp(from.Height > 0 ? curH / from.Height : 1.0, 0.05, 2.0);
            PlaylistMorphScale.ScaleX = scaleX;
            PlaylistMorphScale.ScaleY = scaleY;
            PlaylistMorphTranslate.X = curX - from.X;
            PlaylistMorphTranslate.Y = curY - from.Y;
            double visualRadius = _playlistMorphFromRadius
                + (_playlistMorphToRadius - _playlistMorphFromRadius) * eased;
            double compensatedRadius = Math.Clamp(visualRadius / Math.Max(scaleX, 0.05), 0.0, 140.0);
            if (Math.Abs(PlaylistMorphBorder.CornerRadius.TopLeft - compensatedRadius) > 0.05)
                PlaylistMorphBorder.CornerRadius = new CornerRadius(compensatedRadius);
            PlaylistMorphScrim.CornerRadius = PlaylistMorphBorder.CornerRadius;

            if (t >= 1.0)
            {
                CompositionTarget.Rendering -= OnPlaylistMorphTrackingRendering;
                StopPlaylistMorphTrackingCache();
                PlaylistMorphBorder.Opacity = 1.0;
                if (_playlistMorphTrackingGen != _playlistHeroGen) return;
                CleanupPlaylistHeroAfterReverse();
                if (_playlistMorphLandDim > 0.02 && _playlistMorphLandFraction > 0.05)
                    RecoverLandedArtworkDim(track, _playlistMorphLandDim);
            }
        }
        catch { }
    }

    // Cached target/viewport transforms for playlist morph tracking. The
    // cache is rebuilt only when the target's LayoutUpdated version changes
    // (scroll arrange, sidebar toggle mid-flight), so steady-state frames
    // pay a single Matrix multiply — no UpdateLayout, no ancestor walks.
    private (Rect Measured, Rect Viewport) MeasurePlaylistMorphTracked(FrameworkElement track)
    {
        var parent = OverlayParentVisual;
        if (_morphCachedLayoutVersion != _morphLayoutVersion || _morphTrackTransform == null)
        {
            _morphTrackTransform = track.TransformToAncestor(parent);
            _morphOverlayTransform = ArtistTransitionOverlay.TransformToAncestor(parent);
            _morphViewportScroller = FindAncestor<ScrollViewer>(track);
            _morphViewportTransform = _morphViewportScroller?.TransformToAncestor(parent);
            _morphCachedLayoutVersion = _morphLayoutVersion;
        }
        var origin = _morphOverlayTransform!.Transform(new Point(0, 0));
        var rect = _morphTrackTransform!.TransformBounds(new Rect(0, 0, track.ActualWidth, track.ActualHeight));
        var measured = new Rect(rect.X - origin.X, rect.Y - origin.Y, rect.Width, rect.Height);
        Rect viewport;
        if (_morphViewportScroller is { ActualWidth: > 0, ActualHeight: > 0 } scroller && _morphViewportTransform != null)
        {
            var vr = _morphViewportTransform.TransformBounds(new Rect(0, 0, scroller.ActualWidth, scroller.ActualHeight));
            viewport = new Rect(vr.X - origin.X, vr.Y - origin.Y, vr.Width, vr.Height);
        }
        else
        {
            viewport = new Rect(-10000, -10000, 20000, 20000);
        }
        return (measured, viewport);
    }

    private void StopPlaylistMorphTrackingCache()
    {
        if (_morphLayoutHandler != null && _playlistMorphLiveTarget != null)
        {
            try { _playlistMorphLiveTarget.LayoutUpdated -= _morphLayoutHandler; } catch { }
        }
        _morphLayoutHandler = null;
        _morphTrackTransform = null;
        _morphViewportTransform = null;
        _morphOverlayTransform = null;
        _morphViewportScroller = null;
        _morphCachedLayoutVersion = -1;
    }

    private void ResetPlaylistMorphVisual()
    {
        CompositionTarget.Rendering -= OnPlaylistMorphRendering;
        CompositionTarget.Rendering -= OnPlaylistMorphTrackingRendering;
        StopPlaylistMorphTrackingCache();
        _playlistMorphLiveTarget = null;
        _playlistMorphLostAtT = -1;
        _playlistMorphLandDim = 0;
        _playlistMorphLandFraction = 1;
        PlaylistMorphScrim.Opacity = 0;
        PlaylistMorphBorder.BeginAnimation(FrameworkElement.WidthProperty, null);
        PlaylistMorphBorder.BeginAnimation(FrameworkElement.HeightProperty, null);
        PlaylistMorphBorder.BeginAnimation(Canvas.LeftProperty, null);
        PlaylistMorphBorder.BeginAnimation(Canvas.TopProperty, null);
        PlaylistMorphScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PlaylistMorphScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PlaylistMorphScale.ScaleX = 1;
        PlaylistMorphScale.ScaleY = 1;
        PlaylistMorphTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        PlaylistMorphTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        PlaylistMorphTranslate.X = 0;
        PlaylistMorphTranslate.Y = 0;
        PlaylistMorphBorder.CornerRadius = new CornerRadius(10);
        PlaylistMorphBorder.Visibility = Visibility.Collapsed;
        ArtistTransitionGrid.Visibility = Visibility.Visible;
        ArtistTransitionGrid.Clip = null;
        ArtistTransitionScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ArtistTransitionScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ArtistTransitionScale.ScaleX = 1;
        ArtistTransitionScale.ScaleY = 1;
        ArtistTransitionTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ArtistTransitionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ArtistTransitionTranslate.X = 0;
        ArtistTransitionTranslate.Y = 0;
        ArtistTransitionOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
        ArtistTransitionOverlay.Opacity = 1;
    }

private void ResetPlaylistDetailBody()
    {
        if (PlaylistDetailView == null) return;
        var body = VisualTreeHelper.GetChildrenCount(PlaylistDetailView) > 0
            ? VisualTreeHelper.GetChild(PlaylistDetailView, 0) as FrameworkElement
            : null;
        if (body != null)
        {
            body.BeginAnimation(UIElement.OpacityProperty, null);
            body.Opacity = 1;
            body.RenderTransform = Transform.Identity;
        }
        PlaylistDetailView.BeginAnimation(UIElement.OpacityProperty, null);
        PlaylistDetailView.Opacity = 1;
        PlaylistDetailView.RenderTransform = Transform.Identity;
        PlaylistDetailView.IsHitTestVisible = true;
    }

    private void CleanupPlaylistHeroAfterForward(bool restoreCard = true)
    {
        ResetPlaylistMorphVisual();
        ResetPlaylistDetailBody();
        if (PlaylistDetailArtBorder != null)
        {
            PlaylistDetailArtBorder.BeginAnimation(UIElement.OpacityProperty, null);
            PlaylistDetailArtBorder.Opacity = 1;
        }
        RestorePlaylistHeroSource();
        if (restoreCard) RestorePlaylistMorphCard();
    }

    private void CleanupPlaylistHeroAfterReverse()
    {
        CleanupPlaylistHeroAfterForward(restoreCard: false);
        PlayPlaylistCardLandingSettle();
        _playlistHeroEntered = false;
        _playlistOpenedFromPopup = false;
        _playlistHeroId = -1;
    }

    private void CleanupPlaylistHero(bool restoreDetailArt)
    {
        _playlistHeroGen++;
        ResetPlaylistMorphVisual();
        ResetPlaylistDetailBody();
        if (restoreDetailArt && PlaylistDetailArtBorder != null)
        {
            PlaylistDetailArtBorder.BeginAnimation(UIElement.OpacityProperty, null);
            PlaylistDetailArtBorder.Opacity = 1;
        }
        RestorePlaylistHeroSource();
        RestorePlaylistMorphCard();
        _playlistHeroEntered = false;
        _playlistOpenedFromPopup = false;
        _playlistHeroId = -1;
    }

    private void RestorePlaylistHeroSource()
    {
        if (_playlistHeroSourceTile != null)
        {
            _playlistHeroSourceTile.BeginAnimation(UIElement.OpacityProperty, null);
            _playlistHeroSourceTile.Opacity = 1;
            _playlistHeroSourceTile = null;
        }
        if (_playlistHeroSourceRight != null)
        {
            _playlistHeroSourceRight.BeginAnimation(UIElement.OpacityProperty, null);
            _playlistHeroSourceRight.Opacity = 1;
            _playlistHeroSourceRight.RenderTransform = Transform.Identity;
            _playlistHeroSourceRight = null;
        }
    }

    private static System.Windows.Media.ImageSource? CapturePlaylistTile(FrameworkElement tile, double targetSize)
    {
        if (tile.ActualWidth <= 0 || tile.ActualHeight <= 0) return null;
        int size = Math.Max(1, (int)Math.Round(targetSize));
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(size, size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
        var dv = new DrawingVisual();
        var brush = new VisualBrush(tile) { Stretch = Stretch.Fill };
        using (var ctx = dv.RenderOpen())
            ctx.DrawRectangle(brush, null, new Rect(0, 0, size, size));
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private Rect RectInOverlay(FrameworkElement element)
    {
        // ArtistTransitionOverlay is NOT an ancestor of the cards (it sits at
        // the shared parent level, above the popup). TransformToAncestor it
        // would throw and silently kill every morph. Measure against the
        // common parent instead, then subtract the overlay's own origin
        // (zero when stretched full-size, computed for safety).
        var parent = OverlayParentVisual;
        var rect = element.TransformToAncestor(parent)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        var origin = ArtistTransitionOverlay.TransformToAncestor(parent).Transform(new Point(0, 0));
        return new Rect(rect.X - origin.X, rect.Y - origin.Y, rect.Width, rect.Height);
    }

    // Home playlist cards scale to 1.03 on hover. The render transform is
    // baked into TransformToAncestor, so a card that is still hovered when
    // the flight starts would be measured inflated. Stop the running scale
    // animations and pin the base value at 1 before measuring.
    private static void ResetHomeCardHoverScale(FrameworkElement card)
    {
        try
        {
            if (card.RenderTransform is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
            }
            if (card.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            }
            // The Home hover scale now lives on the sibling background layer
            // (CardBackground), not the card root: reset it there too so the
            // hero measurement never sees an inflated card.
            if (FindNamedDescendant(card, "CardBackground") is { } background)
            {
                if (background.RenderTransform is ScaleTransform backgroundScale)
                {
                    backgroundScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    backgroundScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    backgroundScale.ScaleX = 1;
                    backgroundScale.ScaleY = 1;
                }
                if (background.RenderTransform is TranslateTransform backgroundTranslate)
                {
                    backgroundTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                    backgroundTranslate.Y = 0;
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Detached/read-only transform: measurement falls back unchanged.
        }
    }

    private void SuppressHomeEntranceTransforms()
    {
        if (HomePageHost != null)
        {
            HomePageHost.RenderTransform = Transform.Identity;
            HomePageHost.BeginAnimation(UIElement.OpacityProperty, null);
            HomePageHost.Opacity = 1;
        }
        if (ContentGrid != null)
        {
            ContentGrid.RenderTransform = Transform.Identity;
            ContentGrid.BeginAnimation(UIElement.OpacityProperty, null);
            ContentGrid.Opacity = 1;
        }
    }

    private static Rect RectRelativeTo(FrameworkElement element, Visual ancestor)
    {
        var bounds = element.TransformToAncestor(ancestor)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        return bounds;
    }

    private Point ContentOriginInOverlay()
    {
        try { return ContentGrid.TransformToAncestor(ArtistTransitionOverlay.Parent as Visual).Transform(new Point(0, 0)); }
        catch { return new Point(0, 0); }
    }

    private Visual OverlayParentVisual => (Visual)ArtistTransitionOverlay.Parent;


    private static FrameworkElement? FindPlaylistArtTile(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Border border && border.Child is System.Windows.Shapes.Path
                && border.ActualWidth > 5 && border.ActualHeight > 5
                && Math.Abs(border.ActualWidth - border.ActualHeight) < 1)
                return border;
            var found = FindPlaylistArtTile(child);
            if (found != null) return found;
        }
        return null;
    }

    private static FrameworkElement? FindPlaylistRightPanel(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is FrameworkElement fe && Grid.GetColumn(fe) == 1)
                return fe;
            var found = FindPlaylistRightPanel(child);
            if (found != null) return found;
        }
        return null;
    }

    private static FrameworkElement? FindPlaylistCardById(DependencyObject root, int playlistId)
    {
        if (root is FrameworkElement fe && fe.DataContext is PlaylistViewModel pv && pv.Id == playlistId
            && fe.ActualWidth > 100 && fe.ActualHeight > 5 && fe.IsVisible)
            return fe;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindPlaylistCardById(VisualTreeHelper.GetChild(root, i), playlistId);
            if (found != null) return found;
        }
        return null;
    }


    private void PlaylistDetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (_playlistHeroEntered)
        {
            BeginPlaylistReverseHero();
            return;
        }
        if (ViewModel is { } vm)
            vm.GoBackCommand.Execute(null);
    }

    // Reverse morph: fade detail body out, restore the Playlists popup when
    // the playlist was opened from it (fading back in), GoBack to the exact
    // pre-FullPlayer view (back-stack untouched), then fly the artwork from
    // the detail square back onto its card tile. Offscreen/missing target
    // falls back to plain back navigation with all state cleaned up.
    private void LaunchPlaylistReverseMorph(ImageSource snapshot, Rect destRect, FrameworkElement card, FrameworkElement tile, long gen)
    {
        // The restored card may still carry a hover scale from the pointer
        // landing on it; clear it so the flight lands on the true resting tile.
        card.UpdateLayout();
        ResetHomeCardHoverScale(card);
        var targetRect = RectInOverlay(tile);
        _playlistHeroSourceTile = tile;
        tile.BeginAnimation(UIElement.OpacityProperty, null);
        tile.Opacity = 0;

        _playlistHeroSourceRight = FindPlaylistRightPanel(card);
        StagePlaylistCardReturn(card, gen);

        _playlistMorphLiveTarget = tile;
        StartPlaylistMorph(snapshot, destRect, targetRect, TimeSpan.FromMilliseconds(300), reverse: true, fromRadius: 16, toRadius: 10);
    }

    private void ShowPlaylistMorphTileAt(Rect rect, double radius)
    {
        ArtistTransitionGrid.Visibility = Visibility.Collapsed;
        ArtistTransitionOverlay.Opacity = 1.0;
        ArtistTransitionOverlay.Visibility = Visibility.Visible;
        PlaylistMorphBorder.BeginAnimation(FrameworkElement.WidthProperty, null);
        PlaylistMorphBorder.BeginAnimation(FrameworkElement.HeightProperty, null);
        PlaylistMorphBorder.BeginAnimation(Canvas.LeftProperty, null);
        PlaylistMorphBorder.BeginAnimation(Canvas.TopProperty, null);
        PlaylistMorphScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        PlaylistMorphScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        PlaylistMorphScale.ScaleX = 1;
        PlaylistMorphScale.ScaleY = 1;
        PlaylistMorphTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        PlaylistMorphTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        PlaylistMorphTranslate.X = 0;
        PlaylistMorphTranslate.Y = 0;
        PlaylistMorphBorder.Visibility = Visibility.Visible;
        PlaylistMorphBorder.Opacity = 1.0;
        PlaylistMorphBorder.Width = rect.Width;
        PlaylistMorphBorder.Height = rect.Height;
        PlaylistMorphBorder.CornerRadius = new CornerRadius(radius);
        Canvas.SetLeft(PlaylistMorphBorder, rect.X);
        Canvas.SetTop(PlaylistMorphBorder, rect.Y);
        double glyph = rect.Width * (18.0 / 42.0);
        PlaylistMorphGlyph.Width = glyph;
        PlaylistMorphGlyph.Height = glyph;
    }

    private void BeginPlaylistReverseHero()
    {
        long gen = _playlistHeroGen;
        try
        {
            var destTile = PlaylistDetailArtBorder;
            if (destTile == null || destTile.ActualWidth <= 0)
                throw new InvalidOperationException("playlist detail art not realized");
            var destRect = RectInOverlay(destTile);
            var snapshot = CapturePlaylistTile(destTile, destTile.ActualWidth) ?? CaptureElementToBitmap(destTile);
            if (snapshot == null) throw new InvalidOperationException("playlist detail snapshot failed");

            bool fromPopup = _playlistOpenedFromPopup;
            int playlistId = _playlistHeroId;

            // No sequential fade wait: the flight launches on this same frame;
            // the body fade-out below runs concurrently underneath it.
            var body = PlaylistDetailView != null && VisualTreeHelper.GetChildrenCount(PlaylistDetailView) > 0
                ? VisualTreeHelper.GetChild(PlaylistDetailView, 0) as FrameworkElement
                : null;
            if (body != null)
            {
                var fadeOut = MotionTokens.SplineAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(160), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
                body.BeginAnimation(UIElement.OpacityProperty, fadeOut, HandoffBehavior.SnapshotAndReplace);
            }

            // GoBack FIRST: its CloseTopmostOverlay() prologue would consume
            // this Back press by merely closing the popup if it were already
            // open, stranding CurrentView on playlist_detail (blank screen).
            // Pop to the underlying view, only then reopen the popup.
            ViewModel?.GoBackCommand.Execute(null);

            if (fromPopup && ViewModel != null)
            {
                ViewModel.ShowPlaylistsOverlay = true;
                PlaylistsOverlayGrid.Opacity = 1;
                // The popup was collapsed: its UniformGrid has generated no
                // containers yet. One synchronous layout of the items host
                // is enough for the target card to exist before measuring.
                PlaylistsPopupItems.UpdateLayout();
            }
            else
            {
                // Home entrance may still carry slide/zoom transforms; pin the
                // resting layout first so the measured target rect is final.
                SuppressHomeEntranceTransforms();
                HomePageHost?.UpdateLayout();
            }

            DependencyObject searchRoot = fromPopup ? (DependencyObject)PlaylistsOverlayGrid : ContentGrid;
            var card = playlistId >= 0 ? FindPlaylistCardById(searchRoot, playlistId) : null;
            var tile = card != null ? FindPlaylistArtTile(card) : null;
            if (card == null || tile == null || tile.ActualWidth <= 0)
            {
                CleanupPlaylistHero(restoreDetailArt: false);
                return;
            }

            if (card != null && tile != null && tile.ActualWidth > 0)
            {
                LaunchPlaylistReverseMorph(snapshot, destRect, card, tile, gen);
                return;
            }

            // Popup containers generate asynchronously on first show: hold the
            // flying tile at the detail rect (no flicker gap) and retry the
            // measurement at Loaded priority once layout has realized cards.
            ShowPlaylistMorphTileAt(destRect, 12);
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
            {
                if (gen != _playlistHeroGen) return;
                if (!fromPopup)
                {
                    SuppressHomeEntranceTransforms();
                    HomePageHost?.UpdateLayout();
                }
                PlaylistsOverlayGrid.UpdateLayout();
                PlaylistsPopupItems.UpdateLayout();
                var retryCard = playlistId >= 0 ? FindPlaylistCardById(searchRoot, playlistId) : null;
                var retryTile = retryCard != null ? FindPlaylistArtTile(retryCard) : null;
                if (retryCard == null || retryTile == null || retryTile.ActualWidth <= 0)
                {
                    CleanupPlaylistHero(restoreDetailArt: false);
                    return;
                }
                LaunchPlaylistReverseMorph(snapshot, destRect, retryCard, retryTile, gen);
            }));
            return;
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"PlaylistHero reverse fallback: {ex.Message}");
            bool wasFromPopup = _playlistOpenedFromPopup;
            CleanupPlaylistHero(restoreDetailArt: false);
            ViewModel?.GoBackCommand.Execute(null);
            if (wasFromPopup && ViewModel != null)
            {
                ViewModel.ShowPlaylistsOverlay = true;
                PlaylistsPopupItems.UpdateLayout();
            }
        }
    }

    private System.ComponentModel.ICollectionView? _playlistAddSongsView;

    private async void PlaylistDetailAddSongs_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { CurrentPlaylistId: > 0 } viewModel) return;

        var availableTracks = await viewModel.GetPlaylistDetailAddableTracksAsync();
        if (availableTracks.Count == 0)
        {
            viewModel.ShowStatusBar("No library songs are available to add.");
            return;
        }

        _playlistAddSongsView = System.Windows.Data.CollectionViewSource.GetDefaultView(availableTracks);
        _playlistAddSongsView.Filter = null;
        PlaylistAddSongsList.ItemsSource = _playlistAddSongsView;
        PlaylistAddSongsList.SelectedItems.Clear();
        PlaylistAddSongsSearch.Text = string.Empty;
        PlaylistAddSongsSearchHint.Visibility = Visibility.Visible;
        UpdatePlaylistAddSongsCount();
        PlaylistAddSongsOverlay.Visibility = Visibility.Visible;
        PlaylistAddSongsSearch.Focus();
    }

    private void HidePlaylistAddSongsOverlay()
    {
        PlaylistAddSongsOverlay.Visibility = Visibility.Collapsed;
        PlaylistAddSongsList.SelectedItems.Clear();
        PlaylistAddSongsList.ItemsSource = null;
        _playlistAddSongsView = null;
        UpdatePlaylistAddSongsCount();
    }

    private void UpdatePlaylistAddSongsCount()
    {
        int selected = PlaylistAddSongsList.SelectedItems.Count;
        int total = _playlistAddSongsView?.Cast<object>().Count() ?? 0;
        PlaylistAddSongsCount.Text = $"{selected} of {total} selected";
        PlaylistAddSongsAddButton.IsEnabled = selected > 0;
    }

    private void PlaylistAddSongsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => UpdatePlaylistAddSongsCount();

    private void PlaylistAddSongsSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        string query = PlaylistAddSongsSearch.Text.Trim();
        PlaylistAddSongsSearchHint.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_playlistAddSongsView is null) return;

        // Drop selections that may become hidden by the new filter.
        PlaylistAddSongsList.SelectedItems.Clear();
        _playlistAddSongsView.Filter = query.Length == 0 ? null : item =>
        {
            if (item is not MusicTrack track) return false;
            static bool Has(string? text, string needle) =>
                !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.OrdinalIgnoreCase);
            return Has(track.Title, query) || Has(track.Artist, query) || Has(track.Album, query);
        };
        UpdatePlaylistAddSongsCount();
    }

    private void PlaylistAddSongsAdd_Click(object sender, RoutedEventArgs e)
    {
        var selected = PlaylistAddSongsList.SelectedItems.OfType<MusicTrack>().ToList();
        if (selected.Count == 0) return;
        ViewModel?.AddTracksToCurrentPlaylist(selected);
        HidePlaylistAddSongsOverlay();
    }

    private void PlaylistAddSongsClose_Click(object sender, RoutedEventArgs e)
        => HidePlaylistAddSongsOverlay();

    private void PlaylistAddSongsBackdrop_Click(object sender, MouseButtonEventArgs e)
        => HidePlaylistAddSongsOverlay();

    private void PlaylistDetailTrack_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
            ViewModel?.PlayTrackCommand.Execute(dataContext);
    }

    private void PlaylistDetailContextPlay_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.PlayTrackCommand.Execute(track);
    }

    private void PlaylistDetailContextRemove_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.RemoveTrackFromPlaylistCommand.Execute(track);
    }

    private void TrackContextPlay_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.PlayTrackCommand.Execute(track);
    }

    private void TrackContextPlayNext_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.PlayNextCommand.Execute(track);
    }

    private void TrackContextAddToQueue_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.AddToQueueCommand.Execute(track);
    }

    private void TrackContextFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.ToggleFavoriteForTrack(track);
    }

    private static T? GetContextMenuDataContext<T>(object sender) where T : class
    {
        if (sender is not MenuItem menuItem) return null;
        var contextMenu = menuItem.Parent as ContextMenu
            ?? ItemsControl.ItemsControlFromItemContainer(menuItem) as ContextMenu;
        return (contextMenu?.PlacementTarget as FrameworkElement)?.DataContext as T;
    }




    private void SidebarBackButton_Click(object sender, RoutedEventArgs e)
    {
        MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation(ViewModel?.CurrentView ?? "unknown", "back", "Back");
        switch (ViewModel?.CurrentView)
        {
            case "artist_detail":
                ArtistDetailBack_Click(sender, e);
                break;
            case "album_detail":
                AlbumDetailBack_Click(sender, e);
                break;
            case "genre_detail":
                GenreDetailBack_Click(sender, e);
                break;
            case "playlist_detail":
                PlaylistDetailBack_Click(sender, e);
                break;
            case "theme_edit":
                ViewModel?.CancelThemeEditCommand.Execute(null);
                break;
            default:
                ViewModel?.GoBackCommand.Execute(null);
                break;
        }
    }

    private void GenreDetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is { } vm)
            vm.GoBackCommand.Execute(null);
    }

    private void GenreDetailTrack_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
            ViewModel?.PlayTrackCommand.Execute(dataContext);
    }

    private void GenreDetailContextPlay_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuDataContext<MusicTrack>(sender) is { } track)
            ViewModel?.PlayTrackCommand.Execute(track);
    }

    private void AddGenreToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null && ViewModel.GenreDetailTracks.Count > 0)
        {
            ViewModel.PendingTracksToAdd = ViewModel.GenreDetailTracks.ToList();
            ViewModel.OpenPlaylistSelectCommand.Execute(null);
        }
    }


    private void AlbumCover_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        void ApplyClip()
        {
            if (fe.ActualWidth <= 0 || fe.ActualHeight <= 0) return;
            var rect = new Rect(0, 0, fe.ActualWidth, fe.ActualHeight);
            if (fe.Clip is RectangleGeometry clip)
            {
                // Reuse the existing geometry (mirrors CircleClip): a fresh
                // RectangleGeometry per SizeChanged allocates and re-invalidates
                // the clip even when the size did not actually move.
                if (clip.Rect != rect) clip.Rect = rect;
                return;
            }
            fe.Clip = new RectangleGeometry(rect, 12, 12);
        }
        ApplyClip();
        if (!Equals(fe.Tag, "album-cover-clip"))
        {
            fe.Tag = "album-cover-clip";
            fe.SizeChanged += (_, _) => ApplyClip();
        }
    }

    // Unified library-card hover: root scale 1.03 / 0.985 / 1.0 plus glass
    // brightening. Text stays crisp (Ideal formatting, no cache/effect).
    private void LibraryCard_MouseEnter(object sender, MouseEventArgs e)
    {
        // Cards sweep under a stationary cursor while scrolling; starting a
        // hover scale/glow animation for each one they cross only forces
        // per-frame re-renders mid-burst. Leave still resets unconditionally,
        // so a card hovered before the burst cannot get stuck scaled.
        if (AlbumArtLoader.ScrollingActive) return;
        if (sender is not FrameworkElement fe) return;
        Panel.SetZIndex(fe, 10);
        AnimateLibraryCardScale(fe, 1.03);
        AnimateLibraryCardGlow(fe, hovered: true);
    }

    private void LibraryCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        Panel.SetZIndex(fe, 0);
        AnimateLibraryCardScale(fe, 1.0);
        AnimateLibraryCardGlow(fe, hovered: false);
    }

    private void LibraryCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        Panel.SetZIndex(fe, 10);
        AnimateLibraryCardScale(fe, 0.985);
    }

    private void LibraryCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        AnimateLibraryCardScale(fe, fe.IsMouseOver ? 1.03 : 1.0);
    }

    private static IEnumerable<FrameworkElement> GetCardScaleLayers(FrameworkElement card)
    {
        if (FindNamedDescendant(card, "CardBackground") is { } background)
            yield return background;
        if (FindNamedDescendant(card, "CardArtwork") is { } artwork)
            yield return artwork;
    }

    // Unified hover scale on the card ROOT (1.03 hover / 0.985 press / 1.0
    // leave) with RenderTransformOrigin 0.5,0.5. No DropShadowEffect and no
    // BitmapCache on the root; the leave animation snaps to exact 1.0 so
    // text returns razor-sharp with no residual fractional scale.
    private static void AnimateLibraryCardScale(FrameworkElement element, double target)
    {
        try
        {
            if (element.RenderTransform is not ScaleTransform scale)
            {
                element.RenderTransform = scale = new ScaleTransform(1, 1);
                element.RenderTransformOrigin = new Point(0.5, 0.5);
            }
            element.CacheMode = null;
            var duration = TimeSpan.FromMilliseconds(200);
            var animX = MotionTokens.SplineAnimation(scale.ScaleX, target, duration, 0.22, 1.0, 0.36, 1.0);
            var animY = MotionTokens.SplineAnimation(scale.ScaleY, target, duration, 0.22, 1.0, 0.36, 1.0);
            if (Math.Abs(target - 1.0) < 0.001)
            {
                // Exact snap on leave: never leave a residual 0.9999/1.0001.
                animX.Completed += (_, _) => SnapScaleToIdentity(scale);
                animY.Completed += (_, _) => SnapScaleToIdentity(scale);
            }
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, animX, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, animY, HandoffBehavior.SnapshotAndReplace);
        }
        catch { }
    }

    private static void SnapScaleToIdentity(ScaleTransform scale)
    {
        try
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
        catch (InvalidOperationException) { }
    }

    private static readonly Brush LibraryCardHoverBorderBrush = CreateHoverBorderGradient();
    private static readonly Brush LibraryCardHoverBackgroundBrush = CreateHoverBackground();

    private static Brush CreateHoverBorderGradient()
    {
        var brush = new LinearGradientBrush(
            Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF),
            Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF),
            new Point(0.5, 0),
            new Point(0.5, 1));
        brush.Freeze();
        return brush;
    }

    private static Brush CreateHoverBackground()
    {
        var brush = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
        brush.Freeze();
        return brush;
    }

    private static void AnimateLibraryCardGlow(FrameworkElement element, bool hovered)
    {
        if (element is not Border border) return;
        try
        {
            // Glow the named background sibling when present (its brushes are
            // the card surface); the root Border is now a transparent host.
            var surface = FindNamedDescendant(border, "CardBackground") as Border ?? border;
            if (surface.Tag is not ValueTuple<Brush, Brush> originals)
            {
                // Cards without a filled surface (artist/album covers) have no
                // glass border to glow; only bail when the background is absent.
                if (surface.Background is not SolidColorBrush) return;
                originals = (surface.BorderBrush, surface.Background);
                surface.Tag = originals;
            }
            if (hovered)
            {
                surface.BorderBrush = LibraryCardHoverBorderBrush;
                surface.Background = LibraryCardHoverBackgroundBrush;
            }
            else
            {
                surface.BorderBrush = originals.Item1;
                surface.Background = originals.Item2;
            }
        }
        catch { }
    }

    private static void ResetLibraryCardHoverScale(FrameworkElement? card)
    {
        if (card == null) return;
        try
        {
            if (card.RenderTransform is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
            }
            // Hover is now a TranslateTransform lift: reset it to exact 0.
            if (card.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            }
            // A bitmap cache on a text-bearing card blurs its text; never
            // leave one behind from any hover/flight path.
            card.CacheMode = null;
            foreach (var layer in GetCardScaleLayers(card))
            {
                if (layer.RenderTransform is ScaleTransform layerScale)
                {
                    layerScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    layerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    layerScale.ScaleX = 1;
                    layerScale.ScaleY = 1;
                }
                layer.CacheMode = null;
            }
            Panel.SetZIndex(card, 0);
        }
        catch { }
    }


    private readonly List<FrameworkElement> _activeFlipContainers = new();
    private readonly Dictionary<FrameworkElement, (double Dx, double Dy, double Sx, double Sy)> _activeFlipFlights = new();
    private long _activeFlipStartTicks;
    private ItemsControl? _activeFlipItemsControl;
    private static readonly CubicEase FlipEase = CreateFrozenFlipEase();

    private static CubicEase CreateFrozenFlipEase()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ease.Freeze();
        return ease;
    }

    private static IEnumerable<VirtualizingBalancedPanel> CollectBalancedPanels(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is VirtualizingBalancedPanel panel) yield return panel;
            foreach (var nested in CollectBalancedPanels(child)) yield return nested;
        }
    }

    private void AttachGridTransitions()
    {
        foreach (var scroller in new[] { SongsGridScroller, FoldersScroll, FoldersPageScroll, FolderDetailGridScroll, ArtistsSearchScroll, AlbumsScroll, GenresScroll })
        {
            if (scroller == null) continue;
            scroller.SizeChanged += (_, _) =>
            {
                if (_sidebarAnimInProgress || !scroller.IsVisible) return;
                var items = FindVisualChild<ItemsControl>(scroller);
                var panel = items != null ? FindVisualChild<VirtualizingBalancedPanel>(items) : null;
                if (items == null || panel == null) return;
                ScheduleTrackGridResizeFlip(scroller, items, panel);
            };
        }
    }

    private (ScrollViewer? Scroller, ItemsControl? Items, VirtualizingBalancedPanel? Panel, bool IsTrackGroup) FindActiveCollectionGrid()
    {
        foreach (var scroller in new[] { SongsGridScroller, FoldersScroll, FoldersPageScroll, FolderDetailGridScroll })
        {
            if (scroller != null && scroller.IsVisible)
            {
                var items = FindVisualChild<ItemsControl>(scroller);
                var panel = items != null ? FindVisualChild<VirtualizingBalancedPanel>(items) : null;
                if (items != null && panel != null)
                    return (scroller, items, panel, true);
            }
        }
        foreach (var scroller in new[] { ArtistsSearchScroll, AlbumsScroll, GenresScroll })
        {
            if (scroller != null && scroller.IsVisible)
            {
                var items = FindVisualChild<ItemsControl>(scroller);
                var panel = items != null ? FindVisualChild<VirtualizingBalancedPanel>(items) : null;
                if (items != null && panel != null)
                    return (scroller, items, panel, false);
            }
        }
        return (null, null, null, false);
    }

    private double ResolveCollectionTargetAvailableWidth(ScrollViewer scroller, double targetColW, out double targetOuterWidth)
    {
        double itemsChrome = 0d;
        if (FindVisualChild<ItemsControl>(scroller) is { } items)
            itemsChrome = items.Margin.Left + items.Margin.Right + items.Padding.Left + items.Padding.Right;

        if (scroller.IsVisible && scroller.ActualWidth > 0 && SidebarColumn != null && SidebarColumn.ActualWidth > 0)
        {
            double currentViewport = scroller.ViewportWidth > 0
                ? scroller.ViewportWidth
                : Math.Max(32d, scroller.ActualWidth - scroller.Padding.Left - scroller.Padding.Right - scroller.BorderThickness.Left - scroller.BorderThickness.Right);
            double deltaColW = targetColW - SidebarColumn.ActualWidth;
            targetOuterWidth = Math.Max(32d, currentViewport - deltaColW);
            return Math.Max(32d, targetOuterWidth - itemsChrome);
        }

        double shellWidth = RootBorder?.ActualWidth ?? ActualWidth;
        double outerW = Math.Max(32d, shellWidth - targetColW);
        double scrollerChrome = scroller.Margin.Left + scroller.Margin.Right
            + scroller.Padding.Left + scroller.Padding.Right
            + scroller.BorderThickness.Left + scroller.BorderThickness.Right;
        double scrollbarInset = scroller.ComputedVerticalScrollBarVisibility == Visibility.Visible && scroller.ActualWidth > scroller.ViewportWidth
            ? Math.Max(0d, scroller.ActualWidth - scroller.ViewportWidth - scroller.Padding.Left - scroller.Padding.Right - scroller.BorderThickness.Left - scroller.BorderThickness.Right)
            : 0d;
        targetOuterWidth = Math.Max(32d, outerW - scrollerChrome - scrollbarInset);
        return Math.Max(32d, targetOuterWidth - itemsChrome);
    }

    /// <summary>Stops a card's flip clocks and removes its transform/cache.
    /// Used for containers culled outside the viewport.</summary>
    private static void ClearContainerFlipTransform(FrameworkElement container)
    {
        if (container.RenderTransform is TransformGroup group)
        {
            foreach (var child in group.Children)
            {
                if (child is ScaleTransform scale)
                {
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                }
                else if (child is TranslateTransform translate)
                {
                    translate.BeginAnimation(TranslateTransform.XProperty, null);
                    translate.BeginAnimation(TranslateTransform.YProperty, null);
                }
            }
        }
        container.RenderTransform = null;
        container.CacheMode = null;
    }

    private void ResetActiveTrackGridFlip()
    {
        foreach (var container in _activeFlipContainers)
        {
            if (container.RenderTransform is TransformGroup tg && tg.Children.Count >= 2)
            {
                if (tg.Children[0] is ScaleTransform st)
                {
                    st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    st.ScaleX = 1d;
                    st.ScaleY = 1d;
                }
                if (tg.Children[1] is TranslateTransform tt)
                {
                    tt.BeginAnimation(TranslateTransform.XProperty, null);
                    tt.BeginAnimation(TranslateTransform.YProperty, null);
                    tt.X = 0d;
                    tt.Y = 0d;
                }
            }
            container.RenderTransform = null;
            container.CacheMode = null;
        }
        _activeFlipContainers.Clear();
        _activeFlipFlights.Clear();
        _activeFlipStartTicks = 0;
        if (_activeFlipItemsControl != null)
        {
            if (!double.IsNaN(_activeFlipItemsControl.Width))
                _activeFlipItemsControl.Width = double.NaN;
            _activeFlipItemsControl.HorizontalAlignment = HorizontalAlignment.Stretch;
            _activeFlipItemsControl = null;
        }
    }

    private void ScheduleTrackGridResizeFlip(ScrollViewer scroller, ItemsControl itemsControl, VirtualizingBalancedPanel panel)
    {
        if (_sidebarAnimInProgress) return;
        // Direct pipeline: no debounce/throttle timers, no pending state.
        // StartTrackGridFlip neutralises any in-flight transforms itself, so
        // repeated size changes simply retarget one clean pass.
        double targetColW = (ViewModel?.IsDrawerOpen ?? false) ? 232d : 68d;
        StartTrackGridFlip(scroller, itemsControl, panel, targetColW);
    }

    private void StartTrackGridFlip(ScrollViewer scroller, ItemsControl itemsControl, VirtualizingBalancedPanel panel, double targetColW)
    {
        if (!scroller.IsVisible || panel.Children.Count == 0 || itemsControl.Items.Count == 0)
        {
            ResetActiveTrackGridFlip();
            return;
        }

        double targetAvailable = ResolveCollectionTargetAvailableWidth(scroller, targetColW, out double targetOuterWidth);
        if (!_sidebarAnimInProgress)
        {
            int targetCols = panel.ComputeTargetColumnCount(targetAvailable);
            int curCols = panel.CurrentColumnCount;
            if (targetCols == curCols && itemsControl.ActualWidth > 0 && Math.Abs(targetOuterWidth - itemsControl.ActualWidth) < 1.0)
            {
                ResetActiveTrackGridFlip();
                return;
            }
        }

        // ALWAYS neutralise every in-flight transform first, including
        // containers a previous capture skipped: a stale offset surviving
        // into the capture corrupts FIRST and reads as mid-page jumps and
        // cards bunching at the edges. No forced UpdateLayout yet:
        // TransformToAncestor reads live positions below. This pipeline is
        // synchronous - no generation tokens, nothing aborts mid-pass.
        ResetActiveTrackGridFlip();
        foreach (var child in panel.Children.OfType<FrameworkElement>())
            ClearContainerFlipTransform(child);

        double viewH = scroller.ViewportHeight > 0 ? scroller.ViewportHeight : scroller.ActualHeight;
        var firstRects = new List<(FrameworkElement Container, int Index, Rect FirstRect)>();
        // Scroll anchor: topmost genuinely visible item + its viewport Y.
        // After the column count changes, the pixel offset alone would clamp
        // to the shrunk extent (scrollbar jumps to bottom near the end and
        // mid-page items get recycled away). Restoring the anchor item to
        // the same viewport Y keeps the same cards realized for LAST.
        int anchorIndex = -1;
        double anchorLocalY = 0;
        foreach (var child in panel.Children.OfType<FrameworkElement>())
        {
            if (child.ActualWidth <= 0 || child.ActualHeight <= 0) continue;
            // Capture EVERY realized container - no viewport culling: the
            // panel only realizes the visible window (+cache rows) anyway.
            try
            {
                // Transforms are neutralised above, so this is the true
                // layout slot in viewport coordinates (scroll transform
                // included). Never add flight deltas on top.
                Point p = child.TransformToAncestor(scroller).Transform(new Point(0, 0));
                double curW = child.ActualWidth;
                double curH = child.ActualHeight;
                int itemIndex = itemsControl.ItemContainerGenerator.IndexFromContainer(child);
                var rect = new Rect(p.X, p.Y, curW, curH);
                firstRects.Add((child, itemIndex, rect));
                if (anchorIndex < 0 && itemIndex >= 0 && p.Y < viewH && p.Y + curH > 0)
                {
                    anchorIndex = itemIndex;
                    anchorLocalY = p.Y;
                }
            }
            catch { }
        }
        if (firstRects.Count == 0) return;

        // 2. LAST: solve and arrange at exact target width once.
        _activeFlipItemsControl = itemsControl;
        double currentViewportWidth = scroller.ViewportWidth > 0 ? scroller.ViewportWidth : scroller.ActualWidth;
        if (targetOuterWidth > currentViewportWidth)
        {
            itemsControl.HorizontalAlignment = HorizontalAlignment.Left;
            itemsControl.Width = targetOuterWidth;
        }
        else if (!double.IsNaN(itemsControl.Width))
        {
            // Release a pin left by an earlier flip: resize flips have no
            // completion callback, so a stale Width survived and the grid
            // stayed at the old column count until a sidebar settle cleared it.
            itemsControl.Width = double.NaN;
            itemsControl.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        // Register the scroll anchor BEFORE the relayout: the panel applies
        // it inside its own MeasureOverride (after Solve, under the new
        // column count), so the realized range is computed directly at the
        // anchored offset in this single pass. Scrolling after layout made
        // the first pass recycle shifting cards and re-realize them after -
        // the vanish/reappear flicker on column-count changes.
        if (anchorIndex >= 0)
            panel.SetPendingAnchorOffset(anchorIndex, anchorLocalY);
        panel.SetTransitionFrozen(false, targetAvailable, relayout: true);
        panel.InvalidateMeasure();
        panel.InvalidateArrange();
        itemsControl.UpdateLayout();
        if (_sidebarAnimInProgress)
            panel.SetTransitionFrozen(true, targetAvailable, relayout: false);
        else
            panel.SetTransitionFrozen(false, double.NaN, relayout: false);
        // One settled layout with the anchor committed before LAST is read.
        scroller.UpdateLayout();

        // 3. INVERT & PLAY: pure TransformGroup (ScaleTransform + TranslateTransform) on visible containers.
        _activeFlipStartTicks = Stopwatch.GetTimestamp();
        var duration = TimeSpan.FromMilliseconds(240);
        foreach (var (container, capturedIndex, firstRect) in firstRects)
        {
            if (container.ActualWidth <= 0 || container.ActualHeight <= 0) continue;
            // The container may have been recycled to a different item
            // during relayout: never animate a seat it no longer holds.
            if (capturedIndex >= 0
                && itemsControl.ItemContainerGenerator.IndexFromContainer(container) != capturedIndex)
                continue;
            Rect lastRect;
            try
            {
                Point p = container.TransformToAncestor(scroller).Transform(new Point(0, 0));
                lastRect = new Rect(p.X, p.Y, container.ActualWidth, container.ActualHeight);
            }
            catch { continue; }
            // Both reads must be genuine: finite, non-empty, and from the
            // exact same captured index (checked above).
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
            double dx = firstRect.X - lastRect.X;
            double dy = firstRect.Y - lastRect.Y;
            // Per-kind scale: fixed-height rectangular Track/Folder cards
            // animate ONLY ScaleX (sy = 1 always - uniform sy stretched them
            // vertically and bounced back); aspect-scaled Artist/Album/Genre
            // cards scale both axes by the exact rect ratios. Origin is pinned
            // to (0,0) below and the group is Scale-then-Translate, so dx/dy
            // from the top-left corners map 1:1 with zero drift.
            bool isFixedHeightCard =
                ReferenceEquals(scroller, SongsGridScroller)
                || ReferenceEquals(scroller, FoldersScroll)
                || ReferenceEquals(scroller, FoldersPageScroll)
                || ReferenceEquals(scroller, FolderDetailGridScroll);
            double sx = lastRect.Width > 0
                ? Math.Clamp(firstRect.Width / lastRect.Width, 0.2d, 5d)
                : 1d;
            double sy = isFixedHeightCard
                ? 1d
                : (lastRect.Height > 0 ? Math.Clamp(firstRect.Height / lastRect.Height, 0.2d, 5d) : sx);
            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && Math.Abs(sx - 1d) < 0.005 && Math.Abs(sy - 1d) < 0.005)
                continue;

            // Strict single active clock per card: stop any previous
            // scale/translate animations before installing the new group, so a
            // collapse clock can never keep finishing during the expand.
            if (container.RenderTransform is TransformGroup oldGroup)
            {
                foreach (var oldChild in oldGroup.Children)
                {
                    if (oldChild is ScaleTransform oldScale)
                    {
                        oldScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                        oldScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    }
                    else if (oldChild is TranslateTransform oldTranslate)
                    {
                        oldTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                        oldTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                    }
                }
            }

            var scale = new ScaleTransform(sx, sy);
            var translate = new TranslateTransform(dx, dy);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(translate);
            container.RenderTransformOrigin = new Point(0, 0);
            container.RenderTransform = group;
            // No BitmapCache churn: attaching/removing a cached surface on
            // every toggle was a measurable frame cost, and the cached raster
            // could lag the animated transform.

            var animX = new DoubleAnimation(dx, 0d, duration) { EasingFunction = FlipEase };
            var animY = new DoubleAnimation(dy, 0d, duration) { EasingFunction = FlipEase };
            Timeline.SetDesiredFrameRate(animX, 120);
            Timeline.SetDesiredFrameRate(animY, 120);
            animX.Freeze();
            animY.Freeze();

            translate.BeginAnimation(TranslateTransform.XProperty, animX);
            translate.BeginAnimation(TranslateTransform.YProperty, animY);
            if (Math.Abs(sx - 1d) >= 0.005)
            {
                var animSx = new DoubleAnimation(sx, 1d, duration) { EasingFunction = FlipEase };
                Timeline.SetDesiredFrameRate(animSx, 120);
                animSx.Freeze();
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, animSx);
            }
            if (Math.Abs(sy - 1d) >= 0.005)
            {
                var animSy = new DoubleAnimation(sy, 1d, duration) { EasingFunction = FlipEase };
                Timeline.SetDesiredFrameRate(animSy, 120);
                animSy.Freeze();
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, animSy);
            }
            _activeFlipContainers.Add(container);
            _activeFlipFlights[container] = (dx, dy, sx, sy);
        }

        // Newly revealed cards (column-count change wakes rows that were
        // below/above the old viewport, so they were never in First) rise
        // into place with the rest of the grid instead of popping in:
        // below-range items start one row lower, above-range one row higher,
        // both on the same 240ms ease with identity scale.
        var capturedIndices = new HashSet<int>();
        int minCaptured = int.MaxValue, maxCaptured = int.MinValue;
        foreach (var (_, capturedIndex, _) in firstRects)
        {
            if (capturedIndex < 0) continue;
            capturedIndices.Add(capturedIndex);
            minCaptured = Math.Min(minCaptured, capturedIndex);
            maxCaptured = Math.Max(maxCaptured, capturedIndex);
        }
        if (capturedIndices.Count > 0)
        {
            foreach (var container in panel.Children.OfType<FrameworkElement>())
            {
                if (container.ActualWidth <= 0 || container.ActualHeight <= 0) continue;
                int itemIndex = itemsControl.ItemContainerGenerator.IndexFromContainer(container);
                if (itemIndex < 0 || capturedIndices.Contains(itemIndex)) continue;
                bool below = itemIndex > maxCaptured;
                if (!below && itemIndex > minCaptured) continue; // inside range: captured or recycled-empty
                Rect lastRect;
                try
                {
                    Point p = container.TransformToAncestor(scroller).Transform(new Point(0, 0));
                    lastRect = new Rect(p.X, p.Y, container.ActualWidth, container.ActualHeight);
                }
                catch { continue; }
                if (lastRect.Width <= 1 || lastRect.Height <= 1
                    || !double.IsFinite(lastRect.X) || !double.IsFinite(lastRect.Y))
                    continue;
                if (viewH > 0 && (lastRect.Bottom < 0 || lastRect.Top > viewH)) continue;
                double rise = Math.Max(container.ActualHeight, 1d);
                double startDy = below ? rise : -rise;
                ClearContainerFlipTransform(container);
                var scale = new ScaleTransform(1d, 1d);
                var translate = new TranslateTransform(0d, startDy);
                var group = new TransformGroup();
                group.Children.Add(scale);
                group.Children.Add(translate);
                container.RenderTransformOrigin = new Point(0, 0);
                container.RenderTransform = group;
                var animY = new DoubleAnimation(startDy, 0d, duration) { EasingFunction = FlipEase };
                Timeline.SetDesiredFrameRate(animY, 120);
                animY.Freeze();
                translate.BeginAnimation(TranslateTransform.YProperty, animY);
                _activeFlipContainers.Add(container);
                _activeFlipFlights[container] = (0d, startDy, 1d, 1d);
            }
        }
    }

    private void ResetAllCollectionGridOpacityAndCache()
    {
        foreach (var scroller in new[] { SongsGridScroller, FoldersScroll, FoldersPageScroll, FolderDetailGridScroll, ArtistsSearchScroll, AlbumsScroll, GenresScroll })
        {
            if (scroller == null) continue;
            scroller.BeginAnimation(UIElement.OpacityProperty, null);
            scroller.Opacity = 1d;
            scroller.CacheMode = null;
            var items = FindVisualChild<ItemsControl>(scroller);
            if (items != null)
            {
                items.BeginAnimation(UIElement.OpacityProperty, null);
                items.Opacity = 1d;
                items.CacheMode = null;
            }
        }
    }

    private void ResetAllGridTransitionStates()
    {
        ResetActiveTrackGridFlip();
        ResetAllCollectionGridOpacityAndCache();
        foreach (var scroller in new[] { SongsGridScroller, FoldersScroll, FoldersPageScroll, FolderDetailGridScroll, ArtistsSearchScroll, AlbumsScroll, GenresScroll })
        {
            if (scroller == null) continue;
            var items = FindVisualChild<ItemsControl>(scroller);
            if (items != null)
            {
                if (!double.IsNaN(items.Width))
                    items.Width = double.NaN;
                items.HorizontalAlignment = HorizontalAlignment.Stretch;
                var panel = FindVisualChild<VirtualizingBalancedPanel>(items);
                panel?.SetTransitionFrozen(false, double.NaN, relayout: true);
            }
        }
    }

    private void TrackRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
            ViewModel?.PlayTrackCommand.Execute(dataContext);
    }

    /// <summary>Grid cards reuse the exact same full track menu as the list
    /// view's ⋮ button (single source: ShowTrackContextMenu).</summary>
    private void TrackCard_RightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack track } anchor)
        {
            e.Handled = true;
            ShowTrackContextMenu(track, anchor, nowPlaying: false);
        }
    }

    /// <summary>Returning from a detail route can leave the virtualized grid
    /// without a measured viewport (blank until scrolled): force a layout pass
    /// as soon as the grid becomes visible.</summary>
    private void LibraryGridItems_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not FrameworkElement element) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            element.InvalidateMeasure();
            element.InvalidateArrange();
            element.UpdateLayout();
            if (element.Parent is ScrollViewer scroller)
            {
                scroller.InvalidateMeasure();
                scroller.InvalidateArrange();
                scroller.UpdateLayout();
            }
        }));
    }

    /// <summary>Added Folders root tables: run the same column-width sync the
    /// header runs on column visibility toggles, as soon as the table becomes
    /// visible, so Title/Artists/Album/Genres/Year start at their balanced
    /// widths instead of Title absorbing the whole row.</summary>
    private void FoldersRootList_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not TrackTableView view) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (!view.IsVisible || view.ActualWidth <= 0) return;
            view.Header?.UpdateTableViewportWidth();
            view.Header?.SyncAllColumnWidths();
            view.InvalidateMeasure();
            view.InvalidateArrange();
            view.UpdateLayout();
        }));
    }

    private void TrackOptionsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressNextClickFromMenuDismiss)
        {
            _suppressNextClickFromMenuDismiss = false;
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        if (IsDismissClickOnSameButton(sender as ButtonBase))
        {
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        if (sender is FrameworkElement { DataContext: MusicTrack track })
        {
            e.Handled = true;
            if (sender is ButtonBase b) _lastMenuTriggerButton = b;
            ShowTrackContextMenu(track, (FrameworkElement)sender, nowPlaying: false);
        }
    }

    private void ArtistRow_Click(object sender, MouseButtonEventArgs e)
    {
        // Recover from any interrupted previous flight: a stale source lock
        // or stuck back-transition flag must never make cards unclickable
        // (second-click failure after returning to ArtistDetail/Artists).
        if (_hiddenForwardHeroSource != null) RestoreHiddenForwardHeroSource();
        if (_isBackTransitioning && ArtistTransitionOverlay.Visibility != Visibility.Visible)
            _isBackTransitioning = false;
        if (_isBackTransitioning) return;
        if (sender is not Border { DataContext: MusicTrack dataContext } border) return;
        _navGen = NavGate.NewNavigation();

        FrameworkElement? circle = null;
        if (border.Child is StackPanel sp && sp.Children.Count > 0)
            circle = sp.Children[0] as FrameworkElement;
        circle ??= border;

        ResetLibraryCardHoverScale(border);
        _artistTransitionSourcePos = RectInHeroOverlay(circle).TopLeft;
        _artistTransitionSourceSize = new Size(circle.ActualWidth, circle.ActualHeight);
        _artistTransitionArtistName = dataContext.Artist;
        _isAlbumTransition = false;
        _albumTransitionTrack = null;
        _stashedArtistHero = null;

        AlbumArtLoader.SetScrollingActive(false);

        // Zero-lag image acquisition from existing in-memory card visual without UI thread blocking
        ImageSource? imageSource = null;
        if (circle is Grid circleGrid)
        {
            foreach (var child in circleGrid.Children)
            {
                if (child is Image img && img.Source != null)
                {
                    imageSource = img.Source;
                    break;
                }
            }
        }
        else if (circle is Image directImg && directImg.Source != null)
        {
            imageSource = directImg.Source;
        }

        // If high-res cache already has it, use that high-res image
        if (!string.IsNullOrEmpty(dataContext.Artist) &&
            Converters.ArtistImageConverter.HighResCache.TryGetValue(dataContext.Artist, out var cachedHi))
        {
            imageSource = cachedHi;
        }

        // No pre-rendered fallback bitmap for artist flights: when the artist
        // has no real artwork, imageSource stays null and the morph flight
        // renders the identical XAML placeholder as the grid card and detail
        // header (no shrink/snap between representations).

        // Background prefetch for 400px image if not cached yet, then upgrade the
        // flying image in place so the overlay lands sharp instead of upscaled.
        if (!string.IsNullOrEmpty(dataContext.Artist) &&
            !Converters.ArtistImageConverter.HighResCache.ContainsKey(dataContext.Artist))
        {
            var artName = dataContext.Artist;
            var flightImage = imageSource;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                var conv = new Converters.ArtistImageConverter();
                conv.Convert(artName, typeof(object), "full", System.Globalization.CultureInfo.InvariantCulture);
                if (!Converters.ArtistImageConverter.HighResCache.TryGetValue(artName, out var hiRes)) return;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    // Only swap while OUR image is still in flight.
                    if (!_isAlbumTransition &&
                        ArtistTransitionOverlay.Visibility == Visibility.Visible &&
                        string.Equals(_artistTransitionArtistName, artName, StringComparison.OrdinalIgnoreCase) &&
                        ReferenceEquals(HeroMediaImage.Source, flightImage))
                    {
                        HeroMediaImage.Source = hiRes;
                    }
                }));
            });
        }

        FadeOutDepartingCollectionForDetail(TabContent_Artists);
        ResetArtistTransition();
        HideForwardHeroSource(circle);

        var sourceRect = RectInHeroOverlay(circle);
        _artistTransitionSourcePos = sourceRect.TopLeft;
        _artistTransitionSourceSize = sourceRect.Size;

        ArtistDetailCircle.Opacity = 0;
        ArtistDetailView.Opacity = 0;
        _heroTransitionPending = true;

        ViewModel?.NavigateToArtist(dataContext.Artist);

        try
        {
            ArtistDetailView.UpdateLayout();
            // Measure the outer 256x256 circular container, never the inner
            // Image (ActualWidth collapses to 0 when Source is null).
            var target = ArtistDetailCircle ?? FindArtistDetailCircle();
            Rect destRect;
            if (target != null && target.ActualWidth > 0)
            {
                destRect = RectInHeroOverlay(target);
            }
            else if (target != null)
            {
                var destTopLeft = target.TranslatePoint(new Point(0, 0), ArtistTransitionOverlay);
                destRect = new Rect(destTopLeft, new Size(256, 256));
            }
            else
            {
                destRect = new Rect(10, 48, 256, 256);
            }
            _artistTransitionTargetPos = destRect.TopLeft;
            _artistTransitionTargetSize = destRect.Size;

            PrepareDetailMixReveal();
            LogHelper.LogInfo($"HeroTransition fwd: src=({sourceRect.X:F1},{sourceRect.Y:F1}) target=({destRect.X:F1},{destRect.Y:F1})");
            _heroTransitionPending = false;
            _artistDetailEnteredViaHero = true;
            PlayDetailContentEntrance(ArtistDetailView);
            PlayTrackRowListEntrance(ArtistDetailList);
            RunMediaHeroFlight(imageSource, isCircular: true, sourceRect, destRect, 0, 0, 320, () =>
            {
                ResetHeroMediaFlight();
                ArtistDetailCircle.Visibility = Visibility.Visible;
                ArtistDetailCircle.Opacity = 1;
                RestoreHiddenForwardHeroSource();
                ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
                ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
                ArtistTransitionOverlay.Opacity = 1;
            });
        }
        catch (Exception ex)
        {
            LogHelper.LogError("HeroTransition fwd failed", ex);
            _heroTransitionPending = false;
            ResetHeroMediaFlight();
            RestoreHiddenForwardHeroSource();
            ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
            ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
            ArtistTransitionOverlay.Opacity = 1;
            EnsureDetailPageOpacity();
        }
    }

    // Hide only the non-circle content of the artist detail page so it can be
    // mix-revealed (fade + slide) once the shared element lands on the circle.
    private void PrepareDetailMixReveal()
    {
        // Hero artwork remains independent; PlayDetailContentEntrance owns
        // metadata, and PlayTrackRowListEntrance owns the track list.
        ArtistDetailView.RenderTransform = Transform.Identity;
        ArtistDetailView.Opacity = 1;
        ArtistDetailCircle.Opacity = 0; // real artwork revealed only after overlay lands
    }

    // ── WinUI-compatible detail choreography ────────────────────────
    private static readonly TimeSpan DetailContentEntranceDuration = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan DetailContentExitDuration = TimeSpan.FromMilliseconds(120);
    private static readonly TimeSpan TrackRowListEntranceDuration = TimeSpan.FromMilliseconds(240);
    private static readonly TimeSpan FadeOutDepartingCollectionDuration = TimeSpan.FromMilliseconds(90);

    private const double HeroCurveP1X = 0.16;
    private const double HeroCurveP1Y = 1.0;
    private const double HeroCurveP2X = 0.3;
    private const double HeroCurveP2Y = 1.0;

    private const double DetailCurveP1X = 0.16;
    private const double DetailCurveP1Y = 1.0;
    private const double DetailCurveP2X = 0.3;
    private const double DetailCurveP2Y = 1.0;

    private const double ExitCurveP1X = 0.4;
    private const double ExitCurveP1Y = 0.0;
    private const double ExitCurveP2X = 1.0;
    private const double ExitCurveP2Y = 1.0;

    private void FadeOutDepartingCollectionForDetail(FrameworkElement departingView)
    {
        // Frame 0: no source grid under Hero. Cancel any current opacity clock.
        // NOTE: never set IsHitTestVisible=false here - the cached panel is
        // reused on return (e.g. ArtistDetail ALBUMS tab) and would stay
        // permanently unclickable. Navigation collapses it immediately, so
        // hit testing needs no extra guard during the 90ms fade.
        departingView.BeginAnimation(OpacityProperty, null);
        departingView.Opacity = 1;
        var opacity = MotionTokens.SplineAnimation(
            1.0, 0.0, FadeOutDepartingCollectionDuration,
            DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        departingView.BeginAnimation(OpacityProperty, opacity, HandoffBehavior.SnapshotAndReplace);
    }

    // Non-hero (FullPlayer/menu) detail entrance: subtle +28px drill-in with
    // fade over 280ms on the project spline, synchronized with the FullPlayer
    // slide-down. Card-hero entries never take this path. Completion (or a
    // superseding navigation via generation mismatch) guarantees neutral
    // Opacity=1 / Identity / hit-test state. The hero artwork image fades in
    // over 180ms only when not already cached.
    private void PlayNonHeroDetailEntrance(FrameworkElement? detailView, bool isArtist)
    {
        if (detailView == null) return;
        long gen = ++_fullPlayerEntranceGen;
        var duration = TimeSpan.FromMilliseconds(280);
        var translate = new TranslateTransform(0, 28);
        detailView.RenderTransform = translate;
        detailView.Opacity = 0;
        detailView.IsHitTestVisible = true;

        var slide = MotionTokens.SplineAnimation(28, 0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        var fade = MotionTokens.SplineAnimation(0.0, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        fade.Completed += (_, _) =>
        {
            if (gen != _fullPlayerEntranceGen) return;
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
            detailView.BeginAnimation(UIElement.OpacityProperty, null);
            detailView.Opacity = 1;
            detailView.RenderTransform = Transform.Identity;
            detailView.IsHitTestVisible = true;
        };
        translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
        detailView.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);

        // Image fade-in (skipped when already cached: show immediately).
        var coordinator = MusicPlayer.ImageLoading.ImageLoadingCoordinator.Instance;
        FrameworkElement? artElement = null;
        bool cached = false;
        if (isArtist)
        {
            artElement = FindVisualChild<Image>(ArtistDetailCircle);
            string artistName = ViewModel?.CurrentArtistName ?? string.Empty;
            cached = coordinator?.TryGetArtistImage(artistName, true) != null
                || Converters.ArtistImageConverter.HighResCache.ContainsKey(artistName);
        }
        else
        {
            artElement = AlbumDetailArtBorder;
            cached = coordinator?.TryGetAlbumArt(ViewModel?.CurrentAlbumArtTrack, MusicPlayer.ImageLoading.ImageQuality.Small) != null;
        }
        if (artElement != null && !cached)
        {
            var imageFade = MotionTokens.SplineAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(180), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            artElement.Opacity = 0;
            imageFade.Completed += (_, _) =>
            {
                if (gen != _fullPlayerEntranceGen) return;
                artElement.BeginAnimation(UIElement.OpacityProperty, null);
                artElement.Opacity = 1;
            };
            artElement.BeginAnimation(UIElement.OpacityProperty, imageFade, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void PlayDetailContentEntrance(FrameworkElement detailView)
    {
        var metadata = FindNamedDescendant(detailView, "DetailHeroMetadataPanel")
            ?? FindNamedDescendant(detailView, "ArtistDetailInfo")
            ?? FindNamedDescendant(detailView, "AlbumDetailInfo")
            ?? detailView;

        ResetElementScaleFade(metadata);
        // Visibility is binding-driven (CurrentView); never set/clear it here.
        // Re-entry must not inherit hidden track-list transform/opacity.
        detailView.Opacity = 1;
        detailView.RenderTransform = Transform.Identity;
        RestoreDetailTrackLists();
        metadata.RenderTransformOrigin = new Point(0.5, 0.5);
        var translateTransform = new TranslateTransform(22, 0);
        metadata.RenderTransform = translateTransform;
        metadata.Opacity = 0;

        var slide = MotionTokens.SplineAnimation(22, 0, DetailContentEntranceDuration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        slide.BeginTime = TimeSpan.FromMilliseconds(40);
        var opacity = MotionTokens.SplineAnimation(0.0, 1.0, DetailContentEntranceDuration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        opacity.BeginTime = TimeSpan.FromMilliseconds(40);
        Timeline.SetDesiredFrameRate(slide, 120);
        Timeline.SetDesiredFrameRate(opacity, 120);
        long navGen = _navGen;
        opacity.Completed += (_, _) =>
        {
            if (navGen != _navGen) return;
            ResetElementScaleFade(metadata);
        };

        translateTransform.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        metadata.BeginAnimation(OpacityProperty, opacity, HandoffBehavior.SnapshotAndReplace);
    }

    private void PlayTrackRowListEntrance(FrameworkElement list)
    {
        ResetElementScaleFade(list);
        list.RenderTransformOrigin = new Point(0.5, 0.5);
        if (list.ActualHeight > 0)
        {
            // WinUI: CenterPoint.X=w/2, CenterPoint.Y=min(h/4,140).
            double originY = Math.Min(list.ActualHeight * 0.25, 140.0) / list.ActualHeight;
            list.RenderTransformOrigin = new Point(0.5, originY);
        }
        var scaleTransform = new ScaleTransform(0.985, 0.985);
        list.RenderTransform = scaleTransform;
        list.Opacity = 1; // virtualized tracks must never be left at Opacity=0

        // Safe regression mode: subtle scale entrance, guaranteed Opacity=1.
        var scaleX = MotionTokens.SplineAnimation(0.985, 1.0, TrackRowListEntranceDuration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        var scaleY = MotionTokens.SplineAnimation(0.985, 1.0, TrackRowListEntranceDuration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        scaleX.Completed += (_, _) =>
        {
            // Reset only if a newer entrance hasn't replaced this transform.
            if (ReferenceEquals(list.RenderTransform, scaleTransform))
                ResetElementScaleFade(list);
            list.Opacity = 1;
        };

        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);

        // Second-entry rows can stay unrealized with a stale viewport/offset
        // after Collapsed->Visible. Force realization once layout has run.
        QueueDetailTrackListRealization(list);
    }

    // Forces virtualized detail rows to realize on (re-)entry: reset offset to
    // 0 and invalidate measure/arrange on the list + panel once visible, so
    // VirtualizingBalancedPanel recomputes its viewport instead of keeping a
    // stale cached/zero viewport from the collapsed state. Does not touch
    // SmoothScrollHelper or VirtualizingBalancedPanel internals.
    private void QueueDetailTrackListRealization(FrameworkElement? list)
    {
        if (list == null) return;
        long gen = _navGen;
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (gen != _navGen) return;
            if (!list.IsVisible || list.ActualHeight <= 0) return;

            var scrollViewer = FindVisualChild<ScrollViewer>(list);
            try { scrollViewer?.ScrollToVerticalOffset(0); } catch { }
            scrollViewer?.InvalidateMeasure();
            scrollViewer?.InvalidateArrange();

            if (FindVisualChild<ListBox>(list) is FrameworkElement innerList)
            {
                innerList.InvalidateMeasure();
                innerList.InvalidateArrange();
            }
            if (FindVisualChild<VirtualizingBalancedPanel>(list) is FrameworkElement panel)
            {
                panel.InvalidateMeasure();
                panel.InvalidateArrange();
            }
            list.InvalidateMeasure();
            list.InvalidateArrange();
        }));
    }

    private async System.Threading.Tasks.Task PlayDetailContentExitAsync(FrameworkElement detailView)
    {
        var metadata = FindNamedDescendant(detailView, "DetailHeroMetadataPanel")
            ?? FindNamedDescendant(detailView, "ArtistDetailInfo")
            ?? FindNamedDescendant(detailView, "AlbumDetailInfo")
            ?? detailView;

        ResetElementScaleFade(metadata);
        metadata.RenderTransformOrigin = new Point(0.5, 0.5);
        var scaleTransform = new ScaleTransform(1, 1);
        metadata.RenderTransform = scaleTransform;
        metadata.Opacity = 1;

        var scaleX = MotionTokens.SplineAnimation(1.0, 0.975, DetailContentExitDuration, ExitCurveP1X, ExitCurveP1Y, ExitCurveP2X, ExitCurveP2Y);
        var scaleY = MotionTokens.SplineAnimation(1.0, 0.975, DetailContentExitDuration, ExitCurveP1X, ExitCurveP1Y, ExitCurveP2X, ExitCurveP2Y);
        var opacity = MotionTokens.SplineAnimation(1.0, 0.0, DetailContentExitDuration, ExitCurveP1X, ExitCurveP1Y, ExitCurveP2X, ExitCurveP2Y);
        var completion = new System.Threading.Tasks.TaskCompletionSource<bool>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        opacity.Completed += (_, _) =>
        {
            // Hold exit frame (Opacity=0, Scale=.975). Caller resets to
            // Opacity=1 / Identity only after GoBack collapsed this view.
            StopElementScaleFadeAt(metadata, 0.975, 0.0);
            completion.TrySetResult(true);
        };

        scaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX, HandoffBehavior.SnapshotAndReplace);
        scaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY, HandoffBehavior.SnapshotAndReplace);
        metadata.BeginAnimation(OpacityProperty, opacity, HandoffBehavior.SnapshotAndReplace);

        try
        {
            var finished = await System.Threading.Tasks.Task.WhenAny(completion.Task, System.Threading.Tasks.Task.Delay(250));
            if (finished != completion.Task)
                StopElementScaleFadeAt(metadata, 0.975, 0.0);
        }
        catch
        {
            StopElementScaleFadeAt(metadata, 0.975, 0.0);
        }
    }

    private static void RestoreDetailTrackList(FrameworkElement? list)
    {
        if (list == null) return;
        ResetElementScaleFade(list);

        if (FindVisualChild<ScrollViewer>(list) is FrameworkElement scrollViewer)
            ResetElementScaleFade(scrollViewer);
        if (FindVisualChild<ListBox>(list) is FrameworkElement innerList)
            ResetElementScaleFade(innerList);
        if (FindVisualChild<ItemsPresenter>(list) is FrameworkElement presenter)
            ResetElementScaleFade(presenter);
    }

    private void RestoreDetailTrackLists()
    {
        // Visibility is binding-driven (CurrentView / ArtistDetailActiveTab);
        // never set or clear it here. Only neutral Opacity/Transform state.
        RestoreDetailTrackList(ArtistDetailList);
        RestoreDetailTrackList(AlbumDetailListBox);
        if (FindNamedDescendant(ArtistDetailView, "ArtistDetailTracksPanel") is FrameworkElement tracksPanel)
            ResetElementScaleFade(tracksPanel);
        if (FindNamedDescendant(ArtistDetailView, "ArtistDetailAlbumsPanel") is FrameworkElement albumsPanel)
            ResetElementScaleFade(albumsPanel);

        if (ArtistDetailContentHost != null)
        {
            ArtistDetailContentHost.BeginAnimation(OpacityProperty, null);
            ArtistDetailContentHost.Opacity = 1;
            if (ArtistDetailContentHost.RenderTransform is TranslateTransform translate)
            {
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.X = 0;
                translate.Y = 0;
            }
            else if (ArtistDetailContentHost.RenderTransform is TransformGroup group)
            {
                foreach (var childTranslate in group.Children.OfType<TranslateTransform>())
                {
                    childTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                    childTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                    childTranslate.X = 0;
                    childTranslate.Y = 0;
                }
            }
            ArtistDetailContentHost.RenderTransform = Transform.Identity;
        }
    }

    private static void StopElementScaleFadeAt(FrameworkElement element, double scaleValue, double opacity)
    {
        // Stop animation clocks WITHOUT revealing base/identity while still visible.
        // Caller resets to Opacity=1 / Transform.Identity only after parent hidden.
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (element.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = scaleValue;
            scale.ScaleY = scaleValue;
        }
        element.Opacity = opacity;
    }

    private static void ResetElementScaleFade(FrameworkElement element)
    {
        element.BeginAnimation(UIElement.OpacityProperty, null);
        if (element.RenderTransform is ScaleTransform scale)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
        element.RenderTransform = Transform.Identity;
        element.Opacity = 1;
    }

    private static FrameworkElement? FindNamedDescendant(DependencyObject root, string name)
    {
        if (root is FrameworkElement rootElement && rootElement.Name == name) return rootElement;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var found = FindNamedDescendant(VisualTreeHelper.GetChild(root, i), name);
            if (found != null) return found;
        }
        return null;
    }

    private System.Windows.Controls.Grid? FindArtistDetailCircle()
    {
        if (VisualTreeHelper.GetChildrenCount(ArtistDetailView) < 2) return null;
        var contentPanel = VisualTreeHelper.GetChild(ArtistDetailView, 1) as Panel;
        if (contentPanel == null) return null;
        foreach (var child in contentPanel.Children)
        {
            if (child is System.Windows.Controls.Grid g && Math.Abs(g.Width - 256) < 0.5)
                return g;
        }
        return null;
    }

    private FrameworkElement? FindAlbumDetailArt()
    {
        if (AlbumDetailArtBorder != null) return AlbumDetailArtBorder;
        if (VisualTreeHelper.GetChildrenCount(AlbumDetailView) < 2) return null;
        var contentPanel = VisualTreeHelper.GetChild(AlbumDetailView, 1) as Panel;
        if (contentPanel == null) return null;
        foreach (var child in contentPanel.Children)
        {
            if (child is FrameworkElement fe && Math.Abs(fe.Width - 256) < 1)
                return fe;
            if (child is Panel p)
            {
                foreach (var gc in p.Children)
                    if (gc is FrameworkElement gfe && Math.Abs(gfe.Width - 256) < 1)
                        return gfe;
            }
        }
        return null;
    }

    private static System.Windows.Media.ImageSource? _defaultArtistImage;

    private static System.Windows.Media.ImageSource? CreateDefaultArtistImage()
    {
        try
        {
            if (_defaultArtistImage != null) return _defaultArtistImage;

            const int size = 256;
            var visual = new System.Windows.Media.DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                // Same default artist placeholder as the artist grid tiles:
                // translucent white disc + Icon.Artist glyph (Themes/Icons.xaml).
                var plateBrush = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
                dc.DrawEllipse(plateBrush, null,
                    new System.Windows.Point(size / 2.0, size / 2.0),
                    size / 2.0, size / 2.0);

                // Person glyph from Icon.Artist (24x24 design space), centered.
                var personGeom = System.Windows.Media.Geometry.Parse(
                    "M12,12 C14.21,12 16,10.21 16,8 C16,5.79 14.21,4 12,4 C9.79,4 8,5.79 8,8 C8,10.21 9.79,12 12,12 Z " +
                    "M12,14.5 C8.67,14.5 4,16.17 4,19.5 L4,20 C4,20.55 4.45,21 5,21 L19,21 C19.55,21 20,20.55 20,20 L20,19.5 C20,16.17 15.33,14.5 12,14.5 Z");
                var bounds = personGeom.Bounds;
                const double target = 72.0;
                double scale = target / Math.Max(bounds.Width, bounds.Height);
                double offsetX = (size / 2.0) - (bounds.X + bounds.Width / 2.0) * scale;
                double offsetY = (size / 2.0) - (bounds.Y + bounds.Height / 2.0) * scale;

                var brush = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF));
                dc.PushTransform(new System.Windows.Media.TransformGroup
                {
                    Children =
                    {
                        new System.Windows.Media.ScaleTransform(scale, scale),
                        new System.Windows.Media.TranslateTransform(offsetX, offsetY)
                    }
                });
                dc.DrawGeometry(brush, null, personGeom);
                dc.Pop();
            }
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(size, size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            _defaultArtistImage = rtb;
            return rtb;
        }
        catch
        {
            return null;
        }
    }

    private static System.Windows.Media.ImageSource? CaptureElementToBitmap(FrameworkElement? element)
    {
        if (element == null || element.ActualWidth <= 0 || element.ActualHeight <= 0) return null;
        try
        {
            var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(element.ActualWidth),
                (int)Math.Ceiling(element.ActualHeight),
                96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            rtb.Render(element);
            rtb.Freeze();
            return rtb;
        }
        catch { return null; }
    }

    private static void CollectImages(DependencyObject root, List<Image> images)
    {
        if (root is Image img)
        {
            images.Add(img);
            return;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            CollectImages(VisualTreeHelper.GetChild(root, i), images);
    }

    private void HideForwardHeroSource(FrameworkElement source)
    {
        RestoreHiddenForwardHeroSource();
        _hiddenForwardHeroSource = source;
        source.BeginAnimation(OpacityProperty, null);
        source.Opacity = 0;
        _hiddenForwardHeroText = (source.Parent as Panel)?.Children.OfType<TextBlock>().FirstOrDefault();
        if (_hiddenForwardHeroText != null)
        {
            _hiddenForwardHeroText.BeginAnimation(UIElement.OpacityProperty, null);
            var textFade = MotionTokens.SplineAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(120), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            Timeline.SetDesiredFrameRate(textFade, 120);
            _hiddenForwardHeroText.BeginAnimation(UIElement.OpacityProperty, textFade, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void RestoreHiddenForwardHeroSource()
    {
        if (_hiddenForwardHeroSource is { } source)
        {
            source.BeginAnimation(OpacityProperty, null);
            // Clear the local hide value instead of forcing Opacity=1: the
            // album artwork Border carries the reverse-conceal MultiBinding,
            // and a leftover local value permanently overrides that binding,
            // so the card would paint at Opacity=1 under the next reverse
            // flight's flying tile (duplicate visible artwork).
            source.ClearValue(UIElement.OpacityProperty);
            _hiddenForwardHeroSource = null;
        }
        if (_hiddenForwardHeroText is { } text)
        {
            text.BeginAnimation(UIElement.OpacityProperty, null);
            text.Opacity = 1;
            _hiddenForwardHeroText = null;
        }
    }

    private void ResetArtistTransition()
    {
        // A previous reverse flight may have left its card hidden (e.g. interrupted).
        RestoreHiddenReverseCard();
        RestoreDetailTrackLists();
        RestoreHiddenForwardHeroSource();
        ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
        ResetHeroFlightTransforms();
        ArtistDetailCircle.BeginAnimation(OpacityProperty, null);
        ArtistDetailCircle.Opacity = 1;
        ArtistDetailBackRow.BeginAnimation(OpacityProperty, null);
        if (ArtistDetailBackRow.RenderTransform is TranslateTransform rm)
            rm.BeginAnimation(TranslateTransform.YProperty, null);
        ResetElementScaleFade(ArtistDetailInfo);
        // Staged reverse reveal (album -> artist) leaves a base offset/opacity on the
        // content host â€” restore it here like EnsureDetailPageOpacity.ResetChild does.
        ArtistDetailContentHost.BeginAnimation(OpacityProperty, null);
        ArtistDetailContentHost.Opacity = 1;
        if (ArtistDetailContentHost.RenderTransform is TranslateTransform rmh)
        {
            rmh.BeginAnimation(TranslateTransform.YProperty, null);
            rmh.Y = 0;
        }
        ArtistDetailView.BeginAnimation(OpacityProperty, null);
        ArtistDetailView.Opacity = 1;
        if (ArtistDetailView.RenderTransform is TranslateTransform oldTranslate)
            oldTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        AlbumDetailView.BeginAnimation(OpacityProperty, null);
        if (AlbumDetailBackRow != null)
        {
            AlbumDetailBackRow.BeginAnimation(OpacityProperty, null);
            AlbumDetailBackRow.Opacity = 1;
            if (AlbumDetailBackRow.RenderTransform is TranslateTransform rmb)
                rmb.BeginAnimation(TranslateTransform.YProperty, null);
        }
        if (AlbumDetailInfo != null)
            ResetElementScaleFade(AlbumDetailInfo);
        // During album transitions, don't restore AlbumDetailView or art â€”
        // the caller hides them explicitly to prevent double-image.
        if (!_isAlbumTransition)
        {
            AlbumDetailView.Opacity = 1;
            AlbumDetailView.IsHitTestVisible = true;
            var albumArt = FindAlbumDetailArt();
            if (albumArt != null)
            {
                albumArt.BeginAnimation(OpacityProperty, null);
                albumArt.Opacity = 1;
                albumArt.IsHitTestVisible = true;
            }
        }

        // Restore ellipse clip; scale center stays at origin (0,0) so scaling
        // aligns pixel-for-pixel with Canvas.Left/Top top-left coordinates.
        ArtistTransitionGrid.Clip = ArtistTransitionClip;
        ArtistTransitionScale.CenterX = 0;
        ArtistTransitionScale.CenterY = 0;

        // Restore every ContentGrid child to full opacity (the reverse transition
        // fades all of them in, whoever GoBack reveals).
        foreach (var child in ContentGrid.Children)
        {
            if (child == ArtistTransitionOverlay) continue;
            if (_isAlbumTransition && child == AlbumDetailView) continue;
            if (child is FrameworkElement cfe)
            {
                cfe.BeginAnimation(OpacityProperty, null);
                cfe.Opacity = 1;
            }
        }

        ArtistsViewGrid.BeginAnimation(OpacityProperty, null);
        ArtistsViewGrid.Opacity = 1;
        if (ArtistsViewGrid.RenderTransform is TranslateTransform avt)
            avt.BeginAnimation(TranslateTransform.YProperty, null);
        else
            ArtistsViewGrid.RenderTransform = null;
    }

    // Unified Album/Artist hero flight (mirrors WinUI 3): every rect is
    // measured in hero-overlay space via TransformToVisual, the flying
    // border sits at Canvas (0,0) with origin (0,0), and a single
    // TransformGroup (Scale+Translate) carries it source->dest. Spline
    // .16,1,.3,1 at 120fps clocks; artists clip to a true circle at every
    // scale, albums interpolate the rounded-rect clip radius clock-driven.
    private Rect RectInHeroOverlay(FrameworkElement element)
    {
        return element.TransformToVisual(ArtistTransitionOverlay)
            .TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private static double EvalCubicBezier(double progress, double x1, double y1, double x2, double y2)
    {
        if (progress <= 0) return 0;
        if (progress >= 1) return 1;
        double lo = 0, hi = 1, t = progress;
        for (int i = 0; i < 40; i++)
        {
            t = (lo + hi) / 2;
            double u = 1 - t;
            double x = 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t;
            if (x < progress) lo = t; else hi = t;
        }
        double uu = 1 - t;
        return 3 * uu * uu * t * y1 + 3 * uu * t * t * y2 + t * t * t;
    }

    // The hero overlay spans the whole window (shared with the playlist
    // morph), so clip it dynamically to the center content viewport:
    // below the top header, above the MiniPlayer, right of the sidebar.
    // ContentGrid is exactly that cell (row 1, or rows 0-1 on Home where
    // the header glass is collapsed).
    private void UpdateHeroOverlayClip()
    {
        try
        {
            if (ContentGrid == null || !ContentGrid.IsVisible || ContentGrid.ActualWidth <= 0 || ContentGrid.ActualHeight <= 0) return;
            var rect = RectInHeroOverlay(ContentGrid);
            if (rect.Width <= 0 || rect.Height <= 0) return;
            ArtistTransitionOverlay.Clip = new RectangleGeometry(rect);
        }
        catch { }
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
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
        var scroller = FindAncestor<ScrollViewer>(trackElement);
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

    // Post-landing contrast recovery: the revealed target artwork fades from
    // its landed dimmed opacity back to full over 140ms, then rests clean.
    private static void RecoverLandedArtworkDim(FrameworkElement? element, double dimAmount)
    {
        if (element == null || dimAmount <= 0.02) return;
        try
        {
            var anim = MotionTokens.SplineAnimation(Math.Clamp(1.0 - dimAmount, 0.05, 1.0), 1.0, TimeSpan.FromMilliseconds(140), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            Timeline.SetDesiredFrameRate(anim, 120);
            anim.Completed += (_, _) =>
            {
                // ClearValue (not a local Opacity=1): the album artwork Border
                // is governed by the reverse-conceal MultiBinding, and a local
                // value would permanently override it — the card would then
                // paint at Opacity=1 under the next reverse flight's tile.
                // With the conceal key already cleared, the binding yields 1.
                try { element.BeginAnimation(UIElement.OpacityProperty, null); element.ClearValue(UIElement.OpacityProperty); } catch { }
            };
            element.BeginAnimation(UIElement.OpacityProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        catch { try { element.ClearValue(UIElement.OpacityProperty); } catch { } }
    }

    private void RunMediaHeroFlight(ImageSource? artwork, bool isCircular, Rect fromRect, Rect toRect, double fromRadius, double toRadius, double durationMs, Action onCompleted, FrameworkElement? trackElement = null)
    {
        UpdateHeroOverlayClip();
        long gen = _navGen;
        ArtistTransitionGrid.Visibility = Visibility.Collapsed;
        double naturalW = Math.Max(fromRect.Width, toRect.Width);
        double naturalH = Math.Max(fromRect.Height, toRect.Height);
        if (naturalW <= 0) naturalW = 1;
        if (naturalH <= 0) naturalH = 1;
        double fromScaleX = Math.Clamp(fromRect.Width / naturalW, 0.05, 2.0);
        double fromScaleY = Math.Clamp(fromRect.Height / naturalH, 0.05, 2.0);
        double toScaleX = Math.Clamp(toRect.Width / naturalW, 0.05, 2.0);
        double toScaleY = Math.Clamp(toRect.Height / naturalH, 0.05, 2.0);

        HeroArtistPlaceholder.Visibility = isCircular && artwork == null ? Visibility.Visible : Visibility.Collapsed;
        bool alreadyStaged = HeroMediaMorphBorder.Visibility == Visibility.Visible
            && ReferenceEquals(HeroMediaImage.Source, artwork)
            && Math.Abs(HeroMediaMorphBorder.Width - naturalW) < 0.5
            && Math.Abs(HeroMediaMorphBorder.Height - naturalH) < 0.5;
        if (!alreadyStaged)
        {
            HeroMediaMorphBorder.Width = naturalW;
            HeroMediaMorphBorder.Height = naturalH;
            HeroMediaImage.Source = artwork;
        }
        RenderOptions.SetBitmapScalingMode(HeroMediaImage, BitmapScalingMode.HighQuality);
        HeroMediaMorphBorder.RenderTransformOrigin = new Point(0, 0);

        System.Windows.Media.RectangleGeometry? albumClip = null;
        if (isCircular)
        {
            HeroMediaMorphBorder.CornerRadius = new CornerRadius(naturalW / 2.0);
            HeroMediaMorphBorder.Clip = new System.Windows.Media.EllipseGeometry(
                new Point(naturalW / 2, naturalH / 2), naturalW / 2, naturalH / 2);
        }
        else
        {
            double radiusFrom = fromRadius / Math.Max(fromScaleX, 0.05);
            albumClip = new System.Windows.Media.RectangleGeometry(new Rect(0, 0, naturalW, naturalH), radiusFrom, radiusFrom);
            HeroMediaMorphBorder.Clip = albumClip;
        }

        ArtistTransitionOverlay.Opacity = 1.0;
        ArtistTransitionOverlay.Visibility = Visibility.Visible;
        HeroMediaMorphBorder.Visibility = Visibility.Visible;
        HeroMediaMorphBorder.Opacity = 1.0;
        HeroMediaMorphScrim.Opacity = 0;
        Canvas.SetLeft(HeroMediaMorphBorder, 0);
        Canvas.SetTop(HeroMediaMorphBorder, 0);
        HeroMediaScale.CenterX = 0;
        HeroMediaScale.CenterY = 0;
        HeroMediaScale.ScaleX = fromScaleX;
        HeroMediaScale.ScaleY = fromScaleY;
        HeroMediaTranslate.X = fromRect.X;
        HeroMediaTranslate.Y = fromRect.Y;

        if (trackElement != null)
        {
            RunMediaHeroFlightTracking(trackElement, fromRect, toRect, naturalW, naturalH, fromRadius, toRadius, durationMs, albumClip, gen, onCompleted);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(durationMs);
        var scaleXAnim = MotionTokens.SplineAnimation(fromScaleX, toScaleX, duration, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
        var scaleYAnim = MotionTokens.SplineAnimation(fromScaleY, toScaleY, duration, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
        var translateXAnim = MotionTokens.SplineAnimation(fromRect.X, toRect.X, duration, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
        var translateYAnim = MotionTokens.SplineAnimation(fromRect.Y, toRect.Y, duration, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
        Timeline.SetDesiredFrameRate(scaleXAnim, 120);
        Timeline.SetDesiredFrameRate(scaleYAnim, 120);
        Timeline.SetDesiredFrameRate(translateXAnim, 120);
        Timeline.SetDesiredFrameRate(translateYAnim, 120);

        if (albumClip != null)
        {
            double radiusFrom = fromRadius / Math.Max(fromScaleX, 0.05);
            double radiusTo = toRadius / Math.Max(toScaleX, 0.05);
            var radiusXAnim = MotionTokens.SplineAnimation(radiusFrom, radiusTo, duration, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
            var radiusYAnim = MotionTokens.SplineAnimation(radiusFrom, radiusTo, duration, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
            Timeline.SetDesiredFrameRate(radiusXAnim, 120);
            Timeline.SetDesiredFrameRate(radiusYAnim, 120);
            albumClip.BeginAnimation(System.Windows.Media.RectangleGeometry.RadiusXProperty, radiusXAnim, HandoffBehavior.SnapshotAndReplace);
            albumClip.BeginAnimation(System.Windows.Media.RectangleGeometry.RadiusYProperty, radiusYAnim, HandoffBehavior.SnapshotAndReplace);
        }

        translateYAnim.Completed += (_, _) =>
        {
            if (gen != _navGen)
            {
                // Superseded flight: never leave hero locks stuck (dead clicks).
                ResetHeroMediaFlight();
                RestoreHiddenForwardHeroSource();
                RestoreHiddenReverseCard();
                _heroTransitionPending = false;
                _isBackTransitioning = false;
                Mouse.OverrideCursor = null;
                Cursor = null;
                _heroUnblockTimer?.Stop();
                ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
                return;
            }
            onCompleted();
            HeroMediaMorphBorder.Visibility = Visibility.Collapsed;
        };

        HeroMediaScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleXAnim, HandoffBehavior.SnapshotAndReplace);
        HeroMediaScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleYAnim, HandoffBehavior.SnapshotAndReplace);
        HeroMediaTranslate.BeginAnimation(TranslateTransform.XProperty, translateXAnim, HandoffBehavior.SnapshotAndReplace);
        HeroMediaTranslate.BeginAnimation(TranslateTransform.YProperty, translateYAnim, HandoffBehavior.SnapshotAndReplace);
    }

    // Reverse-only live tracking: re-measure the target artwork every frame
    // so scrolling during the 300ms return moves the destination with the
    // card instead of flying to the stale t=0 rect. If the target scrolls
    // out of the viewport (or virtualizes away), the flying tile fades out
    // over the remaining frames instead of landing off-list.
    private void RunMediaHeroFlightTracking(FrameworkElement trackElement, Rect fromRect, Rect toRect, double naturalW, double naturalH, double fromRadius, double toRadius, double durationMs, System.Windows.Media.RectangleGeometry? albumClip, long gen, Action onCompleted)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Rect liveToRect = toRect;
        double lostAtT = -1;
        double finalDim = 0;
        double finalFraction = 1;
        // Cached transforms, refreshed only when the target's layout version
        // changes (sidebar toggle/scroll layout passes) — steady frames pay
        // one Matrix multiply, never UpdateLayout or ancestor walks.
        GeneralTransform? cachedTrackTransform = null;
        GeneralTransform? cachedViewportTransform = null;
        ScrollViewer? cachedScroller = null;
        int layoutVersion = 0;
        int cachedLayoutVersion = -1;
        EventHandler layoutHandler = (_, _) => layoutVersion++;
        trackElement.LayoutUpdated += layoutHandler;
        EventHandler? handler = null;
        handler = (_, _) =>
        {
            try
            {
                double t = Math.Clamp(stopwatch.Elapsed.TotalMilliseconds / Math.Max(1, durationMs), 0.0, 1.0);
                double eased = EvalCubicBezier(t, HeroCurveP1X, HeroCurveP1Y, HeroCurveP2X, HeroCurveP2Y);
                bool lost = false;
                double viewportFraction = 1.0;
                if (trackElement.IsLoaded && trackElement.ActualWidth > 0 && trackElement.IsVisible)
                {
                    try
                    {
                        if (cachedLayoutVersion != layoutVersion || cachedTrackTransform == null)
                        {
                            cachedTrackTransform = trackElement.TransformToVisual(ArtistTransitionOverlay);
                            cachedScroller = FindAncestor<ScrollViewer>(trackElement);
                            cachedViewportTransform = cachedScroller?.TransformToVisual(ArtistTransitionOverlay);
                            cachedLayoutVersion = layoutVersion;
                        }
                        var measured = cachedTrackTransform.TransformBounds(new Rect(0, 0, trackElement.ActualWidth, trackElement.ActualHeight));
                        var viewport = cachedScroller is { ActualWidth: > 0, ActualHeight: > 0 } scroller && cachedViewportTransform != null
                            ? cachedViewportTransform.TransformBounds(new Rect(0, 0, scroller.ActualWidth, scroller.ActualHeight))
                            : new Rect(-10000, -10000, 20000, 20000);
                        viewportFraction = HeroViewportOverlapFraction(measured, viewport);
                        if (viewportFraction <= 0) lost = true;
                        else liveToRect = measured;
                    }
                    catch { lost = true; }
                }
                else lost = true;

                if (lost && lostAtT < 0) lostAtT = t;
                double occlusionFactor = 1.0 - viewportFraction;
                double approach = SmoothStep(0.35, 1.0, eased);
                double dimAmount = occlusionFactor * 0.48 * approach;
                double mediaOpacity = 1.0;
                if (lostAtT >= 0)
                {
                    double remaining = Math.Max(0.05, 1.0 - lostAtT);
                    double lostProgress = Math.Clamp((t - lostAtT) / remaining, 0.0, 1.0);
                    mediaOpacity = Math.Clamp(1.0 - lostProgress, 0.0, 1.0);
                    dimAmount = Math.Max(dimAmount, lostProgress * 0.65);
                }
                finalDim = dimAmount;
                finalFraction = viewportFraction;
                HeroMediaMorphBorder.Opacity = mediaOpacity;
                HeroMediaMorphScrim.Opacity = dimAmount;

                double curX = fromRect.X + (liveToRect.X - fromRect.X) * eased;
                double curY = fromRect.Y + (liveToRect.Y - fromRect.Y) * eased;
                double curW = fromRect.Width + (liveToRect.Width - fromRect.Width) * eased;
                double curH = fromRect.Height + (liveToRect.Height - fromRect.Height) * eased;
                double scaleX = Math.Clamp(curW / naturalW, 0.05, 2.0);
                double scaleY = Math.Clamp(curH / naturalH, 0.05, 2.0);
                HeroMediaScale.ScaleX = scaleX;
                HeroMediaScale.ScaleY = scaleY;
                HeroMediaTranslate.X = curX;
                HeroMediaTranslate.Y = curY;
                if (albumClip != null)
                {
                    double visualRadius = fromRadius + (toRadius - fromRadius) * eased;
                    double compensated = Math.Clamp(visualRadius / Math.Max(scaleX, 0.05), 0.0, 140.0);
                    albumClip.RadiusX = compensated;
                    albumClip.RadiusY = compensated;
                }

                if (t >= 1.0)
                {
                    CompositionTarget.Rendering -= handler;
                    trackElement.LayoutUpdated -= layoutHandler;
                    if (gen != _navGen)
                    {
                        ResetHeroMediaFlight();
                        RestoreHiddenForwardHeroSource();
                        RestoreHiddenReverseCard();
                        _heroTransitionPending = false;
                        _isBackTransitioning = false;
                        Mouse.OverrideCursor = null;
                        Cursor = null;
                        _heroUnblockTimer?.Stop();
                        ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
                        return;
                    }
                    onCompleted();
                    HeroMediaMorphBorder.Visibility = Visibility.Collapsed;
                    HeroMediaMorphBorder.Opacity = 1.0;
                    if (finalDim > 0.02 && finalFraction > 0.05)
                        RecoverLandedArtworkDim(trackElement, finalDim);
                }
            }
            catch { }
            finally
            {
                // Leak guard: if the body threw before reaching the t>=1
                // completion check on the final frame, still unsubscribe —
                // a leaked Rendering/LayoutUpdated handler would tax every
                // subsequent scroll frame. (Conceal restore then falls back
                // to the 1s unblock timer, which restores the card.)
                if (stopwatch.Elapsed.TotalMilliseconds >= Math.Max(1, durationMs))
                {
                    CompositionTarget.Rendering -= handler;
                    trackElement.LayoutUpdated -= layoutHandler;
                }
            }
        };
        CompositionTarget.Rendering += handler;
    }

    private void ResetHeroMediaFlight()
    {
        HeroMediaScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        HeroMediaScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        HeroMediaScale.ScaleX = 1;
        HeroMediaScale.ScaleY = 1;
        HeroMediaScale.CenterX = 0;
        HeroMediaScale.CenterY = 0;
        HeroMediaTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        HeroMediaTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        HeroMediaTranslate.X = 0;
        HeroMediaTranslate.Y = 0;
        HeroMediaMorphScrim.Opacity = 0;
        HeroMediaMorphBorder.Visibility = Visibility.Collapsed;
    }

    private void ResetHeroFlightTransforms()
    {
        ArtistTransitionScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ArtistTransitionScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ArtistTransitionScale.ScaleX = 1;
        ArtistTransitionScale.ScaleY = 1;
        ArtistTransitionScale.CenterX = 0;
        ArtistTransitionScale.CenterY = 0;
        ArtistTransitionTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        ArtistTransitionTranslate.BeginAnimation(TranslateTransform.YProperty, null);
        ArtistTransitionTranslate.X = 0;
        ArtistTransitionTranslate.Y = 0;
    }

    // True once the async album load for the in-flight forward hero has landed
    // (track list + final art published for the target album/artist). The track
    // count is the real signal â€” names are published synchronously up front.
    private bool IsAlbumDataReady() => ViewModel is { } vm
        && string.Equals(vm.CurrentAlbumName, _albumTransitionAlbumName, StringComparison.Ordinal)
        && string.Equals(vm.CurrentAlbumArtist, _albumTransitionArtist, StringComparison.Ordinal)
        && vm.AlbumDetailTracks.Count > 0;

    private async void ArtistDetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        _navGen = NavGate.NewNavigation();

        LogHelper.LogInfo($"HeroTransition back: artist='{_artistTransitionArtistName}' srcW={_artistTransitionSourceSize.Width} " +
            $"enteredViaHero={_artistDetailEnteredViaHero} ArtistDetailView.Opacity={ArtistDetailView.Opacity} Vis={ArtistDetailView.Visibility} view='{ViewModel?.CurrentView}'");

        if (!_artistDetailEnteredViaHero || string.IsNullOrEmpty(_artistTransitionArtistName) || _artistTransitionSourceSize.Width <= 0)
        {
            LogHelper.LogInfo("HeroTransition back: FALLBACK - no stored state");
            vm.GoBackCommand.Execute(null);
            return;
        }

        AlbumArtLoader.SetScrollingActive(false);

        var converter = new Converters.ArtistImageConverter();
        // "full-null": real artwork only - never the pre-rendered default bitmap,
        // so the return flight shows the identical XAML placeholder as the
        // grid card and detail header (no asset swap/snap on landing).
        var imageSource = converter.Convert(_artistTransitionArtistName, typeof(object), "full-null", System.Globalization.CultureInfo.InvariantCulture) as ImageSource;

        LogHelper.LogInfo("HeroTransition back: starting reverse");

        await StartReverseTransition(imageSource);
    }

    // Reverse-flight image for album transitions: must be the SAME canonical
    // cover the forward flight carried and the page is showing â€” flying the
    // clicked track's own art instead visibly swaps covers at landing for
    // multi-art pseudo-albums ("Unknown Album").
    // 1) the on-screen detail art visual (pixel-exact, zero lag),
    // 2) the canonical cover track at full quality,
    // 3) the clicked track (pre-canonical fallback),
    // 4) the neutral placeholder.
    private ImageSource? ResolveReverseAlbumImage()
    {
        if (AlbumDetailHeroImage?.Source != null)
            return AlbumDetailHeroImage.Source;
        var artEl = AlbumDetailArtBorder ?? FindAlbumDetailArt();
        if (artEl is Border artBorder && artBorder.Background is ImageBrush artBrush && artBrush.ImageSource != null)
            return artBrush.ImageSource;

        var loader = AlbumArtLoader.Instance;
        MusicTrack? canonicalCover = null;
        if (ViewModel != null)
        {
            ViewModel.AlbumCoverTracks.TryGetValue(
                (_artistTransitionArtistName ?? string.Empty).Trim(),
                out canonicalCover);
        }

        MusicTrack? transitionTrack = canonicalCover ?? _albumTransitionTrack;
        if (loader != null && transitionTrack != null)
        {
            ImageSource? ready = loader.TryGetCachedAlbumArt(transitionTrack);
            if (ready != null) return ready;

            // This call is memory-only on the critical path and schedules any
            // missing full-quality decode without delaying the reverse flight.
            return loader.LoadFullAlbumArt(transitionTrack) ?? loader.GetDefaultAlbumArt();
        }

        return loader?.GetDefaultAlbumArt();
    }

    private async void AlbumDetailBack_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        _navGen = NavGate.NewNavigation();

        // Without a genuine hero ENTRY the stored source state is stale (e.g. a
        // list-entered album after an earlier hero transition) â€” fall back to a
        // plain GoBack with the standard page zoom instead of flying to a wrong card.
        if (!_albumDetailEnteredViaHero || string.IsNullOrEmpty(_artistTransitionArtistName) || _artistTransitionSourceSize.Width <= 0)
        {
            vm.GoBackCommand.Execute(null);
            return;
        }

        AlbumArtLoader.SetScrollingActive(false);

        ImageSource? imageSource = ResolveReverseAlbumImage();

        if (imageSource == null)
        {
            vm.GoBackCommand.Execute(null);
            return;
        }

        LogHelper.LogInfo($"HeroTransition back: album='{_artistTransitionArtistName}' srcW={_artistTransitionSourceSize.Width}");

        // NOTE: AlbumDetailArtBorder is intentionally NOT hidden here. The
        // flying card is staged over it in StartReverseTransition before
        // the detail view hides; hiding it now left a blank gap for the
        // whole 120ms exit phase (appear/disappear/reappear flicker).

        await StartReverseTransition(imageSource);
    }

    // Pre-stage the flying card at the detail rect BEFORE the departing
    // view hides / CurrentView switches: on the exact synchronous frame
    // the detail art disappears, the hero card is already visible there.
    private void StageHeroMediaCardAt(ImageSource? artwork, bool isCircular, Rect rect)
    {
        try
        {
            double w = Math.Max(1, rect.Width);
            double h = Math.Max(1, rect.Height);
            HeroMediaMorphBorder.Width = w;
            HeroMediaMorphBorder.Height = h;
            HeroMediaImage.Source = artwork;
            HeroArtistPlaceholder.Visibility = isCircular && artwork == null ? Visibility.Visible : Visibility.Collapsed;
            RenderOptions.SetBitmapScalingMode(HeroMediaImage, BitmapScalingMode.HighQuality);
            HeroMediaMorphBorder.Clip = isCircular
                ? new System.Windows.Media.EllipseGeometry(new Point(w / 2, h / 2), w / 2, h / 2)
                : new System.Windows.Media.RectangleGeometry(new Rect(0, 0, w, h), 18, 18);
            ArtistTransitionOverlay.Opacity = 1.0;
            ArtistTransitionOverlay.Visibility = Visibility.Visible;
            Canvas.SetLeft(HeroMediaMorphBorder, 0);
            Canvas.SetTop(HeroMediaMorphBorder, 0);
            HeroMediaScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            HeroMediaScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            HeroMediaTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            HeroMediaTranslate.BeginAnimation(TranslateTransform.YProperty, null);
            HeroMediaScale.CenterX = 0;
            HeroMediaScale.CenterY = 0;
            HeroMediaScale.ScaleX = 1;
            HeroMediaScale.ScaleY = 1;
            HeroMediaTranslate.X = rect.X;
            HeroMediaTranslate.Y = rect.Y;
            HeroMediaMorphScrim.Opacity = 0;
            HeroMediaImage.BeginAnimation(UIElement.OpacityProperty, null);
            HeroMediaImage.Opacity = 1.0;
            HeroMediaImage.Visibility = Visibility.Visible;
            HeroMediaMorphBorder.Opacity = 1.0;
            HeroMediaMorphBorder.Visibility = Visibility.Visible;
        }
        catch { }
    }

    private async System.Threading.Tasks.Task StartReverseTransition(ImageSource? imageSource)
    {
        // Block all input (clicks + Escape) until the back animation finishes.
        _isBackTransitioning = true;
        _heroTransitionPending = true;
        // No input lock / wait cursor during the return flight: scrolling
        // and interaction stay live immediately (re-entry is still guarded
        // programmatically by _isBackTransitioning).

        // Safety net: never leave input blocked (or the target artwork
        // hidden) if the animation is cancelled for any reason.
        var unblockTimer = new System.Windows.Threading.DispatcherTimer { Interval = MotionTokens.BackUnblockTimeout };
        _heroUnblockTimer = unblockTimer;
        unblockTimer.Tick += (_, _) =>
        {
            unblockTimer.Stop();
            if (!ReferenceEquals(_heroUnblockTimer, unblockTimer)) return;
            _isBackTransitioning = false;
            _heroTransitionPending = false;
            RestoreHiddenReverseCard();
            ArtistDetailContentHost.BeginAnimation(OpacityProperty, null);
            ArtistDetailContentHost.Opacity = 1;
            if (ArtistDetailContentHost.RenderTransform is TranslateTransform restoreTransform)
            {
                restoreTransform.BeginAnimation(TranslateTransform.YProperty, null);
                restoreTransform.Y = 0;
            }
            Mouse.OverrideCursor = null;
            Cursor = null;
            ResetHeroMediaFlight();
            ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
        };
        unblockTimer.Start();

        bool wasAlbumTransition = _isAlbumTransition;
        FrameworkElement departingView = wasAlbumTransition ? AlbumDetailView : ArtistDetailView;

        // Phase 1: detail metadata scales .975 + fades out in 120ms.
        await PlayDetailContentExitAsync(departingView);

        // Measure the detail artwork in hero-overlay space BEFORE hiding the
        // departing view (same Visual that hosts the flying border).
        var destArtEl = wasAlbumTransition
            ? (AlbumDetailArtBorder ?? FindAlbumDetailArt())
            : (ArtistDetailCircle ?? FindArtistDetailCircle());
        Rect destRect;
        if (destArtEl != null && destArtEl.ActualWidth > 0)
        {
            destRect = RectInHeroOverlay(destArtEl);
        }
        else if (destArtEl != null)
        {
            // Outer container not yet arranged (e.g. inner Image collapsed):
            // use its explicit 256 design size at its translated position,
            // never a stale stored rect.
            var destTopLeft = destArtEl.TranslatePoint(new Point(0, 0), ArtistTransitionOverlay);
            double destFallback = wasAlbumTransition ? Math.Max(destArtEl.Width, 256) : 256;
            destRect = new Rect(destTopLeft, new Size(destFallback, destFallback));
        }
        else
        {
            destRect = new Rect(_artistTransitionTargetPos, _artistTransitionTargetSize);
        }
        _artistTransitionTargetPos = destRect.TopLeft;
        _artistTransitionTargetSize = destRect.Size;

        ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
        ArtistTransitionOverlay.Opacity = 1;
        ResetHeroMediaFlight();
        _isAlbumTransition = wasAlbumTransition;

        // Zero-gap staging + pre-conceal arm (same synchronous frame as the
        // hide below): the flying card is already visible at destRect when
        // the detail view disappears, and the target card is concealed at
        // its first layout pass before it can paint.
        StageHeroMediaCardAt(imageSource, !wasAlbumTransition, destRect);
        if (wasAlbumTransition && ViewModel != null)
            ViewModel.ReverseConcealedAlbumKey = $"{_albumTransitionAlbumName}\u001f{_albumTransitionArtist}";

        FrameworkElement hiddenDetailView = wasAlbumTransition ? AlbumDetailView : ArtistDetailView;
        hiddenDetailView.BeginAnimation(OpacityProperty, null);
        hiddenDetailView.Opacity = 0;
        hiddenDetailView.RenderTransform = Transform.Identity;

        ViewModel?.GoBackCommand.Execute(null);

        if (departingView.Visibility == Visibility.Collapsed)
        {
            var hiddenMetadata = FindNamedDescendant(departingView, "DetailHeroMetadataPanel")
                ?? FindNamedDescendant(departingView, wasAlbumTransition ? "AlbumDetailInfo" : "ArtistDetailInfo");
            if (hiddenMetadata != null) ResetElementScaleFade(hiddenMetadata);
            ResetElementScaleFade(departingView);
        }
        RestoreDetailTrackLists();

        // Resolve + measure the target card at rest in overlay space; hide
        // ONLY its artwork element (card/text stay, text fades in at t=90ms).
        if (!ReMeasureReverseSource())
        {
            await System.Threading.Tasks.Task.Delay(16);
            try { ContentGrid.UpdateLayout(); } catch { }
            ReMeasureReverseSource();
        }
        Rect targetRect = new Rect(_artistTransitionSourcePos, _artistTransitionSourceSize);
        bool arrivedFromAlbumDetail = wasAlbumTransition &&
            string.Equals(ViewModel?.CurrentView, "artist_detail", StringComparison.Ordinal);
        RunMediaHeroFlight(imageSource, isCircular: !wasAlbumTransition, destRect, targetRect, 18, 12, 300, () =>
        {
            _heroUnblockTimer?.Stop();
            ResetHeroMediaFlight();
            RestoreHiddenReverseTargetArt();
            RestoreHiddenReverseCard();
            ArtistTransitionOverlay.Visibility = Visibility.Collapsed;
            ArtistTransitionOverlay.BeginAnimation(OpacityProperty, null);
            ArtistTransitionOverlay.Opacity = 1;
            _isAlbumTransition = false;
            _albumTransitionTrack = null;
            _heroTransitionPending = false;
            _isBackTransitioning = false;
            Mouse.OverrideCursor = null;
            Cursor = null;
            if (string.Equals(ViewModel?.CurrentView, "artist_detail", StringComparison.Ordinal))
            {
                ArtistDetailView.BeginAnimation(OpacityProperty, null);
                ArtistDetailView.Opacity = 1;
            }
            // Album detour landed back on the artist page: restore the
            // stashed artist hero state so the NEXT back still flies.
            if (wasAlbumTransition && _stashedArtistHero != null &&
                string.Equals(ViewModel?.CurrentView, "artist_detail", StringComparison.Ordinal))
            {
                var s = _stashedArtistHero.Value;
                _artistTransitionArtistName = s.Name;
                _artistTransitionSourcePos = s.Pos;
                _artistTransitionSourceSize = s.Size;
                _isAlbumTransition = false;
                _albumTransitionTrack = s.Track;
                _artistDetailEnteredViaHero = s.ArtistViaHero;
                _albumDetailEnteredViaHero = s.AlbumViaHero;
                _stashedArtistHero = null;
            }
        }, trackElement: _hiddenReverseTargetArt);
    }

    private void SuppressReturningViewEntrance()
    {
        foreach (var panel in new[] { TabContent_Artists, TabContent_Albums, TabContent_Songs, TabContent_Genres, TabContent_Folders, TabSlideHost, ArtistDetailAlbumsPanel })
        {
            if (panel == null) continue;
            try
            {
                panel.BeginAnimation(UIElement.OpacityProperty, null);
                panel.Opacity = 1;
                panel.RenderTransform = Transform.Identity;
                // Forward fade-out disabled hit testing on the departing
                // panel; restore it here so tabs are clickable on return.
                panel.IsHitTestVisible = true;
            }
            catch { }
        }
        SuppressHomeEntranceTransforms();
    }

    private bool ReMeasureReverseSource()
    {
        // NOTE: never restore the concealed destination artwork here. It
        // stays at Opacity=0 continuously from the pre-conceal watcher /
        // first hide until the flight completes (or aborts/supersedes);
        // restoring mid-flight caused the appear-disappear-reappear flicker.
        string name = _artistTransitionArtistName;
        if (string.IsNullOrEmpty(name)) return false;

        // The returning view must be at its resting layout before measuring:
        // any entrance slide/scale still running offsets the target rect.
        SuppressReturningViewEntrance();
        try { ContentGrid.UpdateLayout(); } catch { }

        FrameworkElement? card = null;
        FrameworkElement? circle = null;
        // Prefer the currently visible artists host (Library ARTISTS tab or the
        // standalone Artists page) so the return target is measured on the
        // exact surface the user lands on, with its containers generated.
        foreach (var host in new UIElement[] { TabContent_Artists, MainArtistsScroll })
        {
            if (host == null || host.Visibility != Visibility.Visible) continue;
            try { host.UpdateLayout(); } catch { }
            var hit = FindHeroSourceCard(host, name, _isAlbumTransition);
            if (hit != null)
            {
                card = hit.Value.Card;
                circle = hit.Value.Circle;
                break;
            }
        }
        if (card == null || circle == null)
        {
            foreach (UIElement child in ContentGrid.Children)
            {
                var hit = FindHeroSourceCard(child, name, _isAlbumTransition);
                if (hit != null)
                {
                    card = hit.Value.Card;
                    circle = hit.Value.Circle;
                    break;
                }
            }
        }

        if (card == null || circle == null || !circle.IsVisible)
            return false; // Card not realized (scrolled out) - keep the stored position.
        if (circle.ActualWidth <= 0 && circle.DesiredSize.Width <= 0)
            return false; // Not yet arranged - keep the stored position (retry path re-measures).

        try
        {
            if (card.RenderTransform is ScaleTransform cardScale)
            {
                cardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                cardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                cardScale.ScaleX = 1;
                cardScale.ScaleY = 1;
            }
            else if (card.RenderTransform is TransformGroup cardGroup)
            {
                foreach (var child in cardGroup.Children)
                {
                    if (child is ScaleTransform childScale)
                    {
                        childScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                        childScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                        childScale.ScaleX = 1;
                        childScale.ScaleY = 1;
                    }
                }
            }
            try { ContentGrid.UpdateLayout(); } catch { }
            // Measure the TRUE outer circular container (never the inner image):
            // if ActualWidth still reads stale/zero after layout, fall back to
            // its DesiredSize so the return flight lands at full card size.
            var measured = RectInHeroOverlay(circle);
            if (measured.Width <= 0 || measured.Height <= 0)
            {
                double fallbackSize = Math.Max(circle.DesiredSize.Width, circle.DesiredSize.Height);
                if (fallbackSize <= 0) return false;
                var circleTopLeft = circle.TranslatePoint(new Point(0, 0), ArtistTransitionOverlay);
                measured = new Rect(circleTopLeft, new Size(fallbackSize, fallbackSize));
            }
            _artistTransitionSourcePos = measured.TopLeft;
            _artistTransitionSourceSize = measured.Size;
        }
        catch
        {
            return false; // Disconnected visual - keep the stored position.
        }

        // Hide ONLY the artwork element for the whole flight; the card and
        // its text fade in from t=90ms over 210ms underneath the flying tile.
        _hiddenReverseTargetArt = circle;
        circle.BeginAnimation(UIElement.OpacityProperty, null);
        circle.Opacity = 0;
        _hiddenReverseCardTexts.Clear();
        if ((card as Border)?.Child is Panel cardPanel)
        {
            foreach (var text in cardPanel.Children.OfType<TextBlock>())
            {
                _hiddenReverseCardTexts.Add(text);
                text.BeginAnimation(UIElement.OpacityProperty, null);
                text.Opacity = 0;
                var fadeIn = MotionTokens.SplineAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(210), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
                fadeIn.BeginTime = TimeSpan.FromMilliseconds(90);
                Timeline.SetDesiredFrameRate(fadeIn, 120);
                text.BeginAnimation(UIElement.OpacityProperty, fadeIn, HandoffBehavior.SnapshotAndReplace);
            }
        }
        return true;
    }

    private void RestoreHiddenReverseTargetArt()
    {
        if (_hiddenReverseTargetArt is { } art)
        {
            art.BeginAnimation(OpacityProperty, null);
            // ClearValue (not Opacity=1): removes the local hide so the
            // reverse-conceal MultiBinding owns Opacity again — with the
            // conceal key already cleared it evaluates to 1 immediately,
            // and future flights conceal correctly instead of being
            // overridden by a stale local 1.
            art.ClearValue(UIElement.OpacityProperty);
            _hiddenReverseTargetArt = null;
        }
        foreach (var text in _hiddenReverseCardTexts)
        {
            text.BeginAnimation(UIElement.OpacityProperty, null);
            text.Opacity = 1;
        }
        _hiddenReverseCardTexts.Clear();
    }

    private (FrameworkElement Card, FrameworkElement Circle)? FindHeroSourceCard(
        DependencyObject root, string name, bool album)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Border { DataContext: MusicTrack t, IsVisible: true } b &&
                b.Child is StackPanel sp && sp.Children.Count > 0 &&
                sp.Children[0] is FrameworkElement sq &&
                sq.ActualWidth > 0 && sq.ActualHeight > 0 &&
                Math.Abs(sq.ActualWidth - sq.ActualHeight) < 1.0)
            {
                bool match = album
                    ? string.Equals(t.Album, name, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(t.Artist, name, StringComparison.OrdinalIgnoreCase);
                if (!match) goto nextChild;

                // Artist cards clip their square with an ellipse; album cards do not.
                // Album and genre cards are structurally identical (Grid 150 +
                // ClipToBounds), but only album cards hold the artwork Image â€” the
                // discriminator that keeps a genre card from stealing the match.
                // After the Border+ImageBrush refactor the artwork carriers are
                // brush-background Borders (albums: the square Border itself;
                // artists: rounded Borders inside the wrapper Grid), so those
                // are accepted alongside the legacy Image/ellipse shapes.
                if (album)
                {
                    if (sq.Clip is EllipseGeometry) goto nextChild;
                    bool hasArtImage = false;
                    if (sq is System.Windows.Controls.Grid g)
                    {
                        foreach (var gc in g.Children)
                            if (gc is Image) { hasArtImage = true; break; }
                    }
                    else if (sq is Border coverBox && coverBox.Child is Image)
                    {
                        hasArtImage = true;
                    }
                    else if (sq is Border brushBox && brushBox.Background is ImageBrush)
                    {
                        hasArtImage = true;
                    }
                    if (!hasArtImage) goto nextChild;
                }
                else if (sq.Clip is not EllipseGeometry)
                {
                    bool hasBrushBorder = false;
                    if (sq is System.Windows.Controls.Grid ag)
                    {
                        foreach (var ac in ag.Children)
                            if (ac is Border ab && ab.Background is ImageBrush) { hasBrushBorder = true; break; }
                    }
                    if (!hasBrushBorder) goto nextChild;
                }

                return (b, sq);
            }
            if (album && child is Border { DataContext: MusicTrack t2, IsVisible: true } b2 &&
                b2.Child is StackPanel sp2 && sp2.Children.Count > 0 &&
                sp2.Children[0] is Border artBox &&
                Math.Abs(artBox.Width - 148) < 0.5 && artBox.ActualWidth > 0 &&
                artBox.Child is Image &&
                string.Equals(t2.Album, name, StringComparison.OrdinalIgnoreCase))
            {
                // Artist-page album card (140x140 art box holding the Image) â€” the
                // reverse morph re-measures here so it lands back on the same card.
                return (b2, artBox);
            }
        nextChild:
            var hit = FindHeroSourceCard(child, name, album);
            if (hit != null) return hit;
        }
        return null;
    }

    private void RestoreHiddenReverseCard()
    {
        // Single restore choke point for reverse concealment: clearing the
        // binding key flips the destination artwork back to Opacity=1 in
        // the same synchronous block as the hero collapse. (The card itself
        // is never hidden whole - only its artwork element and texts are.)
        if (ViewModel != null) ViewModel.ReverseConcealedAlbumKey = string.Empty;
        RestoreHiddenReverseTargetArt();
    }

    private void ArtistAlbum_Click(object sender, MouseButtonEventArgs e)
    {
        // Same shared-element hero as the albums-grid cards; falls back to a
        // plain navigation if the template ever stops being a card Border.
        if (sender is Border { DataContext: MusicTrack dataContext } border)
            BeginAlbumHeroFromCard(border, dataContext);
        else if (sender is FrameworkElement { DataContext: MusicTrack track })
            ViewModel?.NavigateToAlbum(track.Album, track.Artist, track);
    }

    private void AlbumListRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
            ViewModel?.NavigateToAlbum(dataContext.Album, dataContext.Artist, dataContext);
    }

    private void AlbumDetailTrack_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
            ViewModel?.PlayTrackCommand.Execute(dataContext);
    }

    private void PlayArtist_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel?.PlayArtistCommand.Execute(null);
    }

    private void ShuffleArtist_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel?.ShuffleArtistCommand.Execute(null);
    }

    private void AddArtistToQueue_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel?.AddArtistToQueueCommand.Execute(null);
    }

    private void AddArtistToPlaylist_Click(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel != null && ViewModel.ArtistDetailTracks.Count > 0)
        {
            ViewModel.PendingTracksToAdd = ViewModel.ArtistDetailTracks.ToList();
            ViewModel.OpenPlaylistSelectCommand.Execute(null);
        }
    }

    private void AddAlbumToPlaylist_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null && ViewModel.AlbumDetailTracks.Count > 0)
        {
            ViewModel.PendingTracksToAdd = ViewModel.AlbumDetailTracks.ToList();
            ViewModel.OpenPlaylistSelectCommand.Execute(null);
        }
    }

    private void SearchResult_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
            ViewModel?.PlayTrackCommand.Execute(dataContext);
    }

    private static T? FindVisualParent<T>(DependencyObject child) where T : DependencyObject
    {
        var parent = VisualTreeHelper.GetParent(child);
        while (parent != null)
        {
            if (parent is T typed) return typed;
            parent = VisualTreeHelper.GetParent(parent);
        }
        return null;
    }

    private void QueueItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Don't start drag/swipe if user clicked directly on an interactive button (play, remove)
        if (e.OriginalSource is DependencyObject dep && FindVisualParent<Button>(dep) != null)
        {
            return;
        }

        // Clean up any stale drag if one somehow remained active
        if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
        {
            CancelQueueDrag("NewMouseDownWhileActive");
        }

        _queueDragStart = e.GetPosition(null);
        _queuePressActive = true;
        _queueIsDragging = false;
        _queueIsSwiping = false;
        _queueSwipeConsumed = false;
        _queueDragVisual = null;
        _queueDraggedTrack = null;
        _queueDragFromIndex = -1;
        _queueDragOriginalIndex = -1;
        _queueCurrentDropIndex = -1;
        _lastDisplacedTargetIndex = -1;
        StopAutoScroll();

        if (sender is FrameworkElement fe)
        {
            ResetQueueItemVisual(fe);
            _queueCapturedElement = fe;
            // Capture the mouse right away so rapid movements NEVER escape the item!
            fe.CaptureMouse();
        }
        e.Handled = false;
    }

    private void QueueItem_MouseMove(object sender, MouseEventArgs e)
    {
        // Cache the routed pointer position for the (rare) no-GetCursorPos
        // fallback and for swipe initiation. This is skipped once the drag is
        // live: a recycled container under capture answers e.GetPosition with
        // its OLD slot â€” the source row â€” and would feed a stale position.
        if (QueueDragCanvas != null && !_queueIsDragging)
            _queueDragCanvasMouse = e.GetPosition(QueueDragCanvas);

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _queuePressActive = false;
            return;
        }

        if (sender is not FrameworkElement fe) return;
        MusicTrack? track = fe.DataContext as MusicTrack;
        if (track == null) return;

        Point pos = e.GetPosition(null);
        double dx = pos.X - _queueDragStart.X;
        double dy = pos.Y - _queueDragStart.Y;
        double adx = Math.Abs(dx);
        double ady = Math.Abs(dy);
        double dist = Math.Sqrt(dx * dx + dy * dy);

        if (!_queueIsDragging && !_queueIsSwiping)
        {
            // Initiation needs a live press: after any cleanup (commit/cancel)
            // the physical button may still be held while the gesture is over â€”
            // without this guard those moves re-arm phantom drags/swipes from
            // the stale anchor (double cancels, ghost visuals, stray removes).
            if (!_queuePressActive) return;
            // Post-drop cooldown: block re-initiation for 300 ms after any drop/cancel
            // so that the MouseMove flooding from ReleaseMouseCapture can't spawn a
            // ghost drag on the row that just received the dropped card.
            if (Environment.TickCount64 < _queueDropCooldownUntil) return;
            // Enforce intentional drag threshold before entering drag state
            if (dist < 8.0) return;

            if (adx > 16 && adx > ady * 2.0 && dx > 0)
            {
                _queueIsSwiping = true;
            }
            else if (dist >= 8.0)
            {
                // Reorder is index-based on the full Queue; a filtered view
                // shows a subset in view order, so drops would land on wrong
                // tracks. Reorder only on the unfiltered list (click to play
                // and swipe to remove are object-based and stay enabled).
                if (ViewModel != null && !string.IsNullOrWhiteSpace(ViewModel.QueueFilterText))
                    return;
                // If the drawer open animation (scale 0.88â†’1) is still running,
                // do NOT snap to 1.0 instantly â€” that pop reads as "the queue
                // grew the moment I grabbed it". Spring the remaining distance
                // smoothly instead; a panel that is already at 1.0 just stays.
                if (QueueDrawerScale != null)
                {
                    double curX = QueueDrawerScale.ScaleX;
                    double curY = QueueDrawerScale.ScaleY;
                    if (Math.Abs(curX - 1.0) > 0.001 || Math.Abs(curY - 1.0) > 0.001)
                    {
                        var spring = new System.Windows.Media.Animation.DoubleAnimation(
                            curX, 1.0, TimeSpan.FromMilliseconds(120))
                        {
                            EasingFunction = new System.Windows.Media.Animation.CubicEase
                            { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
                            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop
                        };
                        spring.Completed += (_, _) =>
                        {
                            if (QueueDrawerScale == null) return;
                            QueueDrawerScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                            QueueDrawerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                            QueueDrawerScale.ScaleX = 1.0;
                            QueueDrawerScale.ScaleY = 1.0;
                        };
                        QueueDrawerScale.BeginAnimation(ScaleTransform.ScaleXProperty, spring);
                        QueueDrawerScale.BeginAnimation(ScaleTransform.ScaleYProperty, spring);
                    }
                    else
                    {
                        QueueDrawerScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                        QueueDrawerScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                        QueueDrawerScale.ScaleX = 1.0;
                        QueueDrawerScale.ScaleY = 1.0;
                    }
                }
                _queueIsDragging = true;
                _queueDraggedTrack = track;

                // Accurately resolve item index from its container to prevent duplicate-track identity confusion
                var lbi = FindVisualParent<ListBoxItem>(fe);
                int resolvedIndex = (lbi != null && QueueListBox != null)
                    ? QueueListBox.ItemContainerGenerator.IndexFromContainer(lbi)
                    : (ViewModel?.Queue.IndexOf(track) ?? -1);

                _queueDragOriginalIndex = resolvedIndex;
                _queueDragFromIndex = resolvedIndex;
                _queueCurrentDropIndex = resolvedIndex;
                _lastDisplacedTargetIndex = resolvedIndex;
                // Build O(1) trackâ†’index cache once â€” used by RehydrateQueueContainerDisplacement
                // to avoid O(n) Queue.IndexOf on every recycled container during auto-scroll.
                BuildQueueIndexCache();

                // Cache QueueListBox position in canvas space once at DragStart.
                // TranslatePoint goes through the ScaleTransform and is sensitive
                // to every layout pass (ScrollToVerticalOffset triggers one per
                // frame) â€” reading it each frame made posInListBox.Y jitter by
                // 1-3px even with a motionless cursor, flipping the gap index.
                if (QueueListBox != null && QueueDragCanvas != null)
                {
                    Point lt = QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas);
                    _queueListTopCache = lt.Y;
                    _queueListLeftCache = lt.X;
                    _queueAutoScrollViewer ??= FindScrollViewer(QueueListBox);
                    _queueEstimatedOffset = _queueAutoScrollViewer?.VerticalOffset ?? 0.0;
                    MeasureQueueRowPitch();
                }

                StartQueueDragAdorner(fe, track);
                StartAutoScroll();
                fe.Cursor = Cursors.SizeAll;
                // Transfer capture from the row-border to QueueListBox (a permanent
                // non-virtualizing element). The Release fires QueueItem_LostMouseCapture
                // synchronously â€” suppress its recapture logic during this transfer.
                _isTransferringCapture = true;
                if (fe.IsMouseCaptured) fe.ReleaseMouseCapture();
                if (QueueListBox != null && !QueueListBox.IsMouseCaptured)
                {
                    QueueListBox.CaptureMouse();
                    _queueCapturedElement = QueueListBox;
                }
                _isTransferringCapture = false;
                // Keep the drag cursor over the whole drawer surface (the row
                // border's SizeAll only applies while the pointer is over the
                // row itself â€” past the bottom edge it reverts to the default
                // arrow right where the gap keeps scrolling).
                if (QueueDrawerOverlay != null) QueueDrawerOverlay.Cursor = Cursors.SizeAll;
                SetQueueItemVisibility(resolvedIndex, hidden: true);
                HideDropPlaceholder();
                LogHelper.LogInfo($"[QUEUE_DRAG] DragStart: track='{track.Title}' index={_queueDragOriginalIndex}");
                return;
            }
        }

        if (_queueIsDragging)
        {
            // QueueListBox_PreviewMouseMove receives all mouse moves for the list and captured pointer.
            // Suppress duplicate calls here to avoid dual updates in the same frame.
            return;
        }

        if (_queueIsSwiping && !_queueSwipeConsumed)
        {
            double offset = Math.Max(0, dx);
            var translate = FindTranslateTransform(fe);
            if (translate != null) translate.X = Math.Min(offset, 170);
            fe.Opacity = 1.0 - Math.Min(offset / 260.0, 0.5);
            if (offset > 100)
            {
                _queueSwipeConsumed = true;
                AnimateSwipeOut(fe, track);
            }
        }
    }

    // List-level move pump for an active drag: tunneling preview fires for any
    // route passing through the ListBox, no matter which element currently
    // holds mouse capture (source row, re-captured fallback, or none after
    // virtualization recycled the source row). Without this, the dragged card
    // freezes wherever updates stopped (e.g. pinned at the bottom) and the
    // drop commits a stale index. Row handlers stay as-is (swipe + initiation).
    private void QueueListBox_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_queueIsDragging || _queueDraggedTrack == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) return;
        if (QueueDragCanvas != null) _queueDragCanvasMouse = e.GetPosition(QueueDragCanvas);
        // While auto-scrolling is active, AdvanceQueueAutoScroll (on CompositionTarget.Rendering)
        // drives the visual updates synchronized to vsync. Suppress redundant mid-frame calls to avoid vibration.
        if (_queueAutoScrollActive) return;
        UpdateQueueDragVisual(_queueDraggedTrack);
    }

    private void QueueItem_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;

        if (fe.IsMouseCaptured) fe.ReleaseMouseCapture();
        _queueCapturedElement = null;
        _queuePressActive = false;

        if (_queueIsDragging)
        {
            CommitQueueDrag();
            return;
        }

        if (_queueIsSwiping)
        {
            var translate = FindTranslateTransform(fe);
            if (translate != null)
            {
                double currentX = translate.X;
                var anim = new System.Windows.Media.Animation.DoubleAnimation(currentX, 0,
                    TimeSpan.FromMilliseconds(180))
                {
                    EasingFunction = new System.Windows.Media.Animation.CubicEase
                    { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                };
                translate.BeginAnimation(TranslateTransform.XProperty, anim);
            }
            var fadeAnim = new System.Windows.Media.Animation.DoubleAnimation(fe.Opacity, 1.0,
                TimeSpan.FromMilliseconds(180));
            fe.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
            fe.Cursor = Cursors.Hand;
            _queueIsSwiping = false;
            return;
        }

        Point pos = e.GetPosition(null);
        double dx = Math.Abs(pos.X - _queueDragStart.X);
        double dy = Math.Abs(pos.Y - _queueDragStart.Y);
        double dist = Math.Sqrt(dx * dx + dy * dy);
        _queueIsDragging = false;
        _queueIsSwiping = false;

        if (dist < 6.0)
        {
            if (fe.DataContext is MusicTrack t)
            {
                fe.Cursor = Cursors.Hand;
                ViewModel?.PlayQueueTrackCommand.Execute(t);
                return;
            }
        }
    }

    private void QueueItem_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isCommittingDrop || _isCleaningUpDrag) return;
        // Suppress during deliberate capture transfer to QueueListBox at DragStart.
        if (_isTransferringCapture) return;
        // While inactive the OS owns capture churn â€” verdict belongs to OnWindowActivated.
        if (!IsActive) return;
        if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
        {
            // If QueueListBox already holds capture, this LostCapture fired because
            // we deliberately released the row-border during the DragStart transfer.
            // Do NOT recapture to the border â€” QueueListBox is the intended owner.
            if (_queueIsDragging && QueueListBox != null && QueueListBox.IsMouseCaptured)
            {
                _queueCapturedElement = QueueListBox;
                return;
            }

            // Button still down: capture died because virtualization recycled
            // the source row â€” re-capture to QueueListBox (stable, non-virtualizing).
            if (_queueIsDragging && Mouse.LeftButton == MouseButtonState.Pressed &&
                _queueDraggedTrack != null && QueueListBox != null)
            {
                try
                {
                    if (!QueueListBox.IsMouseCaptured)
                    {
                        QueueListBox.CaptureMouse();
                        _queueCapturedElement = QueueListBox;
                        LogHelper.LogInfo("[QUEUE_DRAG] Recapture -> QueueListBox");
                        return;
                    }
                }
                catch { }
            }
            LogHelper.LogInfo("[QUEUE_DRAG] DragCancel.LostCapture (QueueItem)");
            CancelQueueDrag("LostCapture");
        }
    }

    private void QueueItem_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is FrameworkElement fe)
        {
            if (_queueIsDragging && _queueDraggedTrack != null)
            {
                RehydrateQueueContainerDisplacement(fe, animateIfTrackMatches: false);
            }
            else
            {
                ResetQueueItemVisual(fe);
            }
        }
    }

    private void Window_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isCommittingDrop || _isCleaningUpDrag) return;
        // While inactive (Alt-Tabbed away) capture loss is expected OS behavior,
        // not a user abort â€” leave the verdict to OnWindowActivated.
        if (!IsActive) return;
        if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
        {
            // A live drag whose button is still down is owned by the row-level
            // handler (re-capture or cancel) â€” never double-cancel from here.
            if (_queueIsDragging && Mouse.LeftButton == MouseButtonState.Pressed) return;
            LogHelper.LogInfo("[QUEUE_DRAG] DragCancel.LostCapture (Window)");
            CancelQueueDrag("LostCapture");
        }
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        CloseActionFlyout();
        CloseSpeedPitchPopupImmediate();
        if (AddToPlaylistPopup.IsOpen || _isClosingPlaylistPopup)
            CancelPlaylistPopupCloseAnimation();
        // A drag survives deactivation (Alt-Tab mid-gesture): cancelling here
        // is what snapped the card back and reverted the cursor every time the
        // window lost focus. The verdict is deferred to OnWindowActivated,
        // which cancels only if the button was released while away.
        if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
        {
            LogHelper.LogInfo("[QUEUE_DRAG] Deactivated during drag â€” verdict deferred to Activated");
        }
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        // Returning to the window (Alt-Tab back, tray restore) counts as
        // activity: background jobs must cancel instead of meeting the user
        // with CPU-heavy work already in flight.
        SmoothScrollHelper.MarkInteraction();
        // A drag that survived deactivation resumes iff the button is still
        // held; a release while away safely cancels instead.
        if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed)
            {
                LogHelper.LogInfo("[QUEUE_DRAG] DragCancel.WindowActivated (MouseNotPressed)");
                CancelQueueDrag("WindowActivated");
            }
            else if (_queueIsDragging)
            {
                LogHelper.LogInfo("[QUEUE_DRAG] Resumed after Activated (button held)");
            }
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        CloseSpeedPitchPopupImmediate();
        if (WindowState == WindowState.Minimized)
        {
            // Same as deactivation: defer the verdict to OnWindowActivated.
            if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
            {
                LogHelper.LogInfo("[QUEUE_DRAG] Minimized during drag — verdict deferred to Activated");
            }
            return;
        }

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() =>
        {
            UpdateNativeCaptionButtonCutout();
            _glassDirty = false;
            RebuildGlassBackdropCache();
        }));

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (WindowState == WindowState.Minimized) return;
            ResetAllGridTransitionStates();
            var (activeScroller, activeItems, activePanel, _) = FindActiveCollectionGrid();
            if (activeScroller != null)
            {
                activePanel?.InvalidateMeasure();
                activePanel?.InvalidateArrange();
                activeItems?.UpdateLayout();
                activeScroller.UpdateLayout();
            }
        }));
    }

    private void Window_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;

        // Always clear the drop indicator line on any left mouse release
        HideDropPlaceholder();

        if (_queueIsDragging)
        {
            // A release always commits where the CARD points: recompute the gap
            // fresh from the clamped aim point (same ClampDropY the visual uses),
            // so a drop past the edge lands at the edge â€” never snaps back.
            // Genuine aborts stay explicit: Escape key, drawer close, or a
            // release while away ( arbitrated on re-activation).
            if (QueueListBox != null)
            {
                try
                {
                    double h = QueueListBox.ActualHeight;
                    if (h > 0)
                    {
                        double cardListY = 0;
                        if (_queueDragVisual != null && QueueDragCanvas != null)
                        {
                            double listTop = QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas).Y;
                            cardListY = _queueDragVisual.CurrentY - listTop;
                        }
                        else
                        {
                            cardListY = Mouse.GetPosition(QueueListBox).Y - 28;
                        }
                        double aimY = Math.Max(0, cardListY + 28);
                        _queueCurrentDropIndex = GetQueueGapIndexFromMouse(ClampDropY(aimY, h));
                        LogHelper.LogInfo($"[QUEUE_DRAG] ReleaseDBG from={_queueDragOriginalIndex} gap={_queueCurrentDropIndex} yL={Mouse.GetPosition(QueueListBox).Y:F1} cardListY={cardListY:F1} aim={aimY:F1} listH={h:F1}");
                    }
                }
                catch { }
                CommitQueueDrag();
            }
            else
            {
                CancelQueueDrag("DroppedOutsideQueue");
            }
        }
        else if (_queueDragVisual != null)
        {
            CancelQueueDrag("StaleDragOnMouseUp");
        }
    }

    // The card is clamped inside the list (see dragTop clamp) while the cursor
    // may run past the panel edge on a fast flick. The gap â€” and the drop â€”
    // must follow the CARD (what the user sees), so clamp the aim point to the
    // card's travel range: [18, listH-30] mirrors cardTop in [listTop-10,
    // listBottom-58] plus the 28px cursor-to-card offset.
    private static double ClampDropY(double y, double listH)
    {
        double lo = 20.0, hi = listH - 24.0;
        if (hi < lo) return listH / 2.0;
        return Math.Max(lo, Math.Min(hi, y));
    }

    private void UpdateQueueDragVisual(MusicTrack track)
    {
        if (QueueDragCanvas == null || QueueListBox == null || ViewModel == null) return;
        if (_queueDragVisual == null) return;

        Point posInCanvas;
        bool physOutside = true; double physWinY = double.NaN;
        Point physScreen = default;
        bool physKnown = TryGetPhysicalPoint(out physScreen, out physOutside, out physWinY);
        if (physKnown)
        {
            posInCanvas = QueueDragCanvas.PointFromScreen(physScreen);
        }
        else
        {
            posInCanvas = _queueDragCanvasMouse;
            if (double.IsNaN(posInCanvas.X) || double.IsNaN(posInCanvas.Y))
                posInCanvas = Mouse.GetPosition(QueueDragCanvas);
        }

        double listH = QueueListBox.ActualHeight;
        double listW = QueueListBox.ActualWidth;
        double listTop  = double.IsNaN(_queueListTopCache)  ? QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas).Y : _queueListTopCache;
        double listLeft = double.IsNaN(_queueListLeftCache) ? QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas).X : _queueListLeftCache;

        // Bound the card strictly inside QueueListBox boundaries with clean padding
        double visualH = _queueDragVisual.ActualHeight > 0 ? _queueDragVisual.ActualHeight : 56;
        double minDragTop = listTop + 4;
        double maxDragTop = listTop + listH - visualH - 4;
        if (maxDragTop < minDragTop) maxDragTop = minDragTop;
        double dragTop = Math.Clamp(posInCanvas.Y - 28, minDragTop, maxDragTop);

        Point posInListBox = new Point(posInCanvas.X - listLeft, posInCanvas.Y - listTop);
        double centerX = listLeft + 10;

        _queueDragVisual.SetPosition(centerX, dragTop);

        int newIndex = GetQueueGapIndexFromMouse(ClampDropY(posInListBox.Y, listH));
        _queueCurrentDropIndex = newIndex;

        int fromIndex = _queueDragOriginalIndex;
        int rawTarget = newIndex > fromIndex ? newIndex - 1 : newIndex;
        rawTarget = Math.Clamp(rawTarget, 0, Math.Max(0, ViewModel.Queue.Count - 1));

        // Rate-limiter: only commit rawTarget after it has been stable for â‰¥2 calls during auto-scroll
        int targetIndex;
        if (rawTarget == _queuePendingTargetIndex)
        {
            _queuePendingTargetStable++;
        }
        else
        {
            _queuePendingTargetIndex = rawTarget;
            _queuePendingTargetStable = 1;
        }

        if (_queueAutoScrollActive)
            targetIndex = _queuePendingTargetStable >= 2 ? rawTarget : _lastDisplacedTargetIndex;
        else
            targetIndex = rawTarget;
        if (targetIndex < 0) targetIndex = rawTarget;

        bool targetChanged = targetIndex != _lastDisplacedTargetIndex;
        if (targetChanged)
        {
            _lastDisplacedTargetIndex = targetIndex;
            ApplyNeighborDisplacement(fromIndex, targetIndex, animate: true);
        }
        HideDropPlaceholder();

        // Auto-scroll control: only engage if pointer is near top/bottom and list has room to scroll
        var sv = _queueAutoScrollViewer ??= FindScrollViewer(QueueListBox);
        double maxOff = sv?.ScrollableHeight ?? 0;
        if (maxOff <= 0 && ViewModel.Queue.Count > 0)
        {
            double estimatedTotalH = ViewModel.Queue.Count * _queueRowPitch;
            maxOff = Math.Max(0, estimatedTotalH - (sv?.ViewportHeight > 0 ? sv.ViewportHeight : listH));
        }

        double curOff = !double.IsNaN(_queueEstimatedOffset) ? _queueEstimatedOffset : (sv?.VerticalOffset ?? 0);
        bool canScrollUp = curOff > 0.5;
        bool canScrollDown = maxOff > 0 && curOff < maxOff - 0.5;
        bool horizInRange = posInListBox.X >= -60 && posInListBox.X <= listW + 60;

        bool wantScrollUp   = horizInRange && posInListBox.Y < 40 && canScrollUp;
        bool wantScrollDown  = horizInRange && posInListBox.Y > listH - 40 && canScrollDown;

        if (wantScrollUp || wantScrollDown)
        {
            if (!_queueAutoScrollActive)
                StartAutoScroll();
        }
        else
        {
            if (_queueAutoScrollActive)
                StopAutoScroll();
        }
    }

    private static double CalculateExpectedDisplacement(int itemIndex, int fromIndex, int targetIndex)
    {
        if (itemIndex < 0 || fromIndex < 0 || targetIndex < 0 || fromIndex == targetIndex)
            return 0.0;
        if (itemIndex == fromIndex)
            return 0.0;

        const double rowHeight = 60.0;
        if (targetIndex > fromIndex)
        {
            // Dragging DOWN: rows between fromIndex + 1 and targetIndex slide UP by 60px
            if (itemIndex > fromIndex && itemIndex <= targetIndex)
                return -rowHeight;
        }
        else if (targetIndex < fromIndex)
        {
            // Dragging UP: rows between targetIndex and fromIndex - 1 slide DOWN by 60px
            if (itemIndex >= targetIndex && itemIndex < fromIndex)
                return rowHeight;
        }
        return 0.0;
    }

    private void RehydrateQueueContainerDisplacement(FrameworkElement containerOrBorder, bool animateIfTrackMatches)
    {
        if (!_queueIsDragging || ViewModel == null || QueueListBox == null) return;
        var border = containerOrBorder as Border ?? FindQueueItemBorder(containerOrBorder);
        if (border == null) return;

        var track = (border.DataContext ?? (containerOrBorder as FrameworkElement)?.DataContext) as MusicTrack;
        if (track == null) return;

        // If this container hosts the currently dragged track
        if (_queueDraggedTrack != null && ReferenceEquals(track, _queueDraggedTrack))
        {
            if (border.Opacity != 0.0)
            {
                if (border.HasAnimatedProperties) border.BeginAnimation(UIElement.OpacityProperty, null);
                border.Opacity = 0.0;
            }
            // Use cached TranslateTransform
            var translateSource = GetOrCacheTranslateTransform(border);
            if (translateSource != null)
            {
                if (translateSource.HasAnimatedProperties)
                {
                    translateSource.BeginAnimation(TranslateTransform.XProperty, null);
                    translateSource.BeginAnimation(TranslateTransform.YProperty, null);
                }
                if (translateSource.X != 0.0) translateSource.X = 0;
                if (translateSource.Y != 0.0) translateSource.Y = 0;
            }
            border.Tag = null;
            return;
        }
        else
        {
            if (border.Opacity < 1.0)
            {
                if (border.HasAnimatedProperties) border.BeginAnimation(UIElement.OpacityProperty, null);
                border.Opacity = 1.0;
            }
        }

        // O(1) trackâ†’index lookup from pre-built drag cache.
        // Falls back to IndexFromContainer + Queue.IndexOf only on a cache miss
        // (first-frame edge case before BuildQueueIndexCache completes).
        int itemIndex;
        if (!_queueIndexCache.TryGetValue(track, out itemIndex) || itemIndex < 0)
        {
            var lbi2 = FindVisualParent<ListBoxItem>(border);
            itemIndex = -1;
            if (lbi2 != null)
                itemIndex = QueueListBox.ItemContainerGenerator.IndexFromContainer(lbi2);
            if (itemIndex < 0)
                itemIndex = ViewModel.Queue.IndexOf(track);
        }
        if (itemIndex < 0) return;

        int fromIndex = _queueDragOriginalIndex;
        int targetIndex = _lastDisplacedTargetIndex;
        double expectedY = CalculateExpectedDisplacement(itemIndex, fromIndex, targetIndex);

        // Use cached TranslateTransform â€” avoids repeated VisualTree walks
        var translate = GetOrCacheTranslateTransform(border);
        if (translate == null) return;

        bool canAnimate = false;
        if (border.Tag is ValueTuple<MusicTrack, double> prev)
        {
            if (ReferenceEquals(prev.Item1, track))
            {
                if (Math.Abs(prev.Item2 - expectedY) < 0.5 && Math.Abs(translate.Y - expectedY) < 0.5)
                    return;
                canAnimate = animateIfTrackMatches;
            }
        }

        border.Tag = (track, expectedY);

        if (canAnimate && Math.Abs(translate.Y - expectedY) > 0.5)
        {
            // Shared QuinticEaseOut â€” no GC allocation per animation
            var anim = new System.Windows.Media.Animation.DoubleAnimation(translate.Y, expectedY,
                TimeSpan.FromMilliseconds(170))
            {
                EasingFunction = _gapEasing
            };
            translate.BeginAnimation(TranslateTransform.YProperty, anim);
        }
        else
        {
            if (translate.HasAnimatedProperties)
                translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = expectedY;
        }
    }

    // Build O(1) trackâ†’index lookup table. Called once at DragStart.
    // During the drag, Queue order is frozen (commit only on drop), so
    // this snapshot stays valid for the entire drag session.
    private void BuildQueueIndexCache()
    {
        _queueIndexCache.Clear();
        if (ViewModel?.Queue == null) return;
        var q = ViewModel.Queue;
        for (int i = 0; i < q.Count; i++)
            if (q[i] is MusicTrack t) _queueIndexCache[t] = i;
    }

    // Returns only realized (visible) ListBoxItem containers from the VirtualizingStackPanel.
    // This is ~16Ã— faster than iterating all items via ContainerFromIndex(i).
    private IEnumerable<ListBoxItem> GetRealizedQueueContainers()
    {
        _queueVsp ??= FindDescendant<VirtualizingStackPanel>(QueueListBox);
        if (_queueVsp == null) yield break;
        int count = VisualTreeHelper.GetChildrenCount(_queueVsp);
        for (int i = 0; i < count; i++)
        {
            if (VisualTreeHelper.GetChild(_queueVsp, i) is ListBoxItem lbi)
                yield return lbi;
        }
    }

    // Returns a cached TranslateTransform for a border â€” walks VisualTree only on first access.
    private TranslateTransform? GetOrCacheTranslateTransform(Border border)
    {
        if (_translateCache.TryGetValue(border, out var cached)) return cached;
        var tt = border.RenderTransform as TranslateTransform ?? FindTranslateTransform(border);
        if (tt != null) _translateCache.Add(border, tt);
        return tt;
    }

    private void ApplyNeighborDisplacement(int fromIndex, int targetIndex, bool animate)
    {
        if (QueueListBox == null || ViewModel == null) return;
        // Only iterate realized (visible) containers â€” skips all virtualized rows
        foreach (var container in GetRealizedQueueContainers())
        {
            RehydrateQueueContainerDisplacement(container, animateIfTrackMatches: animate);
        }
    }

    private void ResetAllDisplacements(bool animated = false)
    {
        _lastDisplacedTargetIndex = -1;
        if (QueueListBox == null) return;
        int count = QueueListBox.Items.Count;
        for (int i = 0; i < count; i++)
        {
            if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
            {
                var border = FindQueueItemBorder(container);
                if (border == null) continue;
                border.Tag = null;
                var translate = border.RenderTransform as TranslateTransform ?? FindTranslateTransform(border);
                if (translate != null)
                {
                    if (animated && Math.Abs(translate.Y) > 0.5)
                    {
                        var anim = new System.Windows.Media.Animation.DoubleAnimation(translate.Y, 0.0,
                            TimeSpan.FromMilliseconds(120))
                        {
                            EasingFunction = new System.Windows.Media.Animation.CubicEase
                            { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                        };
                        translate.BeginAnimation(TranslateTransform.YProperty, anim);
                    }
                    else
                    {
                        if (translate.HasAnimatedProperties)
                            translate.BeginAnimation(TranslateTransform.YProperty, null);
                        translate.Y = 0;
                    }
                }
            }
        }
        if (!animated)
        {
            ResetVisualTreeQueueItems(QueueListBox);
        }
    }

    private static void ResetVisualTreeQueueItems(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ListBoxItem lbi)
            {
                ResetQueueItemVisual(lbi);
            }
            else
            {
                if (child is Border b && (b.Name == "QueueItemBorder" || b.RenderTransform is TranslateTransform))
                {
                    ResetQueueItemVisual(b);
                }
                ResetVisualTreeQueueItems(child);
            }
        }
    }

    private void CommitQueueDrag()
    {
        if (_isCommittingDrop || _isCleaningUpDrag) return;
        if (!_queueIsDragging || _queueDraggedTrack == null || ViewModel == null)
        {
            CancelQueueDrag("CommitInvalidState");
            return;
        }

        _isCommittingDrop = true;
        _isCleaningUpDrag = true;
        try
        {
            LogHelper.LogInfo("[QUEUE_DRAG] DragDrop");

            StopAutoScroll();
            HideDropPlaceholder();

            int fromIndex = _queueDragOriginalIndex;
            if (fromIndex < 0) fromIndex = ViewModel.Queue.IndexOf(_queueDraggedTrack);

            int gapIndex = _queueCurrentDropIndex;
            int targetIndex = gapIndex > fromIndex ? gapIndex - 1 : gapIndex;
            targetIndex = Math.Clamp(targetIndex, 0, Math.Max(0, ViewModel.Queue.Count - 1));

            MusicTrack trackToMove = _queueDraggedTrack;
            var capturedFe = _queueCapturedElement;

            // â”€â”€ Release capture BEFORE starting any animation so that the flood of
            //    MouseMove events generated by ReleaseMouseCapture is handled while
            //    _isCommittingDrop = true (suppressed) rather than after the flag
            //    is cleared by the Completed callback, which was causing an
            //    immediate phantom DragStart on the destination row.
            _queuePressActive = false;
            _queueIsDragging = false;
            _queueCapturedElement = null;
            if (capturedFe != null)
            {
                capturedFe.Cursor = Cursors.Hand;
                try
                {
                    if (capturedFe.IsMouseCaptured) capturedFe.ReleaseMouseCapture();
                    ResetQueueItemVisual(capturedFe);
                }
                catch { }
            }
            try { Mouse.Capture(null); } catch { }
            if (QueueDrawerOverlay != null) QueueDrawerOverlay.Cursor = null;

            if (fromIndex >= 0 && targetIndex >= 0 && fromIndex != targetIndex)
            {
                LogHelper.LogInfo($"[QUEUE_DRAG] DragDrop: reorder {fromIndex} -> {targetIndex}");
                ViewModel.MoveQueueItem(fromIndex, targetIndex, saveState: true);
            }
            else
            {
                ViewModel.FinalizeQueueDrag();
            }

            if (_queueDragVisual != null && QueueDragCanvas != null && QueueListBox != null)
            {
                ListBoxItem? targetContainer = QueueListBox.ItemContainerGenerator.ContainerFromIndex(targetIndex) as ListBoxItem;
                if (targetContainer != null)
                {
                    Point targetPos = targetContainer.TranslatePoint(new Point(0, 0), QueueDragCanvas);
                    double targetX = targetPos.X + 10;
                    double targetY = targetPos.Y;

                    var translate = _queueDragVisual.Translation;
                    if (translate != null)
                    {
                        double fromX = translate.X;
                        double fromY = translate.Y;
                        // No-op drop: fade in place instead of gliding to origin.
                        if (fromIndex != targetIndex)
                        {
                            var animX = new System.Windows.Media.Animation.DoubleAnimation(fromX, targetX,
                                TimeSpan.FromMilliseconds(120))
                            {
                                EasingFunction = new System.Windows.Media.Animation.CubicEase
                                { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                            };
                            var animY = new System.Windows.Media.Animation.DoubleAnimation(fromY, targetY,
                                TimeSpan.FromMilliseconds(120))
                            {
                                EasingFunction = new System.Windows.Media.Animation.CubicEase
                                { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
                            };
                            translate.BeginAnimation(System.Windows.Media.TranslateTransform.XProperty, animX);
                            translate.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, animY);
                        }
                        var fadeAnim = new System.Windows.Media.Animation.DoubleAnimation(1.0, 0.0,
                            TimeSpan.FromMilliseconds(120));
                        fadeAnim.Completed += (_, _) =>
                        {
                            RevealAllHiddenQueueRows();
                            ResetAllDisplacements(animated: false);
                            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                                () =>
                                {
                                    RevealAllHiddenQueueRows();
                                    ResetAllDisplacements(animated: false);
                                });
                            EndQueueDragAdorner();
                            RefreshQueueHighlight();
                            _isCommittingDrop = false;
                        };
                        _queueDragVisual.BeginAnimation(UIElement.OpacityProperty, fadeAnim);

                        _queueListTopCache = double.NaN;
                        _queueListLeftCache = double.NaN;
                        _queueEstimatedOffset = double.NaN;
                        _queueAutoScrollViewer = null;
                        _queuePendingTargetIndex = -1;
                        _queuePendingTargetStable = 0;
                        _lastDisplacedTargetIndex = -1;
                        _queueDraggedTrack = null;
                        _queueDragFromIndex = -1;
                        _queueDragOriginalIndex = -1;
                        _queueCurrentDropIndex = -1;
                        _queueIndexCache.Clear();
                        // Arm the post-drop cooldown so the MouseMove flood from
                        // ReleaseMouseCapture cannot start a new drag for 300 ms.
                        _queueDropCooldownUntil = Environment.TickCount64 + 300;
                        LogHelper.LogInfo("[QUEUE_DRAG] DragCleanup completed (animated)");
                        return;
                    }
                }
            }

            // Non-animated fallback path (no target container found)
            RevealAllHiddenQueueRows();
            ResetAllDisplacements(animated: false);
            EndQueueDragAdorner();
            // Deferred reset for containers recycled by WPF layout pass after MoveQueueItem
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                () => ResetAllDisplacements(animated: false));

            _queueDraggedTrack = null;
            _queueDragFromIndex = -1;
            _queueDragOriginalIndex = -1;
            _queueCurrentDropIndex = -1;
            _queueIndexCache.Clear();
            _queueListTopCache = double.NaN;
            _queueListLeftCache = double.NaN;
            _queueEstimatedOffset = double.NaN;
            _queueAutoScrollViewer = null;
            _queuePendingTargetIndex = -1;
            _queuePendingTargetStable = 0;
            _lastDisplacedTargetIndex = -1;
            // Arm the post-drop cooldown (non-animated path too)
            _queueDropCooldownUntil = Environment.TickCount64 + 300;
            RefreshQueueHighlight();
            LogHelper.LogInfo("[QUEUE_DRAG] DragCleanup completed");
            _isCommittingDrop = false;
        }
        catch (Exception ex)
        {
            LogHelper.LogError("[QUEUE_DRAG] Exception in CommitQueueDrag", ex);
            CancelQueueDrag("ExceptionInCommit");
        }
        finally
        {
            _isCleaningUpDrag = false;
        }
    }

    public void CancelQueueDrag(string reason)
    {
        if (_isCommittingDrop || _isCleaningUpDrag) return;
        if (!_queueIsDragging && _queueDragVisual == null && _queueDraggedTrack == null && _queueCapturedElement == null && !_queueIsSwiping)
        {
            return;
        }
        // Arm the cooldown on cancel too so that physical-button-still-down
        // moves right after a cancel don't immediately restart the gesture.
        _queueDropCooldownUntil = Environment.TickCount64 + 300;

        _isCleaningUpDrag = true;
        try
        {
            LogHelper.LogInfo($"[QUEUE_DRAG] DragCancel.{reason}");

            StopAutoScroll();
            HideDropPlaceholder();
            EndQueueDragAdorner();
            ResetAllDisplacements(animated: true);

            if (_queueDragOriginalIndex >= 0)
            {
                SetQueueItemVisibility(_queueDragOriginalIndex, hidden: false);
            }
            if (_queueDraggedTrack != null)
            {
                SetQueueItemVisibility(_queueDraggedTrack, hidden: false);
            }

            // Guarantee all realized items in QueueListBox have full opacity restored
            if (QueueListBox != null)
            {
                int count = QueueListBox.Items.Count;
                for (int i = 0; i < count; i++)
                {
                    if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item)
                    {
                        var border = FindQueueItemBorder(item);
                        if (border != null && border.Opacity < 1.0)
                        {
                            border.BeginAnimation(UIElement.OpacityProperty, null);
                            border.Opacity = 1.0;
                        }
                    }
                }
            }

            if (_queueCapturedElement != null)
            {
                try
                {
                    _queueCapturedElement.Cursor = Cursors.Hand;
                    if (_queueCapturedElement.IsMouseCaptured) _queueCapturedElement.ReleaseMouseCapture();
                    ResetQueueItemVisual(_queueCapturedElement);
                }
                catch { }
                _queueCapturedElement = null;
            }
            try { Mouse.Capture(null); } catch { }

            if (QueueDrawerOverlay != null) QueueDrawerOverlay.Cursor = null;

            _queueIsDragging = false;
            _queueIsSwiping = false;
            _queueSwipeConsumed = false;
            _queuePressActive = false;
            _queueDraggedTrack = null;
            _queueDragFromIndex = -1;
            _queueDragOriginalIndex = -1;
            _queueCurrentDropIndex = -1;
            _queuePendingTargetIndex = -1;
            _queuePendingTargetStable = 0;
            _lastDisplacedTargetIndex = -1;
            _queueListTopCache = double.NaN;
            _queueListLeftCache = double.NaN;
            _queueEstimatedOffset = double.NaN;
            _queueAutoScrollViewer = null;
            _queueIndexCache.Clear();

            RefreshQueueHighlight();
            LogHelper.LogInfo("[QUEUE_DRAG] DragCleanup completed");
        }
        catch (Exception ex)
        {
            LogHelper.LogError($"[QUEUE_DRAG] Exception in CancelQueueDrag ({reason})", ex);
        }
        finally
        {
            _isCleaningUpDrag = false;
        }
    }

    // Reveals every queue row whose border was set to Opacity=0 during a drag.
    // Called on both commit and cancel paths. After MoveQueueItem the original
    // index has shifted, so iterating by container is the only reliable way.
    private void RevealAllHiddenQueueRows()
    {
        if (QueueListBox == null) return;
        int count = QueueListBox.Items.Count;
        for (int i = 0; i < count; i++)
        {
            if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item)
            {
                ResetQueueItemVisual(item);
            }
        }
        ResetVisualTreeQueueItems(QueueListBox);
    }

    private void StartQueueDragAdorner(FrameworkElement fe, MusicTrack track)
    {
        if (QueueDragCanvas == null || QueueListBox == null) return;
        // Fit narrow panels: a forced 260+ minimum overflows the list and
        // reads as the panel growing on grab.
        double visualWidth = Math.Max(200, QueueListBox.ActualWidth - 20);
        _queueDragVisual = new QueueDragVisual(track, visualWidth);
        QueueDragCanvas.Children.Add(_queueDragVisual);

        Point posInListBox = QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas);
        double centerX = posInListBox.X + 10;
        double startY;
        try { startY = fe.TranslatePoint(new Point(0, 0), QueueDragCanvas).Y; }
        catch { startY = posInListBox.Y; }

        _queueDragVisual.SetPosition(centerX, startY);
    }

    private void EndQueueDragAdorner()
    {
        if (QueueDragCanvas != null)
        {
            if (_queueDragVisual != null)
            {
                _queueDragVisual.BeginAnimation(UIElement.OpacityProperty, null);
                if (_queueDragVisual.Translation != null)
                {
                    _queueDragVisual.Translation.BeginAnimation(TranslateTransform.XProperty, null);
                    _queueDragVisual.Translation.BeginAnimation(TranslateTransform.YProperty, null);
                }
                QueueDragCanvas.Children.Remove(_queueDragVisual);
                _queueDragVisual = null;
            }

            if (_queueDropIndicatorLine != null)
            {
                QueueDragCanvas.Children.Remove(_queueDropIndicatorLine);
                _queueDropIndicatorLine = null;
            }

            // Remove any leftover QueueDragVisual instances from canvas
            for (int i = QueueDragCanvas.Children.Count - 1; i >= 0; i--)
            {
                if (QueueDragCanvas.Children[i] is QueueDragVisual qdv)
                {
                    QueueDragCanvas.Children.RemoveAt(i);
                }
            }
        }
        else
        {
            _queueDragVisual = null;
        }
    }

    // Hides / shows the row that hosts the given track. We use Opacity (not
    // Visibility) so the gap stays, the row stays hit-testable, and mouse
    // capture on its Border is not lost.
    private void SetQueueItemVisibility(int index, bool hidden)
    {
        if (QueueListBox == null || index < 0) return;
        var container = QueueListBox.ItemContainerGenerator.ContainerFromIndex(index) as ListBoxItem;
        if (container == null) return;
        var border = FindQueueItemBorder(container);
        if (border == null) return;
        border.BeginAnimation(UIElement.OpacityProperty, null);
        border.Opacity = hidden ? 0.0 : 1.0;
    }

    private void SetQueueItemVisibility(MusicTrack track, bool hidden)
    {
        if (track == null || QueueListBox == null) return;
        var container = QueueListBox.ItemContainerGenerator.ContainerFromItem(track) as ListBoxItem;
        if (container == null) return;
        var border = FindQueueItemBorder(container);
        if (border == null) return;
        border.BeginAnimation(UIElement.OpacityProperty, null);
        border.Opacity = hidden ? 0.0 : 1.0;
    }

    private static Border? FindQueueItemBorder(DependencyObject? parent)
    {
        if (parent == null) return null;
        if (parent is ListBoxItem lbi && lbi.Template != null)
        {
            if (lbi.Template.FindName("QueueItemBorder", lbi) is Border directBorder)
                return directBorder;
        }
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Border b && (b.Name == "QueueItemBorder" || b.RenderTransform is TranslateTransform))
            {
                return b;
            }
            var found = FindQueueItemBorder(child);
            if (found != null) return found;
        }
        return null;
    }

    private static void ResetQueueItemVisual(FrameworkElement fe)
    {
        fe.Tag = null;
        if (!fe.IsHitTestVisible) fe.IsHitTestVisible = true;
        var border = fe as Border ?? FindQueueItemBorder(fe);
        if (border != null)
        {
            if (!border.IsHitTestVisible) border.IsHitTestVisible = true;
            border.Tag = null;
            if (border.HasAnimatedProperties)
                border.BeginAnimation(UIElement.OpacityProperty, null);
            border.Opacity = 1.0;
            var borderTranslate = border.RenderTransform as TranslateTransform ?? FindTranslateTransform(border);
            if (borderTranslate != null)
            {
                if (borderTranslate.HasAnimatedProperties)
                {
                    borderTranslate.BeginAnimation(TranslateTransform.XProperty, null);
                    borderTranslate.BeginAnimation(TranslateTransform.YProperty, null);
                }
                if (borderTranslate.X != 0.0) borderTranslate.X = 0;
                if (borderTranslate.Y != 0.0) borderTranslate.Y = 0;
            }
        }
        if (fe.HasAnimatedProperties)
            fe.BeginAnimation(UIElement.OpacityProperty, null);
        fe.Opacity = 1.0;
        var translate = FindTranslateTransform(fe);
        if (translate != null)
        {
            if (translate.HasAnimatedProperties)
            {
                translate.BeginAnimation(TranslateTransform.XProperty, null);
                translate.BeginAnimation(TranslateTransform.YProperty, null);
            }
            if (translate.X != 0.0) translate.X = 0;
            if (translate.Y != 0.0) translate.Y = 0;
        }
    }

    // Applies the "now playing" highlight + equalizer / play affordance to every
    // realized row. Also resets any recycled swipe state.
    private void RefreshQueueHighlight()
    {
        if (QueueListBox == null || ViewModel == null) return;
        if (_queueIsDragging) return;
        var current = ViewModel.CurrentTrack;
        bool playing = ViewModel.IsPlaying;
        int n = QueueListBox.Items.Count;
        for (int i = 0; i < n; i++)
        {
            if (QueueListBox.ItemContainerGenerator.ContainerFromIndex(i) is not ListBoxItem container) continue;
            if (container is FrameworkElement fe) ResetQueueItemVisual(fe);

            var track = container.DataContext as MusicTrack;
            bool isCurrent = current != null && track != null && track.Id == current.Id;
            var border = FindQueueItemBorder(container);
            if (border != null)
            {
                if (border.HasAnimatedProperties)
                    border.BeginAnimation(UIElement.OpacityProperty, null);
                if (border.Opacity != 1.0) border.Opacity = 1.0;
                if (!ReferenceEquals(border.Background, Brushes.Transparent))
                    border.Background = Brushes.Transparent;
            }

            var eq = container.FindName("QueueEqIcon") as FrameworkElement;
            var play = container.FindName("QueueBtnPlay") as FrameworkElement;
            bool showEq = isCurrent && playing;
            if (eq != null) eq.Visibility = showEq ? Visibility.Visible : Visibility.Collapsed;
            if (play != null) play.Visibility = showEq ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    // Geometric gap index: returns the insertion gap [0..Count] where the
    // dragged row should land. Rows are uniform (56px + 2px margins = 60px
    // pitch, no top padding), so the gap maps directly from the cursor Y plus
    // the scroll offset â€” valid for realized AND unrealized regions. Probing
    // realized containers capped the gap at the realization edge, so fast
    // drops below the visible rows landed too shallow. Convention matches the
    // old midpoint rule: gap = first row whose midpoint is below the cursor.
    private int GetQueueGapIndexFromMouse(double mouseYInListBox)
    {
        if (ViewModel == null || QueueListBox == null) return 0;
        int count = ViewModel.Queue.Count;
        if (count == 0) return 0;

        double RowPitch = _queueRowPitch;
        double HalfRow = RowPitch / 2.0;
        double offset = 0.0;
        try
        {
            var sv = _queueAutoScrollViewer ??= FindScrollViewer(QueueListBox);
            if (sv != null)
            {
                offset = !double.IsNaN(_queueEstimatedOffset) ? _queueEstimatedOffset : sv.VerticalOffset;
            }
        }
        catch { }

        double totalY = mouseYInListBox + offset;
        int rawGap = (int)Math.Floor((totalY + HalfRow) / RowPitch);
        rawGap = Math.Clamp(rawGap, 0, count);

        // Hysteresis deadband: prevent pointer micro-movements near row boundaries from flipping gap back and forth
        if (_queueCurrentDropIndex >= 0 && Math.Abs(rawGap - _queueCurrentDropIndex) == 1)
        {
            double boundaryY = (Math.Max(rawGap, _queueCurrentDropIndex) * RowPitch) - HalfRow;
            if (Math.Abs(totalY - boundaryY) < _queueGapDeadband)
            {
                return _queueCurrentDropIndex;
            }
        }

        return rawGap;
    }

    /// <summary>
    /// Measures the queue list's row pitch from a realized row, so the drop index
    /// is derived from the real layout instead of a constant that can drift.
    /// </summary>
    private void MeasureQueueRowPitch()
    {
        try
        {
            var container = QueueListBox?.ItemContainerGenerator?.ContainerFromIndex(0) as FrameworkElement;
            if (container is null) return;
            double pitch = container.ActualHeight + container.Margin.Top + container.Margin.Bottom;
            if (pitch > 1) _queueRowPitch = pitch;
        }
        catch { }
    }

    private void ShowDropPlaceholder(int gapIndex)
    {
        // Drop indicator line disabled - neighbors shift shows position visually
    }

    private void HideDropPlaceholder()
    {
        if (_queueDropIndicatorLine != null && QueueDragCanvas != null)
        {
            QueueDragCanvas.Children.Remove(_queueDropIndicatorLine);
            _queueDropIndicatorLine = null;
        }
    }

    private void StartAutoScroll()
    {
        if (_queueAutoScrollActive) return;
        _queueAutoScrollActive = true;
        _queueScrollVelocity = 0.0; // start fresh â€” velocity accelerates from zero
        EnsurePerfRenderActive();
    }

    // Driven from the rendering loop at vsync cadence. Elapsed-time scaled so
    // the auto-scroll speed matches the old 25ms-tick behavior at any refresh.
    private void AdvanceQueueAutoScroll(double dtMs)
    {
        if (QueueListBox == null || _queueDragVisual == null || !_queueIsDragging)
        {
            StopAutoScroll();
            return;
        }

        Point canvasPos;
        if (TryGetPhysicalPoint(out Point physPt, out _, out _))
            canvasPos = QueueDragCanvas.PointFromScreen(physPt);
        else if (!double.IsNaN(_queueDragCanvasMouse.X))
            canvasPos = _queueDragCanvasMouse;
        else
            canvasPos = Mouse.GetPosition(QueueDragCanvas);

        double listTopC  = double.IsNaN(_queueListTopCache)  ? QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas).Y : _queueListTopCache;
        double listLeftC = double.IsNaN(_queueListLeftCache) ? QueueListBox.TranslatePoint(new Point(0, 0), QueueDragCanvas).X : _queueListLeftCache;
        Point mousePos = new Point(canvasPos.X - listLeftC, canvasPos.Y - listTopC);
        double listH = QueueListBox.ActualHeight;
        double listW = QueueListBox.ActualWidth;
        double scrollSpeed = 0;

        bool horizInRange = mousePos.X >= -60 && mousePos.X <= listW + 60;

        // Velocity-based acceleration: starts slow, ramps up the longer the pointer
        // stays at the edge â€” AND faster the deeper the mouse is into the edge zone.
        // edgeFactor 0..1 = how far into the zone (0=boundary, 1=extreme edge/outside).
        // AccelPerSec is multiplied by (0.4 + edgeFactor * 1.6) â†’ 0.4Ã—..2.0Ã— base rate.
        const double VelocityMin   = 0.8;   // initial speed (rows/25ms)
        const double VelocityMax   = 9.0;   // cap (~540 px/s at 60 Hz)
        const double AccelPerSec   = 4.5;   // base velocity gained per second at edge
        const double DecelPerSec   = 18.0;  // velocity lost per second off-edge
        const double EdgeZone      = 48.0;  // pixels from top/bottom that trigger scroll

        int    edgeDir    = 0;
        double edgeFactor = 0.0; // 0 = just entered zone, 1 = fully at extreme

        if (horizInRange)
        {
            if (mousePos.Y < EdgeZone)
            {
                edgeDir    = -1;
                edgeFactor = Math.Clamp(1.0 - mousePos.Y / EdgeZone, 0.0, 1.0);
            }
            else if (mousePos.Y > listH - EdgeZone)
            {
                edgeDir    = 1;
                edgeFactor = Math.Clamp((mousePos.Y - (listH - EdgeZone)) / EdgeZone, 0.0, 1.0);
            }
        }
        // Also handle mouse outside list bounds (past top/bottom) as maximum factor
        if (!horizInRange || mousePos.Y < 0 || mousePos.Y > listH)
            edgeFactor = Math.Clamp(edgeFactor, 0.8, 1.0);

        if (edgeDir != 0)
        {
            // At edge: accelerate, with rate proportional to depth in zone
            _queueScrollDir = edgeDir;
            double accelRate = AccelPerSec * (0.4 + edgeFactor * 1.6);
            if (_queueScrollVelocity < VelocityMin)
                _queueScrollVelocity = VelocityMin;
            _queueScrollVelocity = Math.Min(VelocityMax,
                _queueScrollVelocity + accelRate * dtMs / 1000.0);
            scrollSpeed = edgeDir * _queueScrollVelocity;
        }
        else if (_queueScrollVelocity > 0.01)
        {
            // Off-edge but still has velocity: decelerate gradually and keep scrolling
            _queueScrollVelocity = Math.Max(0.0,
                _queueScrollVelocity - DecelPerSec * dtMs / 1000.0);
            scrollSpeed = _queueScrollDir * _queueScrollVelocity;
        }
        else
        {
            // Velocity fully drained: truly stop
            _queueScrollVelocity = 0.0;
        }

        if (Math.Abs(scrollSpeed) > 0)
        {
            var sv = _queueAutoScrollViewer ??= FindScrollViewer(QueueListBox);
            if (sv != null)
            {
                double maxOff = sv.ScrollableHeight;
                if (maxOff <= 0 && ViewModel?.Queue.Count > 0)
                {
                    double estimatedTotalH = ViewModel.Queue.Count * _queueRowPitch;
                    maxOff = Math.Max(0, estimatedTotalH - (sv.ViewportHeight > 0 ? sv.ViewportHeight : listH));
                }

                double currentOffset = !double.IsNaN(_queueEstimatedOffset) ? _queueEstimatedOffset : sv.VerticalOffset;
                double target = currentOffset + scrollSpeed * (dtMs / 25.0);

                if (scrollSpeed < 0 && target <= 0.5)
                {
                    _queueEstimatedOffset = 0;
                    sv.ScrollToVerticalOffset(0);
                    StopAutoScroll();
                    if (_queueDraggedTrack != null) UpdateQueueDragVisual(_queueDraggedTrack);
                    return;
                }
                if (scrollSpeed > 0 && maxOff > 0 && target >= maxOff - 0.5)
                {
                    _queueEstimatedOffset = maxOff;
                    sv.ScrollToVerticalOffset(maxOff);
                    StopAutoScroll();
                    if (_queueDraggedTrack != null) UpdateQueueDragVisual(_queueDraggedTrack);
                    return;
                }

                target = Math.Clamp(target, 0, Math.Max(0, maxOff));
                _queueEstimatedOffset = target;
                sv.ScrollToVerticalOffset(target);
            }

            if (_queueDragVisual != null && QueueDragCanvas != null)
            {
                double visualH = _queueDragVisual.ActualHeight > 0 ? _queueDragVisual.ActualHeight : 56;
                double minDragTop = listTopC + 4;
                double maxDragTop = listTopC + listH - visualH - 4;
                if (maxDragTop < minDragTop) maxDragTop = minDragTop;
                double dragTop = Math.Clamp(canvasPos.Y - 28, minDragTop, maxDragTop);
                _queueDragVisual.SetPosition(listLeftC + 10, dragTop);
            }

            // Maintain gap displacement synchronized during auto-scroll
            int newIndex = GetQueueGapIndexFromMouse(ClampDropY(mousePos.Y, listH));
            _queueCurrentDropIndex = newIndex;
            int fromIndex = _queueDragOriginalIndex;
            int rawTarget = newIndex > fromIndex ? newIndex - 1 : newIndex;
            rawTarget = Math.Clamp(rawTarget, 0, Math.Max(0, (ViewModel?.Queue.Count ?? 1) - 1));

            if (rawTarget != _lastDisplacedTargetIndex)
            {
                _lastDisplacedTargetIndex = rawTarget;
                // Snap displacement directly during auto-scroll to avoid animation lag/thrashing
                ApplyNeighborDisplacement(fromIndex, rawTarget, animate: false);
            }
        }
        else if (_queueScrollVelocity <= 0.01)
        {
            // Velocity fully drained and not at edge â€” stop auto-scroll
            StopAutoScroll();
        }
        // else: still decelerating with remaining velocity, continue next frame
    }

    private ScrollViewer? _queueAutoScrollViewer;

    private void UpdateAutoScroll(double mouseYInListBox, double listHeight)
    {
    }

    private void StopAutoScroll()
    {
        if (!_queueAutoScrollActive) return;
        _queueAutoScrollActive = false;
        _queueScrollVelocity = 0.0;  // reset velocity so next auto-scroll starts fresh
        var sv = _queueAutoScrollViewer ??= FindScrollViewer(QueueListBox);
        if (sv != null) _queueEstimatedOffset = sv.VerticalOffset;

        UpdatePerfRenderAfterMarqueeStop();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer sv) return sv;
            ScrollViewer? found = FindScrollViewer(child);
            if (found != null) return found;
        }
        return null;
    }

    private void AnimateSwipeOut(FrameworkElement fe, MusicTrack track)
    {
        var translate = FindTranslateTransform(fe);
        if (translate == null)
        {
            ViewModel?.RemoveFromQueueCommand.Execute(track);
            return;
        }

        double currentX = translate.X;
        var slideAnim = new System.Windows.Media.Animation.DoubleAnimation(currentX, 500,
            TimeSpan.FromMilliseconds(250))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
        };
        var fadeAnim = new System.Windows.Media.Animation.DoubleAnimation(fe.Opacity, 0,
            TimeSpan.FromMilliseconds(200));

        fadeAnim.Completed += (_, _) =>
        {
            ResetQueueItemVisual(fe);
            ViewModel?.RemoveFromQueueCommand.Execute(track);
            RefreshQueueHighlight();
        };

        fe.IsHitTestVisible = false;
        translate.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        fe.BeginAnimation(UIElement.OpacityProperty, fadeAnim);
    }

    private void QueueListBox_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.Move;
        e.Handled = true;
    }

    private void QueueListBox_Drop(object sender, DragEventArgs e)
    {
        if (ViewModel == null) return;
        if (e.Data.GetDataPresent(typeof(MusicTrack)) && sender is ListBox lb)
        {
            MusicTrack? dropped = e.Data.GetData(typeof(MusicTrack)) as MusicTrack;
            if (dropped == null) return;
            int fromIndex = ViewModel.Queue.IndexOf(dropped);
            if (fromIndex < 0) return;
            int toIndex = GetQueueDropIndex(lb, e);
            if (toIndex < 0) toIndex = ViewModel.Queue.Count - 1;
            if (toIndex == fromIndex || toIndex == fromIndex + 1) return;
            ViewModel.MoveQueueItem(fromIndex, toIndex > fromIndex ? toIndex - 1 : toIndex);
        }
        e.Handled = true;
    }

    private void ClearQueueFilter_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
            ViewModel.QueueFilterText = string.Empty;
    }

    private void OnScrollToCurrentTrackRequested()
    {
        if (QueueListBox == null || ViewModel?.CurrentTrack == null) return;
        var current = ViewModel.CurrentTrack;
        QueueListBox.ScrollIntoView(current);
        RefreshQueueHighlight();
    }

    // A recycled container keeps its visuals (Recycling reuses the whole subtree
    // including RenderTransforms). Without this, rows that scrolled out mid-drag
    // re-enter later with stale displacement offsets / hidden opacity / stale gap
    // Tags â€” overlapping text, invisible rows, poisoned drop math. Clean EVERY
    // container as it leaves realization so reuse always starts pristine. The
    // dragged row's own hide is re-applied independently on every pump by
    // ApplyNeighborDisplacement, so no container ever carries or loses it here.
    private void QueueListBox_CleanUpVirtualizedItem(object sender, System.Windows.Controls.CleanUpVirtualizedItemEventArgs e)
    {
        try
        {
            if (e.UIElement is FrameworkElement fe)
            {
                // Recycle: drop the departing cover before reuse; the ♫
                // placeholder shows through until the new DataContext binds.
                if (FindQueueArtworkImage(fe) is { } artwork)
                {
                    artwork.Source = null;
                    artwork.Opacity = 1;
                }
                ResetQueueItemVisual(fe);
            }
        }
        catch { }
    }

    private static Image? FindQueueArtworkImage(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Image image) return image;
            if (FindQueueArtworkImage(child) is { } nested) return nested;
        }
        return null;
    }

    private void QueueListBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (QueueListBox == null || ViewModel == null) return;
        var selectedTrack = QueueListBox.SelectedItem as MusicTrack;
        if (selectedTrack == null) return;

        int index = ViewModel.Queue.IndexOf(selectedTrack);
        if (index < 0) return;

        if (e.Key == Key.Delete)
        {
            ViewModel.RemoveFromQueueCommand.Execute(selectedTrack);
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            if (e.Key == Key.Up && index > 0)
            {
                ViewModel.MoveQueueItem(index, index - 1);
                QueueListBox.SelectedItem = selectedTrack;
                QueueListBox.ScrollIntoView(selectedTrack);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Down && index < ViewModel.Queue.Count - 1)
            {
                ViewModel.MoveQueueItem(index, index + 1);
                QueueListBox.SelectedItem = selectedTrack;
                QueueListBox.ScrollIntoView(selectedTrack);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Enter)
        {
            ViewModel.PlayQueueTrackCommand.Execute(selectedTrack);
            e.Handled = true;
        }
    }

    private int _queueAnimGeneration;

    private TranslateTransform EnsureQueueTranslateTransform(ScaleTransform scale)
    {
        if (QueueDrawerPanel!.RenderTransform is TransformGroup group)
        {
            var existing = group.Children.OfType<TranslateTransform>().FirstOrDefault();
            if (existing != null) return existing;
            var created = new TranslateTransform();
            group.Children.Add(created);
            return created;
        }
        var translate = new TranslateTransform();
        var newGroup = new TransformGroup();
        newGroup.Children.Add(scale);
        newGroup.Children.Add(translate);
        QueueDrawerPanel.RenderTransform = newGroup;
        return translate;
    }

    private void AnimateQueueDrawerToggle(bool open)
    {
        if (QueueDrawerOverlay == null || QueueDrawerPanel == null || QueueDrawerBackdrop == null) return;

        var scale = QueueDrawerScale;
        if (scale == null) return;

        var translate = EnsureQueueTranslateTransform(scale);
        int generation = ++_queueAnimGeneration;

        if (open)
        {
            // Pre-animation state first; storyboard starts at Loaded priority
            // so layout completes before the first frame paints.
            QueueDrawerOverlay.Visibility = Visibility.Visible;
            QueueDrawerBackdrop.BeginAnimation(OpacityProperty, null);
            QueueDrawerBackdrop.Opacity = 0;
            QueueDrawerPanel.BeginAnimation(OpacityProperty, null);
            QueueDrawerPanel.Opacity = 0;
            scale.ScaleX = 0.96;
            scale.ScaleY = 0.96;
            translate.Y = 12;

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (generation != _queueAnimGeneration) return;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                QueueDrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                QueueDrawerPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1.0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd });
                RefreshQueueHighlight();
                if (ViewModel?.CurrentTrack != null)
                {
                    QueueListBox?.ScrollIntoView(ViewModel.CurrentTrack);
                }
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            CancelQueueDrag("QueueDrawerClosing");
            var closeEase = new CubicEase { EasingMode = EasingMode.EaseIn };

            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale.ScaleX, 0.96, TimeSpan.FromMilliseconds(150)) { EasingFunction = closeEase, FillBehavior = FillBehavior.HoldEnd });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(scale.ScaleY, 0.96, TimeSpan.FromMilliseconds(150)) { EasingFunction = closeEase, FillBehavior = FillBehavior.HoldEnd });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(translate.Y, 12, TimeSpan.FromMilliseconds(150)) { EasingFunction = closeEase, FillBehavior = FillBehavior.HoldEnd });
            QueueDrawerBackdrop.BeginAnimation(OpacityProperty, new DoubleAnimation(QueueDrawerBackdrop.Opacity, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = closeEase, FillBehavior = FillBehavior.HoldEnd });

            var fadeOut = new DoubleAnimation(QueueDrawerPanel.Opacity, 0, TimeSpan.FromMilliseconds(140)) { EasingFunction = closeEase, FillBehavior = FillBehavior.HoldEnd };
            fadeOut.Completed += (_, _) =>
            {
                if (generation != _queueAnimGeneration) return;
                QueueDrawerOverlay.Visibility = Visibility.Collapsed;
                // Reset for next open
                scale.ScaleX = 0.96;
                scale.ScaleY = 0.96;
                translate.Y = 12;
                QueueDrawerPanel.BeginAnimation(OpacityProperty, null);
                QueueDrawerPanel.Opacity = 1;
                QueueDrawerBackdrop.BeginAnimation(OpacityProperty, null);
                QueueDrawerBackdrop.Opacity = 1;
            };
            QueueDrawerPanel.BeginAnimation(OpacityProperty, fadeOut);
        }
    }

    private static TranslateTransform? FindTranslateTransform(FrameworkElement fe)
    {
        if (fe.RenderTransform is TranslateTransform t1) return t1;
        return FindTranslateInTree(fe);
    }

    private static TranslateTransform? FindTranslateInTree(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement childFe)
            {
                if (childFe.RenderTransform is TransformGroup tg)
                    return tg.Children.OfType<TranslateTransform>().FirstOrDefault();
                if (childFe.RenderTransform is TranslateTransform t)
                    return t;
            }
            TranslateTransform? found = FindTranslateInTree(child);
            if (found != null) return found;
        }
        return null;
    }

    private static int GetQueueDropIndex(ListBox lb, DragEventArgs e)
    {
        int count = lb.Items.Count;
        if (count <= 0) return 0;
        for (int i = 0; i < count; i++)
        {
            ListBoxItem? item = lb.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
            if (item == null) continue;
            Rect bounds = VisualTreeHelper.GetDescendantBounds(item);
            Point pos = e.GetPosition(item);
            if (pos.Y < bounds.Top + bounds.Height / 2)
                return i;
        }
        return count - 1;
    }

    private void MiniPlayer_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel?.OpenFullPlayerCommand.Execute(null);
    }
    private void CloseModal_Click(object sender, RoutedEventArgs e)
    {
        // Queue-drawer backdrop presses arrive here as mouse events: consume
        // the press without closing (the release handler closes), so the
        // same click can never fall through to controls underneath.
        if (e is MouseButtonEventArgs) e.Handled = true;
        else CloseModalAnimated();
    }

    private void ModalBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
        // Consume the press on the backdrop. Closing here removed the
        // backdrop before MouseLeftButtonUp, letting the release land on
        // (and click) Favorites / Recent Play / etc. underneath.
        e.Handled = true;
    }

    private void ModalBackdrop_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // Consume the release first, then close - the click is fully owned
        // by the backdrop for both halves of the press.
        e.Handled = true;
        CloseModalAnimated();
    }

    private bool _modalClosing;

    private int _modalAnimGeneration;

    private void CloseModalAnimated()
    {
        if (_modalClosing || ViewModel == null) return;
        var panel = ViewModel.ShowEqualizer ? EqModalPanel
            : ViewModel.ShowSoundEffects ? SoundEffectsModalPanel
            : ViewModel.ShowPlaylistsOverlay ? PlaylistsModalPanel : null;
        if (panel == null)
        {
            ViewModel.CloseTopmostOverlay();
            return;
        }
        _modalClosing = true;
        AnimateModalPanel(panel, exit: true, () =>
        {
            ViewModel.CloseTopmostOverlay();
            panel.Opacity = 1;
            ResetModalTransform(panel);
            _modalClosing = false;
        });
    }

    private void AnimateModalEntrance(Border? panel)
    {
        if (panel == null) return;
        // Pre-animation state first, then start at Loaded priority so WPF
        // finishes Measure/Arrange before the first frame - otherwise the
        // layout pass eats the opening frames and it looks instantaneous.
        var (scale, translate) = GetOrCreateModalTransform(panel);
        var backdrop = GetModalBackdrop(panel);
        scale.ScaleX = 0.96;
        scale.ScaleY = 0.96;
        translate.Y = 12;
        panel.Opacity = 0;
        if (backdrop != null) backdrop.Opacity = 0;
        int generation = ++_modalAnimGeneration;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (generation != _modalAnimGeneration) return;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var sb = new Storyboard();
            AddModalAnim(sb, scale, "ScaleX", 0.96, 1.0, 220, ease);
            AddModalAnim(sb, scale, "ScaleY", 0.96, 1.0, 220, ease);
            AddModalAnim(sb, translate, "Y", 12, 0, 220, ease);
            AddModalAnim(sb, panel, "Opacity", 0, 1, 200, ease);
            if (backdrop != null) AddModalAnim(sb, backdrop, "Opacity", 0, 1, 180, ease);
            sb.Begin();
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void AnimateModalPanel(Border panel, bool exit, Action? completed)
    {
        // Exit path: exact symmetric inverse of the entrance (0.96 / 12px).
        int generation = ++_modalAnimGeneration;
        var (scale, translate) = GetOrCreateModalTransform(panel);
        var backdrop = GetModalBackdrop(panel);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var sb = new Storyboard();
        AddModalAnim(sb, scale, "ScaleX", 1.0, 0.96, 150, ease);
        AddModalAnim(sb, scale, "ScaleY", 1.0, 0.96, 150, ease);
        AddModalAnim(sb, translate, "Y", 0, 12, 150, ease);
        AddModalAnim(sb, panel, "Opacity", 1, 0, 140, ease);
        if (backdrop != null) AddModalAnim(sb, backdrop, "Opacity", 1, 0, 150, ease);
        if (completed != null)
        {
            sb.Completed += (_, _) =>
            {
                if (generation != _modalAnimGeneration) return;
                completed();
            };
        }
        sb.Begin();
    }

    private static void AddModalAnim(Storyboard sb, DependencyObject target, string property, double from, double to, double durationMs, System.Windows.Media.Animation.EasingFunctionBase ease)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(anim, target);
        Storyboard.SetTargetProperty(anim, new PropertyPath(property));
        sb.Children.Add(anim);
    }

    private static (ScaleTransform Scale, TranslateTransform Translate) GetOrCreateModalTransform(Border panel)
    {
        panel.RenderTransformOrigin = new Point(0.5, 0.5);
        TransformGroup group;
        if (panel.RenderTransform is TransformGroup existingGroup)
        {
            group = existingGroup;
        }
        else
        {
            group = new TransformGroup();
            if (panel.RenderTransform is ScaleTransform existingScale) group.Children.Add(existingScale);
            else group.Children.Add(new ScaleTransform());
            group.Children.Add(new TranslateTransform());
            panel.RenderTransform = group;
        }
        var scale = group.Children.OfType<ScaleTransform>().FirstOrDefault() ?? new ScaleTransform();
        var translate = group.Children.OfType<TranslateTransform>().FirstOrDefault() ?? new TranslateTransform();
        if (!group.Children.Contains(scale)) group.Children.Add(scale);
        if (!group.Children.Contains(translate)) group.Children.Add(translate);
        return (scale, translate);
    }

    private static Border? GetModalBackdrop(Border panel)
    {
        return (panel.Parent as Panel)?.Children.OfType<Border>().FirstOrDefault(child => !ReferenceEquals(child, panel));
    }

    private static void ResetModalTransform(Border panel)
    {
        var (scale, translate) = GetOrCreateModalTransform(panel);
        scale.ScaleX = 1;
        scale.ScaleY = 1;
        translate.Y = 0;
    }




    private readonly Dictionary<Slider, bool> _centerSnapping = new();

    private void ApplyCenterSnap(Slider slider, double newValue, double? centerValue = null, double? snapRadiusOverride = null)
    {
        // Never mutate Value mid-drag (Thumb.DragDelta fighting = jitter);
        // the release latch (PreviewMouseLeftButtonUp / DragCompleted) snaps
        // exactly once on release. Keyboard/track-click snaps still apply.
        if (Mouse.LeftButton == MouseButtonState.Pressed) return;
        double center = centerValue ?? (slider.Minimum + slider.Maximum) / 2.0;
        double snapRadius = snapRadiusOverride ?? (slider.Maximum - slider.Minimum) * 0.03;
        if (_centerSnapping.TryGetValue(slider, out var busy) && busy) return;
        if (Math.Abs(newValue - center) <= snapRadius && Math.Abs(slider.Value - center) > 1e-9)
        {
            // Defer to Input priority: Thumb.DragDelta overwrites Value
            // synchronously after this handler, so snap after it settles.
            slider.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (Mouse.LeftButton == MouseButtonState.Pressed) return;
                if (_centerSnapping.TryGetValue(slider, out var busyNow) && busyNow) return;
                if (Math.Abs(slider.Value - center) <= snapRadius)
                {
                    _centerSnapping[slider] = true;
                    slider.Value = center;
                    _centerSnapping.Remove(slider);
                }
            }), System.Windows.Threading.DispatcherPriority.Input);
        }
    }

    private void RoundToHundredths(Slider slider)
    {
        if (_centerSnapping.TryGetValue(slider, out var busy) && busy) return;
        double rounded = Math.Round(slider.Value, 2);
        if (Math.Abs(rounded - slider.Value) > 1e-9)
        {
            _centerSnapping[slider] = true;
            slider.Value = rounded;
            _centerSnapping.Remove(slider);
        }
    }

    private void EqBandSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is Slider slider) ApplyCenterSnap(slider, e.NewValue);
    }

    private void PreampSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyCenterSnap(PreampSlider, e.NewValue);
    }



    private void BalanceSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyCenterSnap(BalanceSlider, e.NewValue);
        UpdateBalanceReadout();
    }


    private void LoudnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyCenterSnap(LoudnessSlider, e.NewValue);
    }

    private void BalanceReset_Click(object sender, RoutedEventArgs e) => BalanceSlider.Value = (BalanceSlider.Minimum + BalanceSlider.Maximum) / 2.0;

    private void UpdateBalanceReadout()
    {
        double v = BalanceSlider.Value;
        BalanceReadoutText.Text = Math.Abs(v) < 0.005 ? "Center" : v < 0 ? $"L {Math.Round(Math.Abs(v) * 100)}%" : $"R {Math.Round(v * 100)}%";
    }


    private void PitchSlider_Loaded(object sender, RoutedEventArgs e)
    {
        // Collapse any stale near-center value (e.g. 0.01 restored from settings)
        // to exact 1.00 on open so the readout never disagrees with the thumb.
        ApplyCenterSnap(PitchSlider, PitchSlider.Value, 0);
        RoundToHundredths(PitchSlider);
    }

    private void PitchSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyCenterSnap(PitchSlider, e.NewValue, 0);
        RoundToHundredths(PitchSlider);
    }



    private void SpeedSlider_Loaded(object sender, RoutedEventArgs e)
    {
        ApplyCenterSnap(SpeedSlider, SpeedSlider.Value, 0);
        RoundToHundredths(SpeedSlider);
    }

    private void SpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        ApplyCenterSnap(SpeedSlider, e.NewValue, 0);
        RoundToHundredths(SpeedSlider);
    }


    private void LyricsSettingsClose_Click(object sender, RoutedEventArgs e)
    {
        LyricsSettingsBackdrop.Visibility = Visibility.Collapsed;
        LyricsSettingsPanel.Visibility = Visibility.Collapsed;
        if (ViewModel != null) ViewModel.ShowLyricsSettings = false;
    }

    private void UpdateLyricsColorSwatches(string selected)
    {
        foreach (var border in FindVisualDescendants<Border>(LyricsSettingsPanel))
        {
            if (border.Tag is string tag && tag.StartsWith("#"))
            {
                bool isSelected = tag == selected;
                border.BorderBrush = new SolidColorBrush(isSelected ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0, 0xFF, 0xFF, 0xFF));
                border.BorderThickness = new Thickness(isSelected ? 2 : 0);
            }
        }
    }

    private static IEnumerable<T> FindVisualDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindVisualDescendants<T>(child)) yield return nested;
        }
    }

    private bool _isClosingSpeedPitchPopup;
    private DateTime _speedPitchPopupLastClosedUtc = DateTime.MinValue;

    private CustomPopupPlacement[] SpeedPitchPopup_CustomPlacementCallback(Size popupSize, Size targetSize, Point targetOrigin)
    {
        // CustomPopupPlacement.Point is relative to the PlacementTarget's
        // top-left corner, NOT to the window. Compute in target-relative
        // coordinates, using the trigger's window-relative position only
        // for the 16px edge clamps.
        var anchor = SpeedPitchPopup.PlacementTarget as FrameworkElement;
        double targetLeftInWindow = 0;
        double targetTopInWindow = 0;
        if (anchor != null)
        {
            var targetOriginInWindow = anchor.TransformToAncestor(this).Transform(new Point(0, 0));
            targetLeftInWindow = targetOriginInWindow.X;
            targetTopInWindow = targetOriginInWindow.Y;
        }

        // Right-align the popup to the trigger's right edge, then clamp so
        // the popup stays >=16px inside both window edges.
        double x = targetSize.Width - popupSize.Width;
        x = Math.Clamp(x, 16 - targetLeftInWindow, ActualWidth - 16 - popupSize.Width - targetLeftInWindow);

        // Above the trigger (the -8 accounts for the card's outer shadow
        // margin); flip below only near the very top of the window.
        double y = -popupSize.Height - 8;
        if (targetTopInWindow - popupSize.Height < 16)
            y = targetSize.Height + 8;

        return new[]
        {
            new CustomPopupPlacement(new Point(x, y), PopupPrimaryAxis.Horizontal)
        };
    }

    private void MainWindow_PreviewMouseDownForSpeedPitch(object sender, MouseButtonEventArgs e)
    {
        if (!SpeedPitchPopup.IsOpen || _isClosingSpeedPitchPopup) return;
        if (IsInsideElement(e.OriginalSource, SpeedPitchPopupCard)) return;
        if (IsInsideElement(e.OriginalSource, MiniSpeedPitchButton)) return;
        if (IsInsideElement(e.OriginalSource, FpSpeedPitchButton)) return;
        BeginCloseSpeedPitchPopup();
    }

    private void DetachSpeedPitchOutsideClick() => PreviewMouseDown -= MainWindow_PreviewMouseDownForSpeedPitch;

    private void CloseSpeedPitchPopupImmediate()
    {
        if (!SpeedPitchPopup.IsOpen && !_isClosingSpeedPitchPopup) return;
        _isClosingSpeedPitchPopup = false;
        SpeedPitchPopupCard.BeginAnimation(UIElement.OpacityProperty, null);
        SpeedPitchPopupCard.Opacity = 1;
        SpeedPitchPopupTransform.BeginAnimation(TranslateTransform.YProperty, null);
        SpeedPitchPopupTransform.Y = 8;
        DetachSpeedPitchOutsideClick();
        SpeedPitchPopup.IsOpen = false;
    }

    private void SpeedPitchButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null || sender is not FrameworkElement anchor) return;
        if (ReferenceEquals(anchor, _suppressContextMenuReopen))
        {
            _suppressContextMenuReopen = null;
            return;
        }
        _suppressContextMenuReopen = null; // different/stale trigger: never block its first click
        if (_isClosingSpeedPitchPopup) return;
        if (SpeedPitchPopup.IsOpen)
        {
            BeginCloseSpeedPitchPopup();
            return;
        }
        if ((DateTime.UtcNow - _speedPitchPopupLastClosedUtc).TotalMilliseconds < 180) return;
        SpeedPitchPopup.PlacementTarget = anchor;
        RefreshSpeedPresetButtons();
        RefreshSpeedLinkUI();
        UpdateSpeedPitchTriggerLabels();
        PreviewMouseDown -= MainWindow_PreviewMouseDownForSpeedPitch;
        PreviewMouseDown += MainWindow_PreviewMouseDownForSpeedPitch;
        SpeedPitchPopup.IsOpen = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(180);
        SpeedPitchPopupCard.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
        SpeedPitchPopupTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(8, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
    }

    private void BeginCloseSpeedPitchPopup()
    {
        if (!SpeedPitchPopup.IsOpen || _isClosingSpeedPitchPopup) return;
        _isClosingSpeedPitchPopup = true;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var duration = TimeSpan.FromMilliseconds(140);
        var fade = new DoubleAnimation(1, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) =>
        {
            DetachSpeedPitchOutsideClick();
            SpeedPitchPopup.IsOpen = false;
            _isClosingSpeedPitchPopup = false;
            SpeedPitchPopupCard.BeginAnimation(UIElement.OpacityProperty, null);
            SpeedPitchPopupCard.Opacity = 1;
            SpeedPitchPopupTransform.BeginAnimation(TranslateTransform.YProperty, null);
            SpeedPitchPopupTransform.Y = 8;
        };
        SpeedPitchPopupCard.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        SpeedPitchPopupTransform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(0, 8, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
    }

    private void SpeedPitchClose_Click(object sender, RoutedEventArgs e) => BeginCloseSpeedPitchPopup();

    private void SpeedPitchCard_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            BeginCloseSpeedPitchPopup();
        }
    }

    private void SpeedLinkToggle_Click(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel == null) return;
        ViewModel.LinkSpeedPitch = !ViewModel.LinkSpeedPitch;
        RefreshSpeedLinkUI();
    }

    private void RefreshSpeedLinkUI()
    {
        if (ViewModel == null) return;
        bool linked = ViewModel.LinkSpeedPitch;
        var accent = new SolidColorBrush(Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF));
        var muted = new SolidColorBrush(Color.FromArgb(0xFF, 0xB0, 0xB3, 0xBC));
        SpeedLinkIcon.Fill = linked ? accent : muted;
        SpeedLinkLabel.Foreground = linked ? accent : muted;
        SpeedLinkPill.Background = linked ? accent : new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        SpeedLinkKnob.HorizontalAlignment = linked ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        SpeedLinkKnob.Margin = linked ? new Thickness(0, 0, 3, 0) : new Thickness(3, 0, 0, 0);
    }

    private void RefreshSpeedPresetButtons()
    {
        if (ViewModel == null) return;
        var presets = new (Border Chip, double Multiplier)[]
        {
            (SpPreset05, 0.5), (SpPreset075, 0.75), (SpPreset10, 1.0),
            (SpPreset125, 1.25), (SpPreset15, 1.5), (SpPreset20, 2.0),
        };
        foreach (var (chip, multiplier) in presets)
        {
            bool selected = Math.Abs(ViewModel.Speed - multiplier) < 0.005;
            chip.Background = new SolidColorBrush(selected
                ? Color.FromArgb(0x33, 0x4F, 0x8E, 0xF7)
                : Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
            chip.BorderBrush = new SolidColorBrush(selected
                ? Color.FromArgb(0xFF, 0x4F, 0x8E, 0xF7)
                : Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF));
            if (chip.Child is TextBlock text)
                text.Foreground = new SolidColorBrush(selected
                    ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        }
    }

    private void UpdateSpeedPitchTriggerLabels()
    {
        if (ViewModel == null) return;
        var accent = new SolidColorBrush(Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF));
        bool active = ViewModel.IsSpeedPitchModified;
        string label = ViewModel.SpeedButtonLabel;
        foreach (var (text, foreground) in new (TextBlock Text, Brush Foreground)[]
        {
            (MiniSpeedPitchLabel, active ? accent : new SolidColorBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF))),
            (FpSpeedPitchLabel, active ? accent : Brushes.White),
        })
        {
            text.Text = label;
            text.Foreground = foreground;
            text.FontSize = label.Length > 3 ? 12 : 13;
        }
    }

    private void SpeedPreset_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && ViewModel != null)
            ViewModel.SetSpeedPresetCommand.Execute(tag);
    }

    private void SpeedTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var tb = sender as TextBox;
            if (tb != null && ViewModel != null)
            {
                ViewModel.SpeedText = tb.Text;
                tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (sender is TextBox t && ViewModel != null)
                t.Text = ViewModel.SpeedText;
            e.Handled = true;
        }
    }

    private void PitchTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            var tb = sender as TextBox;
            if (tb != null && ViewModel != null)
            {
                ViewModel.PitchText = tb.Text;
                tb.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (sender is TextBox t && ViewModel != null)
                t.Text = ViewModel.PitchText;
            e.Handled = true;
        }
    }

    private void SpeedPitchReset_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel?.ResetSpeedPitchCommand.Execute(null);
    }

    private bool _resumePlaybackAfterSeek;
    private bool _seekScrubActive;
    private bool _seekScrubPaused;
    private Point _seekScrubStart;

    private void MiniPlayerLayout_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateMiniPlayerSeekBarWidth();

    private void MiniPlayerLayout_Loaded(object sender, RoutedEventArgs e)
        => UpdateMiniPlayerSeekBarWidth();

    private void UpdateMiniPlayerSeekBarWidth()
    {
        if (_sidebarAnimInProgress || !MiniPlayerLayoutGrid.IsLoaded || MiniPlayerLayoutGrid.ActualWidth <= 0) return;

        Point centerPoint = MiniPlayerTransportControls.TranslatePoint(
            new Point(MiniPlayerTransportControls.ActualWidth / 2, MiniPlayerTransportControls.ActualHeight / 2),
            MiniPlayerLayoutGrid);
        Point leftEdge = MiniPlayerTrackInfoPanel.TranslatePoint(
            new Point(MiniPlayerTrackInfoPanel.ActualWidth, MiniPlayerTrackInfoPanel.ActualHeight / 2), MiniPlayerLayoutGrid);
        Point rightEdge = MiniPlayerUtilityPanel.TranslatePoint(
            new Point(0, MiniPlayerUtilityPanel.ActualHeight / 2), MiniPlayerLayoutGrid);

        const double wallClearance = 24;
        double halfSpan = Math.Max(80, Math.Min(centerPoint.X - leftEdge.X, rightEdge.X - centerPoint.X) - wallClearance);
        MiniPlayerSeekBarGrid.Width = Math.Clamp(halfSpan * 2, 160, 1200);
        MiniPlayerSeekBarGrid.Margin = new Thickness(0, 0, 0, 10);
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel == null || ViewModel.Duration.TotalSeconds <= 0) return;
        var slider = (Slider)sender;

        // Grabbing the thumb itself â†’ normal drag (handled by DragStarted/DragCompleted)
        if (TryGetSeekThumb(slider, out var thumb) && IsPointInElement(thumb, e.GetPosition(thumb)))
            return;

        // Click anywhere on the bar â†’ jump there, and scrub (with pause) if the user drags.
        var pct = Math.Clamp(e.GetPosition(slider).X / Math.Max(1, slider.ActualWidth) * 100.0, 0, 100);
        slider.Value = pct; // TwoWay binding â†’ PlaybackProgress setter â†’ Seek()
        _seekScrubStart = e.GetPosition(slider);
        _seekScrubActive = true;
        _seekScrubPaused = false;
        slider.CaptureMouse();
        e.Handled = true;
    }

    private void SeekSlider_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_seekScrubActive || ViewModel == null) return;
        var slider = (Slider)sender;
        if (!slider.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed) return;

        var pos = e.GetPosition(slider);

        // Enter scrub-drag mode once the pointer actually moves (small threshold).
        if (!_seekScrubPaused && Math.Abs(pos.X - _seekScrubStart.X) > 5)
        {
            _seekScrubPaused = true;
            ViewModel.IsSeeking = true;
            _resumePlaybackAfterSeek = ViewModel.IsPlaying;
            if (ViewModel.IsPlaying)
                ViewModel.PlayPauseCommand.Execute(null);
        }

        if (_seekScrubPaused)
        {
            var pct = Math.Clamp(pos.X / Math.Max(1, slider.ActualWidth) * 100.0, 0, 100);
            slider.Value = pct; // IsSeeking setter â†’ live Position preview only
        }
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seekScrubActive) return;
        _seekScrubActive = false;
        var slider = (Slider)sender;
        slider.ReleaseMouseCapture();

        if (_seekScrubPaused && ViewModel != null)
        {
            _seekScrubPaused = false;
            ViewModel.IsSeeking = false;
            ViewModel.PlaybackProgress = slider.Value; // Apply the chosen position
            if (_resumePlaybackAfterSeek)
            {
                _resumePlaybackAfterSeek = false;
                ViewModel.PlayPauseCommand.Execute(null);
            }
        }
    }

    private void SeekSlider_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        if (ViewModel == null) return;
        ViewModel.IsSeeking = true;
        _resumePlaybackAfterSeek = ViewModel.IsPlaying;
        if (ViewModel.IsPlaying)
            ViewModel.PlayPauseCommand.Execute(null);
    }

    private void SeekSlider_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        if (ViewModel == null) return;
        ViewModel.IsSeeking = false;
        ViewModel.PlaybackProgress = ((Slider)sender).Value; // Apply the final chosen position
        if (_resumePlaybackAfterSeek)
        {
            _resumePlaybackAfterSeek = false;
            ViewModel.PlayPauseCommand.Execute(null);
        }
    }

    private bool TryGetSeekThumb(Slider slider, out Thumb? thumb)
    {
        thumb = slider.Template?.FindName("PART_Thumb", slider) as Thumb;
        return thumb != null;
    }

    private static bool IsPointInElement(FrameworkElement? element, Point point)
        => element != null
           && point.X >= 0 && point.Y >= 0
           && point.X <= element.ActualWidth && point.Y <= element.ActualHeight;

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // Ignore keyboard navigation while the back animation is running.
        if (_isBackTransitioning)
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F12)
        {
            string diag = SmoothScrollHelper.DumpDiagnostics();
            long gc0 = System.GC.CollectionCount(0), gc1 = System.GC.CollectionCount(1), gc2 = System.GC.CollectionCount(2);
            long mem = System.GC.GetTotalMemory(false) / 1024;
            diag += $" GC: gen0={gc0} gen1={gc1} gen2={gc2} memKB={mem}";
            diag += $" win={ActualWidth:F0}x{ActualHeight:F0}";

            try
            {
                int realized = 0;
                if (AllSongsListBox != null)
                {
                    var gen = AllSongsListBox.ItemContainerGenerator;
                    for (int i = 0; i < AllSongsListBox.Items.Count; i++)
                    {
                        if (gen.ContainerFromIndex(i) != null) realized++;
                    }
                }
                double vpH = 0;
                var sv = FindDescendant<ScrollViewer>(AllSongsListBox);
                if (sv != null) vpH = sv.ViewportHeight;
                diag += $" realized={realized} vpH={vpH:F0}";
            }
            catch { }

            try
            {
                var tier = System.Windows.Media.RenderCapability.Tier >> 16;
                diag += $" gpuTier={tier}";
                diag += $" blur={ViewModel?.WallpaperBlur:F1}";
            }
            catch { }

            LogHelper.LogInfo(diag);
            System.Diagnostics.Debug.WriteLine(diag);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            ClearColumnSelection();
            if (_queueIsDragging || _queueDragVisual != null || _queueCapturedElement != null)
            {
                LogHelper.LogInfo("[QUEUE_DRAG] DragCancel.Escape");
                CancelQueueDrag("Escape");
                e.Handled = true;
                return;
            }

            if (ViewModel != null)
            {
                // ESC is the only non-☰ gesture that closes the drawer. The
                // Back button must never consume a press merely to close it:
                // GoBack() no longer touches IsDrawerOpen, so handle ESC here.
                if (ViewModel.IsDrawerOpen)
                {
                    // Guard BEFORE mutating: a rapid Esc during an in-flight
                    // toggle is silently ignored (Esc still consumed).
                    if (ViewModel.TryBeginSidebarToggle())
                        ViewModel.IsDrawerOpen = false;
                    e.Handled = true;
                    return;
                }
                ViewModel.GoBackCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
    }

    private void Window_PreviewMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel?.ShowLyricsSettings == true && LyricsSettingsPanel != null)
        {
            var pos = e.GetPosition(LyricsSettingsPanel);
            if (pos.X < 0 || pos.Y < 0 || pos.X > LyricsSettingsPanel.ActualWidth || pos.Y > LyricsSettingsPanel.ActualHeight)
            {
                ViewModel.ShowLyricsSettings = false;
                AnimateLyricsSettingsPanel();
            }
        }
    }

    private void DrawerHome_Click(object sender, RoutedEventArgs e) => ViewModel?.NavigateCommand.Execute("home");

    private void LyricLine_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: LyricLine dataContext })
            ViewModel?.SeekToLyricCommand.Execute(dataContext);
    }

    public void PlaylistRename_Click(object sender, RoutedEventArgs e)
    {
        var p = GetPlaylistFromMenuItem(sender);
        if (p == null || ViewModel == null) return;
        RefreshPlaylistNameValidationSnapshot();
        ViewModel.RenamingPlaylist = p;
        ViewModel.RenamePlaylistName = p.Name;
        ViewModel.ShowRenamePlaylistOverlay = true;
        UpdateRenamePlaylistNameValidation();
        Dispatcher.BeginInvoke(() =>
        {
            RenamePlaylistNameBox?.SelectAll();
            RenamePlaylistNameBox?.Focus();
        });
    }

    public void PlaylistContextPlay_Click(object sender, RoutedEventArgs e)
    {
        var p = GetPlaylistFromMenuItem(sender);
        if (p != null)
            ViewModel?.PlayPlaylistCommand.Execute(p);
    }

    public void PlaylistContextDelete_Click(object sender, RoutedEventArgs e)
    {
        var p = GetPlaylistFromMenuItem(sender);
        if (p != null)
            ViewModel?.DeletePlaylistCommand.Execute(p);
    }

    private static PlaylistViewModel? GetPlaylistFromMenuItem(object sender)
    {
        return GetContextMenuDataContext<PlaylistViewModel>(sender);
    }

    private PlaylistViewModel? _addToPlaylistSelected;
    private bool _returnToAddToPlaylistAfterCreate;
    private bool _addToPlaylistCreateConfirmed;
    private PlaylistViewModel? _addToPlaylistPreCreateSelection;
    private int _addToPlaylistKnownCount;

    private void RestoreAddToPlaylistAfterCreate()
    {
        if (ViewModel == null) return;
        bool confirmed = _addToPlaylistCreateConfirmed;
        var previous = _addToPlaylistPreCreateSelection;
        _addToPlaylistCreateConfirmed = false;
        _addToPlaylistPreCreateSelection = null;
        ShowAddToPlaylistModal();
        if (confirmed)
        {
            var newest = ViewModel.Playlists.OrderByDescending(p => p.Id).FirstOrDefault();
            if (newest != null)
            {
                _addToPlaylistSelected = newest;
                BuildAddToPlaylistRows();
                UpdateAddToPlaylistSelector();
            }
        }
        else if (previous != null && ViewModel.Playlists.Contains(previous))
        {
            _addToPlaylistSelected = previous;
            BuildAddToPlaylistRows();
            UpdateAddToPlaylistSelector();
        }
    }

    private void ShowAddToPlaylistModal()
    {
        if (ViewModel == null) return;
        CancelPlaylistPopupCloseAnimation();
        _addToPlaylistSelected = ViewModel.Playlists.FirstOrDefault();
        _addToPlaylistKnownCount = ViewModel.Playlists.Count;
        AddToPlaylistSubtitle.Text = ViewModel.PendingTracksToAdd is { Count: > 0 } pending
            ? $"{pending.Count} {(pending.Count == 1 ? "song" : "songs")}"
            : (ViewModel.BottomSheetTrack ?? ViewModel.CurrentTrack)?.Title ?? string.Empty;
        BuildAddToPlaylistRows();
        UpdateAddToPlaylistSelector();
        AddToPlaylistOverlay.Visibility = Visibility.Visible;
        AddToPlaylistAddButton.IsEnabled = _addToPlaylistSelected != null;
        var card = AddToPlaylistCard;
        card.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = new ScaleTransform(0.96, 0.96);
        card.RenderTransform = scale;
        card.BeginAnimation(UIElement.OpacityProperty, null);
        card.Opacity = 0;
        var duration = TimeSpan.FromMilliseconds(180);
        var fade = MotionTokens.SplineAnimation(0.0, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
        fade.Completed += (_, _) =>
        {
            card.BeginAnimation(UIElement.OpacityProperty, null);
            card.Opacity = 1;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        };
        card.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, MotionTokens.SplineAnimation(0.96, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y), HandoffBehavior.SnapshotAndReplace);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, MotionTokens.SplineAnimation(0.96, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y), HandoffBehavior.SnapshotAndReplace);
        Dispatcher.BeginInvoke(() => AddToPlaylistOverlay.Focus());
    }

    private void HideAddToPlaylistModal()
    {
        CancelPlaylistPopupCloseAnimation();
        AddToPlaylistOverlay.Visibility = Visibility.Collapsed;
    }

    private void AddToPlaylistPlaylistsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (AddToPlaylistOverlay.Visibility != Visibility.Visible) return;
        bool grew = ViewModel != null && ViewModel.Playlists.Count > _addToPlaylistKnownCount;
        BuildAddToPlaylistRows();
        if (grew && ViewModel != null)
        {
            var newest = ViewModel.Playlists.OrderByDescending(p => p.Id).FirstOrDefault();
            if (newest != null) SelectAddToPlaylistPlaylist(newest);
        }
        else if (_addToPlaylistSelected == null || ViewModel == null || !ViewModel.Playlists.Contains(_addToPlaylistSelected))
        {
            _addToPlaylistSelected = ViewModel?.Playlists.FirstOrDefault();
            UpdateAddToPlaylistSelector();
        }
        _addToPlaylistKnownCount = ViewModel?.Playlists.Count ?? 0;
    }

    private void UpdateAddToPlaylistSelector()
    {
        var selected = _addToPlaylistSelected;
        AddToPlaylistSelectedName.Text = selected?.Name ?? "Create a playlist...";
        AddToPlaylistSelectedName.Foreground = selected != null
            ? Brushes.White
            : new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
        AddToPlaylistSelectedCount.Text = selected != null ? (selected.TrackCount == 1 ? "1 song" : $"{selected.TrackCount} songs") : string.Empty;
        AddToPlaylistSelectedCountPill.Visibility = selected != null ? Visibility.Visible : Visibility.Collapsed;
        AddToPlaylistAddButton.IsEnabled = selected != null;
    }

    private void SelectAddToPlaylistPlaylist(PlaylistViewModel playlist)
    {
        _addToPlaylistSelected = playlist;
        BeginClosePlaylistPopup();
        BuildAddToPlaylistRows();
        UpdateAddToPlaylistSelector();
    }

    private Border CreateAddToPlaylistBadge(double size)
    {
        var badge = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 4),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0xFF, 0x4A, 0x7B, 0xF7), 0),
                    new GradientStop(Color.FromArgb(0xFF, 0x6C, 0x47, 0xE8), 1)
                }
            }
        };
        badge.Child = new System.Windows.Shapes.Path
        {
            Data = (Geometry)FindResource("Icon.Playlist"),
            Fill = Brushes.White,
            Stretch = Stretch.Uniform,
            Width = size * 0.54,
            Height = size * 0.54,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        return badge;
    }

    private void BuildAddToPlaylistRows()
    {
        AddToPlaylistRows.Children.Clear();
        if (ViewModel == null) return;
        foreach (var playlist in ViewModel.Playlists)
        {
            var isSelected = ReferenceEquals(playlist, _addToPlaylistSelected);
            var grid = new Grid { Margin = new Thickness(4, 0, 4, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(CreateAddToPlaylistBadge(32));
            var name = new TextBlock
            {
                Text = playlist.Name,
                FontSize = 13.5,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 8, 0),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(name, 1);
            grid.Children.Add(name);
            var count = new TextBlock
            {
                Text = playlist.TrackCount == 1 ? "1 song" : $"{playlist.TrackCount} songs",
                FontSize = 11.5,
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xB0, 0xBC, 0xD0)),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            Grid.SetColumn(count, 2);
            grid.Children.Add(count);
            var check = new System.Windows.Shapes.Path
            {
                Data = (Geometry)FindResource("Icon.Check"),
                Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0x7B, 0x8F, 0xF7)),
                Stretch = Stretch.Uniform,
                Width = 14,
                Height = 14,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = isSelected ? Visibility.Visible : Visibility.Collapsed
            };
            Grid.SetColumn(check, 3);
            grid.Children.Add(check);
            var row = new Border
            {
                Height = 46,
                CornerRadius = new CornerRadius(8),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = grid
            };
            var captured = playlist;
            row.MouseLeftButtonUp += (_, _) => SelectAddToPlaylistPlaylist(captured);
            row.MouseEnter += (_, _) => row.Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            AddToPlaylistRows.Children.Add(row);
        }

        AddToPlaylistRows.Children.Add(new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(10, 4, 10, 6)
        });

        var newGrid = new Grid { Margin = new Thickness(4, 0, 4, 0) };
        newGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        newGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var newBadge = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(0x24, 0x6C, 0x7C, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M12,4 V20 M4,12 H20"),
                Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0x8B, 0x9D, 0xFF)),
                StrokeThickness = 1.8,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Stretch = Stretch.Uniform,
                Width = 16,
                Height = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        newGrid.Children.Add(newBadge);
        var newText = new TextBlock
        {
            Text = "New Playlist",
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x9A, 0xB0, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(newText, 1);
        newGrid.Children.Add(newText);
        var newRow = new Border
        {
            Height = 46,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = newGrid
        };
        newRow.MouseLeftButtonUp += (_, _) =>
        {
            // Clean modal handoff: hide AddToPlaylist (single backdrop),
            // remember to return after create/cancel with selection state.
            CancelPlaylistPopupCloseAnimation();
            _addToPlaylistPreCreateSelection = _addToPlaylistSelected;
            _addToPlaylistCreateConfirmed = false;
            _returnToAddToPlaylistAfterCreate = true;
            AddToPlaylistOverlay.Visibility = Visibility.Collapsed;
            ShowNewPlaylistOverlay();
        };
        newRow.MouseEnter += (_, _) => newRow.Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
        newRow.MouseLeave += (_, _) => newRow.Background = Brushes.Transparent;
        AddToPlaylistRows.Children.Add(newRow);
    }

    private bool _isClosingPlaylistPopup;

    private TransformGroup EnsurePlaylistPopupTransform()
    {
        var card = AddToPlaylistPopupCard;
        if (card.RenderTransform is TransformGroup existing) return existing;
        var group = new TransformGroup();
        group.Children.Add(new ScaleTransform(1, 1));
        group.Children.Add(new TranslateTransform(0, 0));
        card.RenderTransform = group;
        return group;
    }

    private void AnimatePlaylistChevron(double targetAngle)
    {
        try
        {
            var anim = MotionTokens.SplineAnimation(AddToPlaylistChevronRotate.Angle, targetAngle, TimeSpan.FromMilliseconds(130), DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            Timeline.SetDesiredFrameRate(anim, 120);
            AddToPlaylistChevronRotate.BeginAnimation(RotateTransform.AngleProperty, anim, HandoffBehavior.SnapshotAndReplace);
        }
        catch { }
    }

    private void PlayPlaylistPopupOpenAnimation()
    {
        try
        {
            var group = EnsurePlaylistPopupTransform();
            var scale = (ScaleTransform)group.Children[0];
            var translate = (TranslateTransform)group.Children[1];
            var card = AddToPlaylistPopupCard;
            card.BeginAnimation(UIElement.OpacityProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            card.Opacity = 0;
            scale.ScaleY = 0.96;
            translate.Y = -6;
            var duration = TimeSpan.FromMilliseconds(130);
            var fade = MotionTokens.SplineAnimation(0.0, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            var slide = MotionTokens.SplineAnimation(-6, 0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            var grow = MotionTokens.SplineAnimation(0.96, 1.0, duration, DetailCurveP1X, DetailCurveP1Y, DetailCurveP2X, DetailCurveP2Y);
            Timeline.SetDesiredFrameRate(fade, 120);
            Timeline.SetDesiredFrameRate(slide, 120);
            Timeline.SetDesiredFrameRate(grow, 120);
            fade.Completed += (_, _) =>
            {
                card.BeginAnimation(UIElement.OpacityProperty, null);
                card.Opacity = 1;
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleY = 1;
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            };
            card.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow, HandoffBehavior.SnapshotAndReplace);
            AnimatePlaylistChevron(90);
        }
        catch { }
    }

    // Reverse of the open animation (130ms EaseIn): fade/slide/scale out,
    // chevron rotates back; IsOpen=false only in the completion callback.
    private void BeginClosePlaylistPopup()
    {
        if (!AddToPlaylistPopup.IsOpen || _isClosingPlaylistPopup) return;
        _isClosingPlaylistPopup = true;
        try
        {
            var group = EnsurePlaylistPopupTransform();
            var scale = (ScaleTransform)group.Children[0];
            var translate = (TranslateTransform)group.Children[1];
            var card = AddToPlaylistPopupCard;
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            var duration = TimeSpan.FromMilliseconds(130);
            var fade = new DoubleAnimation(card.Opacity, 0.0, duration) { EasingFunction = easeIn };
            var slide = new DoubleAnimation(translate.Y, -6, duration) { EasingFunction = easeIn };
            var shrink = new DoubleAnimation(scale.ScaleY, 0.96, duration) { EasingFunction = easeIn };
            Timeline.SetDesiredFrameRate(fade, 120);
            fade.Completed += (_, _) =>
            {
                AddToPlaylistPopup.IsOpen = false;
                _isClosingPlaylistPopup = false;
                _addToPlaylistPopupLastClosedUtc = DateTime.UtcNow;
                card.BeginAnimation(UIElement.OpacityProperty, null);
                card.Opacity = 1;
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleY = 1;
                translate.BeginAnimation(TranslateTransform.YProperty, null);
                translate.Y = 0;
            };
            card.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
            translate.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, shrink, HandoffBehavior.SnapshotAndReplace);
            AnimatePlaylistChevron(-90);
        }
        catch
        {
            AddToPlaylistPopup.IsOpen = false;
            _isClosingPlaylistPopup = false;
            _addToPlaylistPopupLastClosedUtc = DateTime.UtcNow;
        }
    }

    private void CancelPlaylistPopupCloseAnimation()
    {
        if (!AddToPlaylistPopup.IsOpen && !_isClosingPlaylistPopup) return;
        _isClosingPlaylistPopup = false;
        try
        {
            var group = EnsurePlaylistPopupTransform();
            var scale = (ScaleTransform)group.Children[0];
            var translate = (TranslateTransform)group.Children[1];
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleY = 1;
            translate.BeginAnimation(TranslateTransform.YProperty, null);
            translate.Y = 0;
            AddToPlaylistPopupCard.BeginAnimation(UIElement.OpacityProperty, null);
            AddToPlaylistPopupCard.Opacity = 1;
            AddToPlaylistChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            AddToPlaylistChevronRotate.Angle = -90;
        }
        catch { }
        if (AddToPlaylistPopup.IsOpen) AddToPlaylistPopup.IsOpen = false;
        _addToPlaylistPopupLastClosedUtc = DateTime.UtcNow;
    }

    private DateTime _addToPlaylistPopupLastClosedUtc = DateTime.MinValue;

    private void AddToPlaylistPopup_Closed(object? sender, EventArgs e)
    {
        _addToPlaylistPopupLastClosedUtc = DateTime.UtcNow;
        NoteMenuClosedOnAnchor(AddToPlaylistSelector);
    }

    private void AddToPlaylistSelector_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _suppressContextMenuReopen))
        {
            _suppressContextMenuReopen = null;
            return;
        }
        _suppressContextMenuReopen = null; // different/stale trigger: never block its first click
        if (_isClosingPlaylistPopup) return; // let the close finish cleanly
        if (AddToPlaylistPopup.IsOpen)
        {
            BeginClosePlaylistPopup();
            return;
        }
        // Same-click re-open suppression (outside-click close path).
        if ((DateTime.UtcNow - _addToPlaylistPopupLastClosedUtc).TotalMilliseconds < 180)
            return;
        BuildAddToPlaylistRows();
        AddToPlaylistPopup.IsOpen = true;
        PlayPlaylistPopupOpenAnimation();
    }

    private void AddToPlaylistConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_addToPlaylistSelected == null) return;
        var selected = _addToPlaylistSelected;
        HideAddToPlaylistModal();
        ViewModel?.SelectPlaylistForAddCommand.Execute(selected);
    }

    private void AddToPlaylistCancel_Click(object sender, RoutedEventArgs e) => CancelAddToPlaylistModal();

    private void AddToPlaylistBackdrop_Click(object sender, MouseButtonEventArgs e) => CancelAddToPlaylistModal();

    private void AddToPlaylistOverlay_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (AddToPlaylistPopup.IsOpen)
                BeginClosePlaylistPopup();
            else
                CancelAddToPlaylistModal();
        }
        else if (e.Key == Key.Enter && !AddToPlaylistPopup.IsOpen && AddToPlaylistAddButton.IsEnabled)
        {
            e.Handled = true;
            AddToPlaylistConfirm_Click(sender, e);
        }
    }

    private void CancelAddToPlaylistModal()
    {
        HideAddToPlaylistModal();
        ViewModel?.CancelAddToPlaylist();
    }

    private void AddToPlaylistButton_MouseEnter(object sender, MouseEventArgs e) => AnimateAddToPlaylistButtonScale(sender as Button, 1.03);

    private void AddToPlaylistButton_MouseLeave(object sender, MouseEventArgs e) => AnimateAddToPlaylistButtonScale(sender as Button, 1.0);

    private static void AnimateAddToPlaylistButtonScale(Button? button, double scale)
    {
        if (button == null) return;
        if (button.RenderTransform is not ScaleTransform transform)
        {
            transform = new ScaleTransform(1, 1);
            button.RenderTransform = transform;
            button.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var duration = TimeSpan.FromMilliseconds(200);
        var animX = MotionTokens.SplineAnimation(transform.ScaleX, scale, duration, 0.22, 1.0, 0.36, 1.0);
        var animY = MotionTokens.SplineAnimation(transform.ScaleY, scale, duration, 0.22, 1.0, 0.36, 1.0);
        if (Math.Abs(scale - 1.0) < 0.001)
        {
            animX.Completed += (_, _) => SnapScaleToIdentity(transform);
            animY.Completed += (_, _) => SnapScaleToIdentity(transform);
        }
        transform.BeginAnimation(ScaleTransform.ScaleXProperty, animX, HandoffBehavior.SnapshotAndReplace);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, animY, HandoffBehavior.SnapshotAndReplace);
    }

    private void ThemePreset_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: string dataContext })
            ViewModel?.ApplyThemeCommand.Execute(dataContext);
    }

    private void WallpaperItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: MusicPlayer.Models.WallpaperItem item })
        {
            ShowWallpaperPreview(item);
            ViewModel?.SelectWallpaperCommand.Execute(item);
        }
    }

    // WallpaperItem_Click instant feedback: keep the current stable wallpaper
    // visible until the full-quality path (RebuildBlurCache, generation-guarded)
    // replaces it. Never paint a 240px thumbnail or a 320x180 blurred render as
    // the application background â€” that is what caused the low-quality flash.
    private void ShowWallpaperPreview(MusicPlayer.Models.WallpaperItem item)
    {
        // Intentionally no-op for the display surface: the selection triggers
        // BackgroundImagePath change -> OnBackgroundPropertyChanged -> RebuildBlurCache
        // (generation-guarded), which prepares and commits the full-quality image.
    }

    private void WallpaperCategory_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string category })
            ViewModel?.SelectWallpaperCategoryCommand.Execute(category);
    }

    private void AudioEditorExport_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show("Audio Editor: Select a track and use Trim start/end to export a 10s clip (demo: uses NAudio WaveFileWriter).", "Audio Editor");
    }

    // â”€â”€â”€ More options popup (â‹® button) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    private void MoreOptionsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressNextClickFromMenuDismiss)
        {
            _suppressNextClickFromMenuDismiss = false;
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        if (IsDismissClickOnSameButton(sender as ButtonBase))
        {
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        var track = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (track != null)
        {
            if (sender is ButtonBase b) _lastMenuTriggerButton = b;
            ShowTrackContextMenu(track, sender as FrameworkElement, nowPlaying: true);
        }
    }

    private void TrackMenu_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressNextClickFromMenuDismiss)
        {
            _suppressNextClickFromMenuDismiss = false;
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        if (IsDismissClickOnSameButton(sender as ButtonBase))
        {
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        if (sender is FrameworkElement { DataContext: MusicTrack dataContext })
        {
            if (sender is ButtonBase b) _lastMenuTriggerButton = b;
            ShowTrackContextMenu(dataContext, (FrameworkElement)sender, nowPlaying: false);
        }
    }

    private void MoreOptionShare_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (t == null) return;
        var data = new DataObject(DataFormats.UnicodeText, $"{t.Title} - {t.Artist}");
        System.Windows.Clipboard.SetDataObject(data);
        MessageBox.Show("Track info copied to clipboard.", "Share");
    }

    private void MoreOptionInfo_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (t == null) return;
        MessageBox.Show($"Title: {t.Title}\nArtist: {t.Artist}\nAlbum: {t.Album}\nDuration: {t.Duration:mm\\:ss}\nPath: {t.FilePath}", "Track Info");
    }

    private void MoreOptionFavorite_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        ViewModel?.ToggleFavoriteForTrack(t);
    }

    private void MoreOptionPlayNext_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (t == null) return;
        MessageBox.Show("Play next: coming soon.", "Play Next");
    }

    private void MoreOptionAddTo_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (ViewModel != null && t != null)
            ViewModel.BottomSheetTrack = t;
        ViewModel?.OpenPlaylistSelectCommand.Execute(null);
    }

    private void MoreOptionEnqueue_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.ShowQueuePanelCommand.Execute(null);
    }

    private void MoreOptionRingtone_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show("Ringtone cutter coming soon.", "Ringtone");
    }

    private void MoreOptionTrim_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show("Audio trim coming soon.", "Trim");
    }

    private void MoreOptionArtwork_Click(object sender, RoutedEventArgs e)
    {
        var track = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (track is null) return;
        MessageBox.Show("Artwork editing coming soon.", "Artwork");
    }

    private void MoreOptionDelete_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (t == null) return;
        var result = MessageBox.Show($"Delete \"{t.Title}\"?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result == MessageBoxResult.Yes)
        {
            MessageBox.Show("Delete functionality coming soon.", "Delete");
        }
    }

    private void MoreOptionArtist_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (t == null) return;
        var artist = t.Artist;
        LogHelper.LogInfo($"MoreOptionArtist: artist='{artist}' ctxTrackSet={ViewModel?.MoreOptionsContextTrack?.Title ?? "(null)"} showFp={ViewModel?.ShowFullPlayer}");
        // Pre-decode full-res artist image NOW, while FullPlayer slides down,
        // instead of after the detail page appears. Deduped/cached by the
        // coordinator; the detail binding then hits cache or the in-flight load.
        _ = MusicPlayer.ImageLoading.ImageLoadingCoordinator.Instance?.LoadArtistImageAsync(
            artist, true, MusicPlayer.ImageLoading.ImagePriority.Playback);
        _pendingFullPlayerDetailEntrance = true;
        _pendingNavAction = () => ViewModel?.NavigateToArtist(artist);
        ViewModel!.ShowFullPlayer = false;
    }

    private void MoreOptionAlbum_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.MoreOptionsContextTrack ?? ViewModel?.CurrentTrack;
        if (t == null) return;
        var album = t.Album;
        var artist = t.Artist;
        // Plain (non-hero) navigation like WinUI: do not publish the current
        // track as provisional art — it flashes its own cover, then swaps to
        // the album's canonical cover when the async load lands. Null shows
        // the neutral placeholder until the canonical cover arrives once.
        // Pre-decode the current track's small cover now (warms decoder/cache
        // while FullPlayer slides down); canonical cover still loads on navigate.
        _ = MusicPlayer.ImageLoading.ImageLoadingCoordinator.Instance?.LoadAlbumArtAsync(
            t, t.FilePath, MusicPlayer.ImageLoading.ImageQuality.Small, MusicPlayer.ImageLoading.ImagePriority.Visible);
        _pendingFullPlayerDetailEntrance = true;
        _pendingNavAction = () => ViewModel?.NavigateToAlbum(album, artist, null);
        ViewModel!.ShowFullPlayer = false;
    }

    private Action? _pendingNavAction;
    private bool _closeFullPlayerFadeOnly;

    internal void ShowTrackContextMenu(MusicTrack track, FrameworkElement? anchor, bool nowPlaying)
    {
        if (ViewModel == null) return;
        if (_suppressNextClickFromMenuDismiss)
        {
            _suppressNextClickFromMenuDismiss = false;
            _lastMenuTriggerButton = null;
            return;
        }
        // Toggle fix: clicking the anchor while its menu is open closes the
        // menu on MouseDown, then fires Click with IsOpen already false.
        // Suppress the re-open when (a) PreviewMouseDown saw this anchor's
        // menu open (flag, consumed here regardless of hold duration), or
        // (b) the same anchor's menu closed <180ms ago.
        if (IsDismissClickOnSameButton(anchor as ButtonBase))
        {
            _lastMenuTriggerButton = null;
            return;
        }
        if (WasDismissClickOnAnchor(anchor)) return; // Win32 cursor still inside this button: dismiss click, never re-open
        if (anchor != null && ReferenceEquals(anchor, _suppressContextMenuReopen))
        {
            _suppressContextMenuReopen = null;
            return;
        }
        _suppressContextMenuReopen = null; // different/stale trigger: never block its first click
        if (anchor != null
            && ReferenceEquals(anchor, _lastClosedContextMenuTarget)
            && (DateTime.UtcNow - _lastClosedContextMenuUtc).TotalMilliseconds < 180)
            return;
        ViewModel.BottomSheetTrack = track;
        ViewModel.MoreOptionsContextTrack = track;
        if (anchor is ButtonBase triggerButton) _lastMenuTriggerButton = triggerButton;
        PopulateTrackActionFlyout(track, nowPlaying);
        ShowActionFlyout(anchor, anchor != null
            ? (nowPlaying ? PlacementMode.Top : PlacementMode.Bottom)
            : PlacementMode.MousePoint);
    }

    /// <summary>Folder menu for unified explorer rows (⋮ button / right-click).</summary>
    internal void ShowFolderRowMenu(MusicPlayer.Models.FolderItem folder, FrameworkElement? anchor)
    {
        if (ViewModel == null) return;
        if (_suppressNextClickFromMenuDismiss)
        {
            _suppressNextClickFromMenuDismiss = false;
            _lastMenuTriggerButton = null;
            return;
        }
        if (IsDismissClickOnSameButton(anchor as ButtonBase))
        {
            _lastMenuTriggerButton = null;
            return;
        }
        if (WasDismissClickOnAnchor(anchor)) return;
        if (anchor != null && ReferenceEquals(anchor, _suppressContextMenuReopen))
        {
            _suppressContextMenuReopen = null;
            return;
        }
        _suppressContextMenuReopen = null;
        if (anchor != null
            && ReferenceEquals(anchor, _lastClosedContextMenuTarget)
            && (DateTime.UtcNow - _lastClosedContextMenuUtc).TotalMilliseconds < 180)
            return;

        ActionFlyoutItemsHost.Children.Clear();
        ActionFlyoutItemsHost.Children.Add(ActionFlyoutItem("Open", "Icon.Folder", () => ViewModel.NavigateToFolder(folder.Path)));
        if (folder.IsManaged)
        {
            ActionFlyoutSeparator();
            ActionFlyoutItemsHost.Children.Add(ActionFlyoutItem("Remove Folder", "Icon.Folder", () => ViewModel.RemoveManagedFolderCommand.Execute(folder), danger: true));
        }
        if (anchor is ButtonBase triggerButton) _lastMenuTriggerButton = triggerButton;
        ShowActionFlyout(anchor, anchor != null ? PlacementMode.Bottom : PlacementMode.MousePoint);
    }

    internal void ShowTrackContextMenuAtMouse(MusicTrack track)
    {
        if (ViewModel == null) return;
        ViewModel.BottomSheetTrack = track;
        ViewModel.MoreOptionsContextTrack = track;
        PopulateTrackActionFlyout(track, nowPlaying: false);
        ShowActionFlyout(this, PlacementMode.MousePoint);
    }

    private void LibraryMoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel == null || sender is not FrameworkElement anchor) return;
        // Toggle fix (same guard as track menus): a click that just closed
        // this anchor's menu must not immediately re-open it.
        if (_suppressNextClickFromMenuDismiss)
        {
            _suppressNextClickFromMenuDismiss = false;
            _lastMenuTriggerButton = null;
            e.Handled = true;
            return;
        }
        if (IsDismissClickOnSameButton(anchor as ButtonBase))
        {
            _lastMenuTriggerButton = null;
            return;
        }
        if (WasDismissClickOnAnchor(anchor)) return; // Win32 cursor still inside this button: dismiss click, never re-open
        if (ReferenceEquals(anchor, _suppressContextMenuReopen))
        {
            _suppressContextMenuReopen = null;
            return;
        }
        _suppressContextMenuReopen = null; // different/stale trigger: never block its first click
        if (ReferenceEquals(anchor, _lastClosedContextMenuTarget)
            && (DateTime.UtcNow - _lastClosedContextMenuUtc).TotalMilliseconds < 180)
            return;
        ActionFlyoutItemsHost.Children.Clear();
        ActionFlyoutItemsHost.Children.Add(ActionFlyoutItem("Select", "Icon.Check", () => ViewModel.ToggleSelectModeCommand.Execute(null)));
        ActionFlyoutItemsHost.Children.Add(ActionFlyoutItem("Sort by", "Icon.Sort", () => ViewModel.OpenSortMenuCommand.Execute(null)));
        bool inFoldersSystem = ViewModel.CurrentView is "folders" or "folder_detail"
            || (string.Equals(ViewModel.CurrentView, "songs", StringComparison.OrdinalIgnoreCase)
                && string.Equals(ViewModel.CurrentTab, "folders", StringComparison.OrdinalIgnoreCase));
        if (inFoldersSystem)
            ActionFlyoutItemsHost.Children.Add(ActionFlyoutItem("Hidden Files", "Icon.Hide", () => ViewModel.OpenHiddenFilesCommand.Execute(null)));
        ActionFlyoutSeparator();
        ActionFlyoutItemsHost.Children.Add(ActionFlyoutItem("Refresh metadata", "Icon.Refresh", () => ViewModel.RefreshMetadataCommand.Execute(null)));
        if (anchor is ButtonBase triggerButton) _lastMenuTriggerButton = triggerButton;
        ShowActionFlyout(anchor, PlacementMode.Bottom);
    }

    private void PopulateTrackActionFlyout(MusicTrack track, bool nowPlaying)
    {
        ActionFlyoutItemsHost.Children.Clear();

        Button Item(string text, string iconKey, Action onClick, bool danger = false)
            => ActionFlyoutItem(text, iconKey, onClick, danger);

        void Sep() => ActionFlyoutSeparator();

        if (track.IsHidden)
        {
            // Hidden items (Folders eye-on only): Restore is the ONLY action.
            ActionFlyoutItemsHost.Children.Add(Item("Restore", "EyeOutlineGeometry", () => ViewModel?.UnhideTrackCommand.Execute(track)));
            return;
        }

        if (!nowPlaying && string.Equals(ViewModel?.CurrentView, "playlist_detail", StringComparison.Ordinal))
        {
            // Dedicated Playlist Details menu: ONLY these 4 items. Both the
            // ⋮ overflow (ShowTrackContextMenu) and right-click
            // (ShowTrackContextMenuAtMouse, which TrackTableRow intercepts)
            // funnel through here, so playlist rows can never leak the
            // general library items. All other pages keep the full menu.
            ActionFlyoutItemsHost.Children.Add(Item("Play", "Icon.Play", () => ViewModel?.PlayTrackCommand.Execute(track)));
            ActionFlyoutItemsHost.Children.Add(Item("Play Next", "Icon.Next", () => ViewModel?.PlayNextCommand.Execute(track)));
            ActionFlyoutItemsHost.Children.Add(Item("Add to Queue", "Icon.Queue", () => ViewModel?.AddToQueueCommand.Execute(track)));
            Sep();
            ActionFlyoutItemsHost.Children.Add(Item("Remove from Playlist", "Icon.Delete", () => ViewModel?.RemoveTrackFromPlaylistCommand.Execute(track), danger: true));
            return;
        }

        if (!nowPlaying)
        {
            ActionFlyoutItemsHost.Children.Add(Item("Play next", "Icon.Next", () => BottomSheetPlayNext_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Add to queue", "Icon.Queue", () => BottomSheetEnqueue_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Add to playlist", "Icon.Plus", () => BottomSheetAddTo_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item(track.IsFavorite ? "Remove from favorites" : "Add to favorites",
                track.IsFavorite ? "Icon.FavoriteFilled" : "Icon.Favorite",
                () => ViewModel?.ToggleTrackFavoriteCommand.Execute(track)));
            Sep();
            ActionFlyoutItemsHost.Children.Add(Item("Details", "Icon.Info", () => ViewModel?.OpenTrackInfoCommand.Execute(track)));
            ActionFlyoutItemsHost.Children.Add(Item("Edit artwork", "Icon.Artwork", () => BottomSheetArtwork_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Trim", "Icon.Trim", () => BottomSheetTrim_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Set as ringtone", "Icon.Ringtone", () => BottomSheetRingtone_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Share", "Icon.Share", () => BottomSheetShare_Click(track, new RoutedEventArgs())));
            Sep();
            ActionFlyoutItemsHost.Children.Add(Item("Hide", "EyeOffOutlineGeometry", () => MoreOptionHide_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Delete", "Icon.Delete", () => BottomSheetDelete_Click(track, new RoutedEventArgs()), danger: true));
        }
        else
        {
            ActionFlyoutItemsHost.Children.Add(Item("Add to playlist", "Icon.Plus", () => MoreOptionAddTo_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Go to artist", "Icon.Artist", () => MoreOptionArtist_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Go to album", "Icon.Album", () => MoreOptionAlbum_Click(track, new RoutedEventArgs())));
            Sep();
            ActionFlyoutItemsHost.Children.Add(Item("Sleep timer", "Icon.Timer", () => MoreOptionTimer_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Edit artwork", "Icon.Artwork", () => MoreOptionArtwork_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Set as ringtone", "Icon.Ringtone", () => MoreOptionRingtone_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Details", "Icon.Info", () => MoreOptionInfo_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Share", "Icon.Share", () => MoreOptionShare_Click(track, new RoutedEventArgs())));
            Sep();
            ActionFlyoutItemsHost.Children.Add(Item("Hide", "EyeOffOutlineGeometry", () => MoreOptionHide_Click(track, new RoutedEventArgs())));
            ActionFlyoutItemsHost.Children.Add(Item("Delete", "Icon.Delete", () => MoreOptionDelete_Click(track, new RoutedEventArgs()), danger: true));
        }
    }

    private void BottomSheetArtist_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        var artist = t.Artist;
        _ = MusicPlayer.ImageLoading.ImageLoadingCoordinator.Instance?.LoadArtistImageAsync(
            artist, true, MusicPlayer.ImageLoading.ImagePriority.Playback);
        _pendingFullPlayerDetailEntrance = true;
        Dispatcher.BeginInvoke(() => ViewModel?.NavigateToArtist(artist));
    }

    private void BottomSheetAlbum_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        var album = t.Album;
        var artist = t.Artist;
        // Non-hero navigation: no provisional track cover (see MoreOptionAlbum).
        _ = MusicPlayer.ImageLoading.ImageLoadingCoordinator.Instance?.LoadAlbumArtAsync(
            t, t.FilePath, MusicPlayer.ImageLoading.ImageQuality.Small, MusicPlayer.ImageLoading.ImagePriority.Visible);
        _pendingFullPlayerDetailEntrance = true;
        Dispatcher.BeginInvoke(() => ViewModel?.NavigateToAlbum(album, artist, null));
    }

    private void BottomSheetPlayNext_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        MessageBox.Show("Play next: coming soon.", "Play Next");
    }

    private void BottomSheetAddTo_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.OpenPlaylistSelectCommand.Execute(null);
    }

    private void BottomSheetEnqueue_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        MessageBox.Show("Enqueue: coming soon.", "Enqueue");
    }

    private void BottomSheetRingtone_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        MessageBox.Show("Ringtone cutter coming soon.", "Ringtone");
    }

    private void BottomSheetTrim_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        MessageBox.Show("Audio trim coming soon.", "Trim");
    }

    private void BottomSheetArtwork_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.BottomSheetTrack is null) return;
        MessageBox.Show("Artwork editing coming soon.", "Artwork");
    }

    private void BottomSheetShare_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        var data = new DataObject(DataFormats.UnicodeText, $"{t.Title} - {t.Artist}");
        System.Windows.Clipboard.SetDataObject(data);
        MessageBox.Show("Track info copied to clipboard.", "Share");
    }

    private void BottomSheetDelete_Click(object sender, RoutedEventArgs e)
    {
        var t = ViewModel?.BottomSheetTrack;
        if (t == null) return;
        var result = MessageBox.Show($"Delete \"{t.Title}\"?", "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result == MessageBoxResult.Yes)
        {
            MessageBox.Show("Delete functionality coming soon.", "Delete");
        }
    }

    private void BottomSheetHide_Click(object sender, RoutedEventArgs e)
    {
    }

    private void MoreOptionTimer_Click(object sender, RoutedEventArgs e)
    {
        ViewModel?.CloseFullPlayerCommand.Execute(null);
        ViewModel?.OpenSleepTimerCommand.Execute(null);
    }

    private void SleepTimerManual_PreviewTextInput(object sender, System.Windows.Input.TextCompositionEventArgs e)
    {
        e.Handled = !e.Text.All(char.IsDigit);
    }

    private void SleepTimerManual_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
        {
            ViewModel?.SetSleepTimerCommand.Execute("manual");
            System.Windows.Input.Keyboard.ClearFocus();
            e.Handled = true;
        }
    }

    private void SleepTimerManual_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && int.TryParse(tb.Text, out int mins) && mins >= 1 && mins <= 999)
            ViewModel?.SetSleepTimerCommand.Execute("manual");
    }

    private void SleepTimerManualRow_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is Panel panel)
            panel.Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
    }

    private void SleepTimerManualRow_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is Panel panel)
            panel.Background = Brushes.Transparent;
    }

    private void SleepTimerManualRow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Clicking inside the TextBox only focuses it (apply happens on
        // Enter/LostFocus); clicking the radio button lets the button's own
        // command run. Anywhere else on the row selects Manual input and
        // focuses the numeric box.
        for (DependencyObject? current = e.OriginalSource as DependencyObject; current != null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is TextBox || current is Button) return;
            if (ReferenceEquals(current, sender)) break;
        }
        ViewModel?.SetSleepTimerCommand.Execute("manual");
        SleepTimerManualTextBox?.Focus();
        e.Handled = true;
    }

    // ---- Floating toast notifications (unified stack, sleep included) ----
    // Each toast is a transparent clipping slot wrapper around ONE solid
    // card: entrance/exit translate+fade animate the whole card as a single
    // unit, never just its inner content (which left an empty shell behind).
    // Slide-in: +48 -> 0 / opacity 0 -> 1 over 180ms CubicEase EaseOut.
    // Exit (strictly sequential): Phase 1 whole card slides/fades right
    // (+48, 150ms EaseIn, slot height untouched); Phase 2 only if a toast
    // sits above — empty slot height collapses (200ms EaseOut) so toasts
    // above glide down; the VM removes the item only from the final
    // exit Storyboard.Completed.
    private sealed class ToastPillState
    {
        public required ToastItem Item;
        public required Border Wrapper;
        public required Border Pill;
        public required TranslateTransform Transform;
        public required Border Accent;
        public required Grid Spinner;
        public required RotateTransform SpinnerRotate;
        public required Border CheckBadge;
        public required System.Windows.Shapes.Path SleepIcon;
        public required TextBlock MessageText;
        public required TextBlock ActionText;
        public required Button CancelButton;
        public PropertyChangedEventHandler? Handler;
        public bool ExitStarted;
        public bool CompleteCalled;
        public Storyboard? CollapseStoryboard;
        public DispatcherTimer? FallbackTimer;
    }

    private readonly Dictionary<ToastItem, ToastPillState> _toastPills = new();

    private static void SlideToastIn(UIElement element, TranslateTransform transform)
    {
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        element.BeginAnimation(OpacityProperty, null);
        transform.X = 48;
        element.Opacity = 0;
        var slide = new DoubleAnimation(48, 0, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(slide, 120);
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(fade, 120);
        transform.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        element.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private static System.Windows.Media.Animation.DoubleAnimation SlideToastOut(UIElement element, TranslateTransform transform, Action onCompleted)
    {
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        element.BeginAnimation(OpacityProperty, null);
        var slide = new DoubleAnimation(transform.X, 48, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        var fade = new DoubleAnimation(element.Opacity, 0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        slide.Completed += (_, _) => onCompleted();
        transform.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        element.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        return slide;
    }

    // Every toast (Sleep Timer included) is a normal ToastItem in the VM's
    // collection; pills mirror collection order (newest at index 0 = top of
    // the bottom-aligned stack, oldest calm at the bottom). Dismissal is
    // two-phase sequential: IsDismissing plays the 150ms whole-card slide-out
    // first, then (only if a toast sits above) the 200ms empty-slot height
    // collapse here, and
    // only then does the VM remove the item.
    private void Toasts_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        var added = e.NewItems?.OfType<ToastItem>().ToList();
        var removed = e.OldItems?.OfType<ToastItem>().ToList();
        bool isReset = e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset;
        int startIndex = e.NewStartingIndex;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => ProcessToastCollectionChange(added, removed, isReset, startIndex)));
            return;
        }
        ProcessToastCollectionChange(added, removed, isReset, startIndex);
    }

    private void ProcessToastCollectionChange(List<ToastItem>? added, List<ToastItem>? removed, bool isReset = false, int startIndex = -1)
    {
        if (ToastHost == null) return;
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

        var transform = new TranslateTransform { X = 48 };
        var accent = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Stretch
        };

        var spinnerRotate = new RotateTransform();
        var spinnerPath = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M7,1 A6,6 0 1 1 1,7"),
            Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B)),
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            Width = 14,
            Height = 14,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = spinnerRotate
        };
        var spinner = new Grid
        {
            Width = 14,
            Height = 14,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        spinner.Children.Add(spinnerPath);

        var checkBadge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x3B, 0x82, 0xF6)),
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new System.Windows.Shapes.Path
            {
                Data = TryFindResource("Icon.Check") as Geometry,
                Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0x2E, 0x33, 0x3E)),
                Stretch = Stretch.Uniform,
                Width = 10,
                Height = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

        var sleepIcon = new System.Windows.Shapes.Path
        {
            Data = TryFindResource("Icon.Sleep") as Geometry,
            Fill = new SolidColorBrush(Color.FromArgb(0xFF, 0xB8, 0xC0, 0xD4)),
            Stretch = Stretch.Uniform,
            Width = 16,
            Height = 16,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var messageText = new TextBlock
        {
            Foreground = new SolidColorBrush(Colors.White),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            LineHeight = 17,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 340
        };
        var actionText = new TextBlock
        {
            Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0x7C, 0xC4, 0xFF)),
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            TextDecorations = TextDecorations.Underline,
            Cursor = Cursors.Hand,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var capturedItem = item;
        actionText.MouseLeftButtonUp += (_, _) =>
        {
            ViewModel?.DismissToast(capturedItem);
            ViewModel?.OpenHiddenFilesCommand.Execute(null);
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        content.Children.Add(spinner);
        content.Children.Add(checkBadge);
        content.Children.Add(sleepIcon);
        content.Children.Add(messageText);
        content.Children.Add(actionText);

        var cancelButton = new Button
        {
            Width = 22,
            Height = 22,
            Margin = new Thickness(14, 0, 0, 0),
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            ToolTip = "Close sleep mode",
            Content = new TextBlock
            {
                Text = "×",
                Foreground = new SolidColorBrush(Color.FromArgb(0xFF, 0xB8, 0xC0, 0xD4)),
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        cancelButton.Click += (_, _) => ViewModel?.CancelSleepTimerCommand.Execute(null);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(accent);
        Grid.SetColumn(content, 1);
        grid.Children.Add(content);
        Grid.SetColumn(cancelButton, 2);
        grid.Children.Add(cancelButton);

        var pill = new Border
        {
            // Hug its own text width (no stretch to the widest toast).
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = new SolidColorBrush(Color.FromArgb(0xEB, 0x13, 0x18, 0x22)),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 0, 14, 0),
            MinHeight = 44,
            Margin = new Thickness(0),
            BorderThickness = new Thickness(1),
            BorderBrush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF), 0),
                    new GradientStop(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 1)
                }
            },
            Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Opacity = 0.45, Color = Colors.Black },
            RenderTransform = transform,
            Child = grid
        };

        // Transparent slot wrapper: Phase 2 collapses only this empty slot.
        var wrapper = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 0, 8),
            Child = pill
        };

        var state = new ToastPillState
        {
            Item = item,
            Wrapper = wrapper,
            Pill = pill,
            Transform = transform,
            Accent = accent,
            Spinner = spinner,
            SpinnerRotate = spinnerRotate,
            CheckBadge = checkBadge,
            SleepIcon = sleepIcon,
            MessageText = messageText,
            ActionText = actionText,
            CancelButton = cancelButton
        };
        state.Handler = (_, args) =>
        {
            if (args.PropertyName is nameof(ToastItem.IsDismissing))
            {
                if (item.IsDismissing)
                    BeginToastExit(state);
                else if (state.ExitStarted)
                    RestoreToastPill(state);
                return;
            }
            if (args.PropertyName is nameof(ToastItem.Message) or nameof(ToastItem.ActionText)
                or nameof(ToastItem.IsLoading) or nameof(ToastItem.HasAction) or nameof(ToastItem.IsSleepTimer))
                UpdateToastPill(state);
        };
        item.PropertyChanged += state.Handler;
        _toastPills[item] = state;
        UpdateToastPill(state);

        int insertIndex = index >= 0 ? Math.Clamp(index, 0, ToastHost.Children.Count) : ToastHost.Children.Count;
        ToastHost.Children.Insert(insertIndex, wrapper);
        SlideToastIn(pill, transform);
    }

    private void UpdateToastPill(ToastPillState state)
    {
        var item = state.Item;
        state.MessageText.Text = item.Message;
        state.Accent.Background = new SolidColorBrush(item.IsLoading
            ? Color.FromArgb(0xFF, 0xF5, 0x9E, 0x0B)
            : Color.FromArgb(0xFF, 0x3B, 0x82, 0xF6));
        state.Spinner.Visibility = item.IsLoading ? Visibility.Visible : Visibility.Collapsed;
        if (item.IsLoading)
        {
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
            {
                RepeatBehavior = RepeatBehavior.Forever
            };
            Timeline.SetDesiredFrameRate(spin, 120);
            state.SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, spin, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            state.SpinnerRotate.BeginAnimation(RotateTransform.AngleProperty, null);
        }
        state.CheckBadge.Visibility = item.HasAction ? Visibility.Visible : Visibility.Collapsed;
        state.ActionText.Text = item.ActionText;
        state.ActionText.Visibility = item.HasAction ? Visibility.Visible : Visibility.Collapsed;
        state.SleepIcon.Visibility = item.IsSleepTimer ? Visibility.Visible : Visibility.Collapsed;
        state.CancelButton.Visibility = item.IsSleepTimer ? Visibility.Visible : Visibility.Collapsed;
    }

    // Strictly sequential exit (never parallel — parallel made the toast
    // look like it shrinks/drops instead of sliding out):
    //   Phase 1: the ENTIRE solid card (pill Border) slides/fades right
    //            (+48, 150ms EaseIn) as one unit, slot Height unchanged.
    //   Phase 2: only after Phase 1 completes, and only if another toast
    //            sits above this one, the now-empty transparent slot's
    //            Height collapses (200ms EaseOut) so the toasts above glide
    //            down smoothly. Top/only toasts skip Phase 2.
    // The item leaves the collection only from the final Completed callback
    // (CompleteDismissToast, exactly-once + UI-thread dispatched).
    // NOTE: Margin is a Thickness, not a double — never animate Margin.*; it
    // is reset plainly after the collapse completes instead.
    private void BeginToastExit(ToastPillState state)
    {
        if (state.ExitStarted) return;
        state.ExitStarted = true;
        SlideToastOut(state.Pill, state.Transform, () =>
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

            var heightAnim = new DoubleAnimation(actualHeight, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Timeline.SetDesiredFrameRate(heightAnim, 120);
            Storyboard.SetTarget(heightAnim, wrapper);
            Storyboard.SetTargetProperty(heightAnim, new PropertyPath(HeightProperty));

            var storyboard = new Storyboard();
            storyboard.Children.Add(heightAnim);
            storyboard.Completed += (_, _) =>
            {
                wrapper.Margin = new Thickness(0);
                InvokeCompleteDismiss(state);
            };
            state.CollapseStoryboard = storyboard;
            storyboard.Begin(wrapper);
        }
        else
        {
            // Not measured yet (Height was Auto/NaN): nothing safe to animate.
            wrapper.Margin = new Thickness(0);
            InvokeCompleteDismiss(state);
        }
    }

    // Exactly-once, UI-thread dismissal completion. The VM additionally
    // marshals removal onto its dispatcher and tolerates an already-removed
    // item, so double-completion (storyboard + fallback) can never throw.
    private void InvokeCompleteDismiss(ToastPillState state)
    {
        if (state.CompleteCalled) return;
        state.CompleteCalled = true;
        StopExitFallback(state);
        if (Dispatcher.CheckAccess())
        {
            ViewModel?.CompleteDismissToast(state.Item);
        }
        else
        {
            var item = state.Item;
            Dispatcher.BeginInvoke(new Action(() => ViewModel?.CompleteDismissToast(item)));
        }
    }

    // Safety net only: if an element unloads mid-exit so a Storyboard never
    // completes, force the same completion instead of stranding the item.
    private void ScheduleExitFallback(ToastPillState state)
    {
        StopExitFallback(state);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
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
        try { state.CollapseStoryboard?.Stop(state.Wrapper); } catch { }
        state.CollapseStoryboard = null;
        state.Wrapper.BeginAnimation(HeightProperty, null);
        state.Wrapper.Height = double.NaN;
        state.Wrapper.MinHeight = 0;
        state.Wrapper.Margin = new Thickness(0, 0, 0, 8);
        state.Transform.BeginAnimation(TranslateTransform.XProperty, null);
        state.Pill.BeginAnimation(OpacityProperty, null);
        state.Transform.X = 0;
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

    private void ClearToastPills()
    {
        foreach (var state in _toastPills.Values.ToList())
        {
            if (state.Handler is not null) state.Item.PropertyChanged -= state.Handler;
            ToastHost?.Children.Remove(state.Wrapper);
        }
        _toastPills.Clear();
    }

    private void SleepTimerGrid_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is not System.Windows.FrameworkElement grid || !(bool)e.NewValue) return;

        // Ø¥Ø¹Ø§Ø¯Ø© ØªØ¹ÙŠÙŠÙ† Ø§Ù„Ø­Ø§Ù„Ø© Ø§Ù„Ø£ÙˆÙ„ÙŠØ©
        grid.Opacity = 0;
        var tf = grid.RenderTransform as System.Windows.Media.TranslateTransform;
        if (tf == null)
        {
            tf = new System.Windows.Media.TranslateTransform(0, 14);
            grid.RenderTransform = tf;
        }
        tf.Y = 14;

        // أنيميشن الدخول السلس المتزامن مع VSync
        var sb = new System.Windows.Media.Animation.Storyboard();

        var fadeAnim = new System.Windows.Media.Animation.DoubleAnimation(0, 1, new System.Windows.Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        System.Windows.Media.Animation.Storyboard.SetTarget(fadeAnim, grid);
        System.Windows.Media.Animation.Storyboard.SetTargetProperty(fadeAnim, new System.Windows.PropertyPath(UIElement.OpacityProperty));
        sb.Children.Add(fadeAnim);

        var slideAnim = new System.Windows.Media.Animation.DoubleAnimation(14, 0, new System.Windows.Duration(TimeSpan.FromMilliseconds(260)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        };
        System.Windows.Media.Animation.Storyboard.SetTarget(slideAnim, grid);
        System.Windows.Media.Animation.Storyboard.SetTargetProperty(slideAnim,
            new System.Windows.PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));
        sb.Children.Add(slideAnim);

        sb.Begin();
    }

    private void MoreOptionHide_Click(object sender, RoutedEventArgs e)
    {
        // Explicit clicked track first (the flyout captures it at build time);
        // BottomSheetTrack/CurrentTrack are only fallbacks.
        var track = sender as MusicTrack ?? ViewModel?.BottomSheetTrack ?? ViewModel?.CurrentTrack;
        ViewModel?.CloseFullPlayerCommand.Execute(null);
        if (track != null)
            ViewModel?.HideTrackCommand.Execute(track);
    }

    // â”€â”€â”€ Currently Playing swipe page gesture â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    private Point _swipeStart;
    private bool _swiping;
    private bool _swallowClick;

    private void PlayingPageArea_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _swiping = false;
        _swallowClick = false;
        _swipeStart = e.GetPosition(PlayingPageArea);
        ((UIElement)sender).CaptureMouse();
    }

    private void PlayingPageArea_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!((UIElement)sender).IsMouseCaptured) return;

        Point current = e.GetPosition(PlayingPageArea);
        double dx = current.X - _swipeStart.X;

        if (!_swiping && Math.Abs(dx) > 28)
        {
            _swiping = true;
            _swallowClick = true;
            ViewModel?.ApplySwipe((int)Math.Sign(dx));
        }
    }

    private void PlayingPageArea_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (((UIElement)sender).IsMouseCaptured)
            ((UIElement)sender).ReleaseMouseCapture();
        if (_swallowClick)
        {
            e.Handled = true;
            _swallowClick = false;
        }
        _swiping = false;
    }

    private DateTime _lastWheelSwipe = DateTime.MinValue;

    private void PlayingPageArea_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ViewModel?.CurrentlyPlayingPage == CurrentlyPlayingPage.Lyrics && ViewModel?.Lyrics?.Count > 0)
            return;

        if ((DateTime.Now - _lastWheelSwipe).TotalMilliseconds < 300) return;
        if (Math.Abs(e.Delta) < 25) return;

        _lastWheelSwipe = DateTime.Now;
        ViewModel?.ApplySwipe(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void DotVisualizer_Click(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel != null) ViewModel.CurrentlyPlayingPage = CurrentlyPlayingPage.Visualizer;
    }

    private void DotAlbumArt_Click(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel != null) ViewModel.CurrentlyPlayingPage = CurrentlyPlayingPage.AlbumArt;
    }

    private void DotLyrics_Click(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel != null) ViewModel.CurrentlyPlayingPage = CurrentlyPlayingPage.Lyrics;
    }

    // â”€â”€â”€ Lyrics auto-scroll + slide animation â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    private CurrentlyPlayingPage _previousPlayingPage = CurrentlyPlayingPage.AlbumArt;
    private double _wallpaperLuminance = 0.58;
    private void ThemeEditorSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        => UpdateAdaptiveSliderContrast();

    private void UpdateAdaptiveSliderContrast()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(UpdateAdaptiveSliderContrast));
            return;
        }

        if (ViewModel is null) return;
        double alpha = ViewModel.WallpaperAlphaOpacity;
        double blur = ViewModel.WallpaperBlur;
        AdaptiveSliderContrast.Apply(SeekSlider, _wallpaperLuminance, alpha, blur);
        AdaptiveSliderContrast.Apply(MiniPlayerVolumeSlider, 0.18, alpha, blur);
        AdaptiveSliderContrast.Apply(FullPlayerSeekSlider, 0.035, alpha, blur);
        AdaptiveSliderContrast.Apply(ThemeEditAlphaSlider, _wallpaperLuminance, ViewModel.ThemeEditAlpha / 255d, ViewModel.ThemeEditBlur);
        AdaptiveSliderContrast.Apply(ThemeEditBlurSlider, _wallpaperLuminance, ViewModel.ThemeEditAlpha / 255d, ViewModel.ThemeEditBlur);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => OnViewModelPropertyChanged(sender, e)));
            return;
        }

        if (e.PropertyName is nameof(MainViewModel.WallpaperAlpha) or nameof(MainViewModel.WallpaperBlur)
            or nameof(MainViewModel.ThemeEditAlpha) or nameof(MainViewModel.ThemeEditBlur)
            or nameof(MainViewModel.BackgroundImagePath) or nameof(MainViewModel.SelectedTheme))
            UpdateAdaptiveSliderContrast();

        // All toasts (Sleep Timer included) are driven exclusively by the
        // Toasts collection (see Toasts_CollectionChanged); the VM keeps
        // the sleep item's countdown text updated in place there.

        if (e.PropertyName == nameof(MainViewModel.ShowPlaylistsOverlay)
            && ViewModel?.ShowPlaylistsOverlay == true && !_playlistHeroEntered)
        {
            // Opening the popup outside an active hero flight: any morph tile
            // left visible by an interrupted flight sits at ZIndex 100 above
            // the popup (overlapping its corner). Collapse it here; during a
            // reverse flight _playlistHeroEntered is true and this is skipped.
            ResetPlaylistMorphVisual();
            AnimateModalEntrance(PlaylistsModalPanel);
        }

        if (e.PropertyName is nameof(MainViewModel.Speed) or nameof(MainViewModel.Pitch)
            or nameof(MainViewModel.SpeedButtonLabel) or nameof(MainViewModel.IsSpeedPitchModified)
            or nameof(MainViewModel.LinkSpeedPitch))
        {
            UpdateSpeedPitchTriggerLabels();
            RefreshSpeedPresetButtons();
            RefreshSpeedLinkUI();
        }
        if (e.PropertyName == nameof(MainViewModel.Volume))
        {
            double volume = ViewModel?.Volume ?? 0;
            _miniPlayerSpeakerAnimator.Update(volume);
            _fullPlayerSpeakerAnimator.Update(volume);
        }

        if (e.PropertyName == nameof(MainViewModel.CurrentLyricIndex))
            ScrollLyricsToCurrent();
        else if (e.PropertyName == nameof(MainViewModel.CurrentlyPlayingPage))
        {
            AnimateSlideToPage();
            if (ViewModel?.CurrentlyPlayingPage != CurrentlyPlayingPage.Lyrics)
                StopLyricsScroll();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsSearching))
            AnimateSearchBar();
        else if (e.PropertyName == nameof(MainViewModel.CurrentTrack))
        {
            UpdateTrackTablesPlayingTrackId(ViewModel?.CurrentPlayingTrackId ?? -1);
            Dispatcher.BeginInvoke(() =>
            {
                StartMiniTitleMarquee();
                StartFpTitleMarquee();
                if (CanAutoScrollLyrics)
                    ScrollLyricsToCurrent(immediate: true);
            });
        }
        else if (e.PropertyName == nameof(MainViewModel.IsPlaying))
            QueueRefreshRequested();
        else if (e.PropertyName == nameof(MainViewModel.ShowQueue))
        {
            bool isOpen = ViewModel?.ShowQueue ?? false;
            if (!isOpen)
            {
                CancelQueueDrag("ShowQueueFalse");
            }
            Dispatcher.BeginInvoke(() => AnimateQueueDrawerToggle(isOpen));
        }
        else if (e.PropertyName == nameof(MainViewModel.ShowFullPlayer))
        {
            if (ViewModel?.ShowFullPlayer == true)
            {
                // The MiniPlayer is covered, not collapsed, while FullPlayer is open.
                PauseMiniTitleMarquee();
                AnimateFullPlayerIn();
                if (ViewModel?.CurrentlyPlayingPage == CurrentlyPlayingPage.Lyrics)
                {
                    ViewModel?.RefreshLyricHighlight();
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                    {
                        ScrollLyricsToCurrent(immediate: true);
                    }));
                }
            }
            else
                AnimateFullPlayerOut();
        }
        else if (e.PropertyName == nameof(MainViewModel.IsInitializing))
        {
            if (ViewModel?.IsInitializing == false && LoadingOverlay != null)
            {
                TryCompleteStartupPresentation();
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsDrawerOpen))
        {
            // The rapid-click guard lives BEFORE the mutation (ToggleDrawer /
            // Esc via TryBeginSidebarToggle), so by the time the property
            // changes here the toggle is legitimate and must always animate -
            // otherwise IsDrawerOpen and the drawer/pill desync.
            AnimateDrawerToggle(ViewModel?.IsDrawerOpen ?? false);
        }
        else if (e.PropertyName is nameof(MainViewModel.ShowEqualizer) or nameof(MainViewModel.ShowSoundEffects) or nameof(MainViewModel.ShowPlaylistsOverlay))
        {
            if (ViewModel?.ShowEqualizer == true || ViewModel?.ShowSoundEffects == true || ViewModel?.ShowPlaylistsOverlay == true)
            {
                // Modal opening (WinUI parity): remember the exact underlying
                // page, then slide the pill onto the modal button. While the
                // modal is open ResolveSidebarSelectionTarget also returns
                // the modal target, so route syncs cannot revert the pill.
                // (Playlists overlay leaves CurrentView untouched, which is
                // why its pill used to stay stuck on the underlying page.)
                _underlyingSidebarRoute ??= ResolveRouteSidebarTarget();
                UpdateSidebarSelectionIndicator(animate: true,
                    targetOverride: ViewModel?.ShowEqualizer == true ? "equalizer"
                        : ViewModel?.ShowSoundEffects == true ? "sound_effects" : "playlists",
                    allowAutoScroll: true);
                if (ViewModel?.ShowEqualizer == true) AnimateModalEntrance(EqModalPanel);
                else if (ViewModel?.ShowSoundEffects == true) AnimateModalEntrance(SoundEffectsModalPanel);
                // Playlists entrance is handled above with its hero guard.
            }
            else
            {
                // Modal closed (X / backdrop / Esc all clear the Show flags):
                // slide the pill back to the exact underlying page captured
                // on open, even if the route changed underneath meanwhile.
                string? underlying = _underlyingSidebarRoute;
                _underlyingSidebarRoute = null;
                UpdateSidebarSelectionIndicator(animate: true, targetOverride: underlying, allowAutoScroll: true);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.CanNavigateBack))
        {
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentTab))
        {
            SynchronizeHeaderTabs(ViewModel!);
        }
        else if (e.PropertyName == nameof(MainViewModel.SelectedWallpaperCategory))
        {
            SynchronizeHeaderTabs(ViewModel!);
        }
        else if (e.PropertyName == nameof(MainViewModel.ArtistDetailActiveTab))
        {
            if (ViewModel != null)
                ArtistDetailTabStrip.SelectedIndex = ViewModel.ArtistDetailActiveTab == "albums" ? 1 : 0;
        }
        else if (e.PropertyName is "ArtistTrackCount" or "ArtistAlbumCount")
        {
            if (ViewModel != null)
            {
                ArtistDetailTabStrip.Tabs = ViewModel.ArtistDetailTabs;
                ArtistDetailTabStrip.SelectedIndex = ViewModel.ArtistDetailActiveTab == "albums" ? 1 : 0;
            }
        }
else if (e.PropertyName == nameof(MainViewModel.CurrentView))
    {
    if (ViewModel is { } currentViewModel)
    {
        SynchronizeHeaderTabs(currentViewModel);
        UpdateAdaptiveHeaderLayout();
    }

    if (ViewModel?.CurrentView == "songs")
        BeginTracksSurfaceProbe("library-entry", IsSongsGridView ? "grid" : "list");

    // Any page change leaves the column-handle context: the arrows and the X are a
    // live editing affordance, they must not survive a navigation to one of the
    // other track pages (folder/genre/artist detail, favourites, most play, recent...).
    ClearColumnSelection();
    ResetAllGridTransitionStates();
    // Clear hero flag when leaving artist detail so re-entry via
            // non-hero paths (e.g. Full Player -> Artist) won't trigger
            // the reverse hero animation on back.
            _navGen = NavGate.NewNavigation();
            // Nav click / route change: reveal the target once if clipped.
            UpdateSidebarSelectionIndicator(animate: true, allowAutoScroll: true);
            var cv = ViewModel?.CurrentView;
            if (cv == "album_detail")
            {
                // Never let stale local Visibility override hide reused content or
                // leave artist content rendered underneath album details.
                if (ArtistDetailView != null)
                {
                    ArtistDetailView.Opacity = 1;
                    ArtistDetailView.RenderTransform = Transform.Identity;
                }
            }
            if (cv == "artist_detail" || cv == "album_detail")
            {
                RestoreDetailTrackLists();
                QueueDetailTrackListRealization(cv == "artist_detail" ? ArtistDetailList : AlbumDetailListBox);
            }
            if (cv != "artist_detail") _artistDetailEnteredViaHero = false;
            if (cv != "album_detail") _albumDetailEnteredViaHero = false;

            var enteredView = ViewModel?.CurrentView;
            long pageEnterPrepStart = Stopwatch.GetTimestamp();
            if (!_heroTransitionPending && !_isBackTransitioning)
            {
                if (enteredView == "songs")
                    RunSongsEntryChoreography();
                else
                    RunPageZoomChoreography();
            }
            EnsureDetailPageOpacity();
            if (_pendingFullPlayerDetailEntrance && !_heroTransitionPending)
            {
                _pendingFullPlayerDetailEntrance = false;
                if (enteredView == "artist_detail")
                    PlayNonHeroDetailEntrance(ArtistDetailView, isArtist: true);
                else if (enteredView == "album_detail")
                    PlayNonHeroDetailEntrance(AlbumDetailView, isArtist: false);
            }
            MusicPlayer.Diagnostics.NavigationProbe.ScheduleLayoutAndCompletion(Dispatcher);
            if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
                LogHelper.LogInfo($"PAGE-ENTER-PREP ms={(Stopwatch.GetTimestamp() - pageEnterPrepStart) * 1000.0 / Stopwatch.Frequency:0.00} view={enteredView}");
            if (!_heroTransitionPending)
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
                {
                    DumpNavState($"arrived-{ViewModel?.CurrentView}");
                    var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
                    t.Tick += (_, _) => { t.Stop(); DumpNavState("settled-p800"); };
                    t.Start();
                }));
            }
        }
        else if (e.PropertyName == "DisplayedTracks")
        {
            if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
            {
                var ctrl = FindTracksItemsControl(IsSongsGridView ? "grid" : "list");
                int gen = ctrl != null ? CountGeneratedContainers(ctrl) : 0;
                int pnl = ctrl != null ? GetItemsPanelChildCount(ctrl) : 0;
                string status = ctrl?.ItemContainerGenerator.Status.ToString() ?? "none";
                int hash = ctrl?.ItemsSource?.GetHashCode() ?? 0;
                LogHelper.LogInfo($"[DISPLAYED-TRACKS-INVESTIGATION] itemsSourceHash={hash} genContainers={gen} panelChildren={pnl} generatorStatus={status} isGrid={IsSongsGridView}");
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.ShowSortMenu))
            AnimateOverlay(SortMenuOverlay, SortMenuPanel, ViewModel?.ShowSortMenu ?? false);
        else if (e.PropertyName == nameof(MainViewModel.ShowTrackInfo))
            AnimateOverlay(TrackInfoOverlay, TrackInfoPanel, ViewModel?.ShowTrackInfo ?? false);
        else if (e.PropertyName == nameof(MainViewModel.ShowNewPlaylistOverlay))
        {
            AnimateOverlay(NewPlaylistOverlay, NewPlaylistPanel, ViewModel?.ShowNewPlaylistOverlay ?? false);
            if (!(ViewModel?.ShowNewPlaylistOverlay ?? false) && _returnToAddToPlaylistAfterCreate)
            {
                _returnToAddToPlaylistAfterCreate = false;
                RestoreAddToPlaylistAfterCreate();
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.ShowRenamePlaylistOverlay))
            AnimateOverlay(RenamePlaylistOverlay, RenamePlaylistPanel, ViewModel?.ShowRenamePlaylistOverlay ?? false);
    }

    private static readonly System.Windows.Media.BitmapCache _fpBitmapCache = new();
    private static readonly System.Windows.Media.BitmapCache _fpTransitionCache = new() { RenderAtScale = 1.0, SnapsToDevicePixels = true };
    private bool _fullPlayerTransitionInProgress;
    private long _fullPlayerTransitionVersion;
    private long _pageTransitionVersion;
    private int _sidebarAnimGeneration;
    private bool _sidebarAnimInProgress;
    internal bool IsSidebarAnimationInProgress => _sidebarAnimInProgress;

    private void EnableTransitionBitmapCaching()
    {
        if (BackgroundImage != null) BackgroundImage.CacheMode = _fpTransitionCache;
        if (BackgroundGradientOverlay != null) BackgroundGradientOverlay.CacheMode = _fpTransitionCache;
        if (HeaderGlassLayer != null) HeaderGlassLayer.CacheMode = _fpTransitionCache;
        if (SidebarBorder != null) SidebarBorder.CacheMode = _fpTransitionCache;
        if (ContentGrid != null && ContentGrid.Visibility == Visibility.Visible) ContentGrid.CacheMode = _fpTransitionCache;
        if (MiniPlayerBorder != null) MiniPlayerBorder.CacheMode = _fpTransitionCache;
        if (FullPlayerGrid != null) FullPlayerGrid.CacheMode = _fpBitmapCache;
    }

    private void DisableTransitionBitmapCaching()
    {
        if (BackgroundImage != null) BackgroundImage.CacheMode = null;
        if (BackgroundGradientOverlay != null) BackgroundGradientOverlay.CacheMode = null;
        if (HeaderGlassLayer != null) HeaderGlassLayer.CacheMode = null;
        if (SidebarBorder != null) SidebarBorder.CacheMode = null;
        if (ContentGrid != null) ContentGrid.CacheMode = null;
        if (MiniPlayerBorder != null) MiniPlayerBorder.CacheMode = null;
        if (FullPlayerGrid != null) FullPlayerGrid.CacheMode = null;
    }

    private AudioVisualizerControl? GetFpVisualizer() =>
        VisualizerPageGrid == null ? null : FindVisualizerControl(VisualizerPageGrid);

    private void AnimateFullPlayerIn()
    {
        if (FullPlayerGrid == null) return;
        StopFpTitleMarquee();
        _fullPlayerTransitionInProgress = true;
        var height = Math.Max(FullPlayerGrid.ActualHeight, 480);
        if (height <= 0) height = 480;

        if (FullPlayerGrid.RenderTransform is not TranslateTransform tt)
        {
            tt = new TranslateTransform(0, height);
            FullPlayerGrid.RenderTransform = tt;
        }
        var transitionVersion = ++_fullPlayerTransitionVersion;
        var currentY = (FullPlayerGrid.RenderTransform is TranslateTransform currentTt) ? currentTt.Y : height;
        var startY = (FullPlayerGrid.Visibility == Visibility.Visible && currentY > 0 && currentY <= height) ? currentY : height;
        tt.BeginAnimation(TranslateTransform.YProperty, null);
        tt.Y = startY;
        FullPlayerGrid.BeginAnimation(OpacityProperty, null);
        FullPlayerGrid.Opacity = 1;

        // Ensure occluded layers are visible and cached into GPU textures during slide
        ShowOccludedBackgroundLayers();
        EnableTransitionBitmapCaching();

        FullPlayerGrid.Visibility = Visibility.Visible;
        FullPlayerGrid.IsHitTestVisible = false;

        var dur = TimeSpan.FromMilliseconds(300);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        ResetTopBarTransitionState();

        if (transitionVersion != _fullPlayerTransitionVersion) return;

        var slide = new DoubleAnimation(startY, 0, dur) { EasingFunction = ease };

        slide.Completed += (_, _) =>
        {
            if (transitionVersion != _fullPlayerTransitionVersion) return;
            tt.BeginAnimation(TranslateTransform.YProperty, null);
            tt.Y = 0;
            DisableTransitionBitmapCaching();
            FullPlayerGrid.IsHitTestVisible = true;
            _fullPlayerTransitionInProgress = false;
            StartFpTitleMarquee();
            HideOccludedBackgroundLayers();
        };
        tt.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
    }

    // Clears any leftover TopBar transition state (e.g. an interrupted FullPlayer toggle)
    // without touching Visibility — DataTriggers based on CurrentView own Visibility.
    // The FullPlayer slide covers/uncovers the bar naturally, so no fade belongs here.
    private void ResetTopBarTransitionState()
    {
        if (HeaderGlassLayer != null && HeaderGlassLayer.Visibility == Visibility.Visible)
        {
            HeaderGlassLayer.BeginAnimation(OpacityProperty, null);
            HeaderGlassLayer.Opacity = 1;
            if (HeaderGlassLayer.RenderTransform is TranslateTransform headerTt)
            {
                headerTt.BeginAnimation(TranslateTransform.YProperty, null);
                headerTt.Y = 0;
            }
        }

        if (TopBarControls != null && TopBarControls.Visibility == Visibility.Visible)
        {
            TopBarControls.BeginAnimation(OpacityProperty, null);
            TopBarControls.Opacity = 1;
            if (TopBarControls.RenderTransform is TranslateTransform controlsTt)
            {
                controlsTt.BeginAnimation(TranslateTransform.YProperty, null);
                controlsTt.Y = 0;
            }
        }
    }

    private void AnimateFullPlayerOut()
    {
        if (FullPlayerGrid == null)
        {
            RunPendingNavigation();
            return;
        }
        StopLyricsScroll();
        StopFpTitleMarquee();
        _fullPlayerTransitionInProgress = true;
        FullPlayerGrid.IsHitTestVisible = false;

        bool slide = !_closeFullPlayerFadeOnly;
        _closeFullPlayerFadeOnly = false;
        var transitionVersion = ++_fullPlayerTransitionVersion;
        var currentOpacity = FullPlayerGrid.Opacity;
        var currentY = FullPlayerGrid.RenderTransform is TranslateTransform currentTransform
            ? currentTransform.Y
            : 0;

        FullPlayerGrid.BeginAnimation(OpacityProperty, null);
        FullPlayerGrid.Opacity = 1;
        if (FullPlayerGrid.RenderTransform is TranslateTransform tt0)
        {
            tt0.BeginAnimation(TranslateTransform.YProperty, null);
            tt0.Y = currentY;
        }

        if (FullPlayerGrid.Visibility != Visibility.Visible)
        {
            _fullPlayerTransitionInProgress = false;
            FullPlayerGrid.Visibility = Visibility.Collapsed;
            DisableTransitionBitmapCaching();
            ShowOccludedBackgroundLayers();
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(StartMiniTitleMarquee));
            RunPendingNavigation();
            return;
        }

        ShowOccludedBackgroundLayers();
        EnableTransitionBitmapCaching();

        var dur = TimeSpan.FromMilliseconds(slide ? 300 : 220);
        var ease = new CubicEase { EasingMode = slide ? EasingMode.EaseOut : EasingMode.EaseInOut };

        ResetTopBarTransitionState();

        var height = Math.Max(FullPlayerGrid.ActualHeight, 480);
        if (height <= 0) height = 480;

        var completion = new EventHandler((_, _) =>
        {
            if (transitionVersion != _fullPlayerTransitionVersion) return;
            _fullPlayerTransitionInProgress = false;
            DisableTransitionBitmapCaching();
            ShowOccludedBackgroundLayers();
            FullPlayerGrid.BeginAnimation(OpacityProperty, null);
            FullPlayerGrid.Visibility = Visibility.Collapsed;
            // Now that the grid is Collapsed, reset pages to default state.
            SynchronizeFullPlayerPage(ViewModel?.CurrentlyPlayingPage ?? CurrentlyPlayingPage.AlbumArt);
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Background,
                new Action(StartMiniTitleMarquee));
            FullPlayerGrid.Opacity = 1;
            if (FullPlayerGrid.RenderTransform is TranslateTransform transform)
            {
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.Y = 0;
            }
            RunPendingNavigation();
        });

        if (slide)
        {
            if (FullPlayerGrid.RenderTransform is not TranslateTransform tt)
            {
                tt = new TranslateTransform(0, 0);
                FullPlayerGrid.RenderTransform = tt;
            }
            var slideAnimation = new DoubleAnimation(currentY, height, dur) { EasingFunction = ease };
            slideAnimation.Completed += completion;
            tt.BeginAnimation(TranslateTransform.YProperty, slideAnimation, HandoffBehavior.SnapshotAndReplace);
        }
        else
        {
            var fade = new DoubleAnimation(currentOpacity, 0, dur) { EasingFunction = ease };
            fade.Completed += completion;
            FullPlayerGrid.BeginAnimation(OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
        }
    }

    // ── Background Occlusion Helpers ──
    // When FullPlayer is fully open (Y=0, covering 100% of the window), the background
    // layers (Wallpaper, TopBar, Sidebar, ContentGrid, MiniPlayer) are hidden so that
    // GPU fill-rate on low-spec Intel HD Graphics 4400 is not wasted rendering occluded
    // content during FullPlayer page switches (AlbumArt <-> Lyrics <-> Visualizer).
    // Before FullPlayer begins sliding down to exit (or entering), the layers are made
    // visible and cached into GPU textures for a 60 FPS fluid transition.
    private void HideOccludedBackgroundLayers()
    {
        if (BackgroundImage != null) BackgroundImage.Visibility = Visibility.Hidden;
        if (BackgroundGradientOverlay != null) BackgroundGradientOverlay.Visibility = Visibility.Hidden;
        if (ContentGrid != null) ContentGrid.Visibility = Visibility.Hidden;
        if (HeaderGlassLayer != null) HeaderGlassLayer.Visibility = Visibility.Hidden;
        if (TopBarControls != null) TopBarControls.Visibility = Visibility.Hidden;
        if (SidebarDrawerHost != null) SidebarDrawerHost.Visibility = Visibility.Hidden;
        if (MiniPlayerBorder != null) MiniPlayerBorder.Visibility = Visibility.Hidden;
    }

    private void ShowOccludedBackgroundLayers()
    {
        if (BackgroundImage != null) BackgroundImage.Visibility = Visibility.Visible;
        if (BackgroundGradientOverlay != null) BackgroundGradientOverlay.Visibility = Visibility.Visible;
        if (ContentGrid != null) ContentGrid.Visibility = Visibility.Visible;
        HeaderGlassLayer?.ClearValue(VisibilityProperty);
        TopBarControls?.ClearValue(VisibilityProperty);
        SidebarDrawerHost?.ClearValue(VisibilityProperty);
        MiniPlayerBorder?.ClearValue(VisibilityProperty);
        if (RootBorder != null && RootBorder.Background != System.Windows.Media.Brushes.Transparent)
            RootBorder.Background = System.Windows.Media.Brushes.Transparent;
    }

    private void RunFullPlayerTransitionProbe()
    {
        // Self-measured frame-pacing probe for Mini â‡„ Full Player. Records the real
        // per-frame interval (with absolute timestamps), slices the capture into
        // BEFORE/DURING/AFTER windows of the actual transition and reports avg/p95/
        // worst frame + counts of missed (16.67ms) and janky (>33.33ms) frames, plus
        // GC activity for the whole transition. Test A/B/C: idle (no extra env),
        // CPU-contended (MUSICPLAYER_PERFTEST_CPU=1 hogs a core with a busy loop).
        try
        {
            const int MAXFRAMES = 2400;
            var times = new long[MAXFRAMES];
            int count = 0;
            long lastTick = 0;
            int phase = 0;
            long t0 = 0;

            bool cpuHog = Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_CPU") == "1";
            var cpuCancel = new System.Threading.CancellationTokenSource();
            System.Threading.Tasks.Task? hog = null;
            if (cpuHog)
                hog = System.Threading.Tasks.Task.Run(() =>
                {
                    System.Threading.SpinWait sw;
                    while (!cpuCancel.IsCancellationRequested) { sw = new System.Threading.SpinWait(); sw.SpinOnce(); }
                });

            EventHandler? sampler = null;
            sampler = (_, _) =>
            {
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (lastTick > 0 && count < MAXFRAMES) times[count++] = now;
                lastTick = now;
            };

            void SliceAndLog(string tag, long startTicks, long endTicks, long phaseT0) // ticks, 64-bit
            {
                // Frames whose END timestamp lies within [start,end) are attributed to
                // that window; dtNs converted to ms per frame.
                var dts = new System.Collections.Generic.List<double>(512);
                long freq = System.Diagnostics.Stopwatch.Frequency;
                for (int i = 0; i < count - 1; i++)
                {
                    if (times[i + 1] >= startTicks && times[i] < endTicks)
                    {
                        double ms = (times[i + 1] - times[i]) / (double)freq * 1000.0;
                        if (ms > 0 && ms < 5000) dts.Add(ms);
                    }
                }
                if (dts.Count < 1) { LogHelper.LogInfo($"PERF-FP {tag}: no frames"); return; }
                dts.Sort();
                int n = dts.Count;
                double sum = 0, worst = 0;
                int gt16 = 0, gt33 = 0;
                foreach (var d in dts)
                {
                    sum += d;
                    if (d > worst) worst = d;
                    if (d > 16.67) gt16++;
                    if (d > 33.33) gt33++;
                }
                double avg = sum / n;
                double p95 = dts[Math.Min(n - 1, (int)Math.Ceiling(0.95 * n) - 1)];
                double prepMs = (phaseT0 == 0) ? 0.0 : (times[0] - phaseT0) / (double)freq * 1000.0;
                LogHelper.LogInfo($"PERF-FP {tag}: frames={n} prepMs={prepMs:0.0} avgMs={avg:0.00} p95Ms={p95:0.00} worstMs={worst:0.00} gt16_67ms={gt16} gt33_33ms={gt33} avgFps={1000.0 / avg:0.0}");
            }

            void LogTransition(bool entry)
            {
                long freq = System.Diagnostics.Stopwatch.Frequency;
                double msTick = 1000.0 / freq;
                long wPreS = t0 + (long)(60.0 / msTick + 0.5);            // 0-60ms: prep
                long wAnimE = t0 + (long)((entry ? 460.0 : 360.0) / msTick + 0.5); // animation window
                long wEnd = t0 + (long)(1000.0 / msTick + 0.5);
                SliceAndLog($"{t0} {(entry ? "ENTRY" : "EXIT")} prep(before-anim)", t0, wPreS, t0);
                SliceAndLog($"{t0} {(entry ? "ENTRY" : "EXIT")} animation(during)", wPreS, wAnimE, 0);
                SliceAndLog($"{t0} {(entry ? "ENTRY" : "EXIT")} settle(after-anim)", wAnimE, wEnd, 0);
                SliceAndLog($"{t0} {(entry ? "ENTRY" : "EXIT")} overall(user-perceived)", t0, wEnd, t0);
                // GC snapshot taken right after the transition window
                long mem0 = 0; int g0 = 0, g1 = 0, g2 = 0;
                try
                {
                    mem0 = System.GC.GetTotalMemory(false);
                    g0 = System.GC.CollectionCount(0); g1 = System.GC.CollectionCount(1); g2 = System.GC.CollectionCount(2);
                }
                catch { }
                LogHelper.LogInfo($"PERF-FP {(entry ? "ENTRY" : "EXIT")} gc: memAfter={mem0 / 1024.0 / 1024.0:0.0}MB gen0={g0} gen1={g1} gen2={g2} cpuHog={cpuHog}");
            }

            System.Windows.Media.CompositionTarget.Rendering += sampler;

            // Same 1s windows around each toggle as before, now sliced inside/after.
            var sched = new System.Windows.Threading.DispatcherTimer { Interval = System.TimeSpan.FromMilliseconds(100) };
            sched.Tick += (_, _) =>
            {
                switch (phase)
                {
                    case 0:
                        phase = 1;
                        t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        LogHelper.LogInfo("PERF-FP opening");
                        if (ViewModel != null) ViewModel.ShowFullPlayer = true;
                        break;
                    case 1:
                        if ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) / (double)System.Diagnostics.Stopwatch.Frequency * 1000.0 >= 1000.0)
                        {
                            LogTransition(true);
                            phase = 2;
                            t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                            LogHelper.LogInfo("PERF-FP closing");
                            if (ViewModel != null) ViewModel.ShowFullPlayer = false;
                        }
                        break;
                    case 2:
                        if ((System.Diagnostics.Stopwatch.GetTimestamp() - t0) / (double)System.Diagnostics.Stopwatch.Frequency * 1000.0 >= 1000.0)
                        {
                            LogTransition(false);
                            phase = 3;
                            sched.Stop();
                            System.Windows.Media.CompositionTarget.Rendering -= sampler;
                            if (hog != null) { cpuCancel.Cancel(); try { hog.Wait(); } catch { } }
                            LogHelper.LogInfo("PERF-FP probe finished");
                        }
                        break;
                }
            };
            sched.Start();
        }
        catch (System.Exception ex)
        {
            LogHelper.LogInfo($"PERF-FP probe failed: {ex.Message}");
        }
    }

    private Task WaitForDispatcherIdleAsync()
    {
        var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, () => tcs.TrySetResult(true));
        return tcs.Task;
    }

    private async System.Threading.Tasks.Task RunNavigationScenarioCampaignAsync()
    {
        LogHelper.LogInfo("[NAV-CAMPAIGN] Starting automated navigation campaign...");
        await System.Threading.Tasks.Task.Delay(3000);

        const int iterations = 5;

        // Scenario 1: Home -> Favorites -> Back
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 1: Home -> Favorites -> Back");
        for (int i = 0; i < iterations; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "favorites", "Enter");
            ViewModel?.NavigateCommand.Execute("favorites");
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("favorites", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);
        }

        // Scenario 2: Home -> Recent Play -> Back
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 2: Home -> Recent Play -> Back");
        for (int i = 0; i < iterations; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "recent", "Enter");
            ViewModel?.NavigateCommand.Execute("recent");
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("recent", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);
        }

        // Scenario 3: Home -> Recent Add -> Back
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 3: Home -> Recent Add -> Back");
        for (int i = 0; i < iterations; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "recent_add", "Enter");
            ViewModel?.NavigateCommand.Execute("recent_add");
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("recent_add", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);
        }

        // Scenario 4: Home -> Most Played -> Back
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 4: Home -> Most Played -> Back");
        for (int i = 0; i < iterations; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "most_played", "Enter");
            ViewModel?.NavigateCommand.Execute("most_played");
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("most_played", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);
        }

        // Scenario 5: Home -> Folders -> Back
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 5: Home -> Folders -> Back");
        for (int i = 0; i < iterations; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "folders", "Enter");
            ViewModel?.NavigateCommand.Execute("folders");
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("folders", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);
        }

        // Scenario 6: Folders -> Folder Detail -> Back
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 6: Folders -> Folder Detail -> Back");
        ViewModel?.NavigateCommand.Execute("folders");
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(600);

        string folderPath = ViewModel?.Folders.FirstOrDefault()?.Path ?? (ViewModel?.Tracks.FirstOrDefault()?.FolderPath ?? "C:\\");
        for (int i = 0; i < iterations; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("folders", "folder_detail", "Enter");
            ViewModel?.NavigateToFolder(folderPath);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("folder_detail", "folders", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(500);
        }

        // Return to home
        ViewModel?.NavigateCommand.Execute("home");
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(500);

        // Scenario 7: Rapid repeated navigation across pages
        LogHelper.LogInfo("[NAV-CAMPAIGN] Scenario 7: Rapid repeated navigation across pages");
        string[] rapidViews = { "favorites", "recent", "recent_add", "most_played", "folders", "home" };
        for (int round = 0; round < 3; round++)
        {
            foreach (var target in rapidViews)
            {
                MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation(ViewModel?.CurrentView ?? "home", target, "Enter");
                ViewModel?.NavigateCommand.Execute(target);
                await System.Threading.Tasks.Task.Delay(60);
            }
        }
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(1000);

        LogHelper.LogInfo("[NAV-CAMPAIGN] complete");
        LogHelper.Flush();
        await Dispatcher.InvokeAsync(() => Application.Current.Shutdown());
    }

    private async System.Threading.Tasks.Task RunAllSongsCampaignAsync()
    {
        LogHelper.LogInfo("[ALLSONGS-CAMPAIGN] Starting automated All Songs campaign...");
        var initDeadline = DateTime.UtcNow.AddSeconds(25);
        while ((ViewModel?.IsInitializing == true || (ViewModel?.Tracks.Count ?? 0) == 0) && DateTime.UtcNow < initDeadline)
        {
            await System.Threading.Tasks.Task.Delay(200);
        }
        await System.Threading.Tasks.Task.Delay(1000);

        string winSizeStr = Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_WINDOW_SIZE") ?? "medium";
        if (winSizeStr.Equals("small", StringComparison.OrdinalIgnoreCase))
        {
            WindowState = WindowState.Normal;
            Width = 1116;
            Height = 650;
        }
        else if (winSizeStr.Equals("maximized", StringComparison.OrdinalIgnoreCase))
        {
            WindowState = WindowState.Maximized;
        }
        else
        {
            WindowState = WindowState.Normal;
            Width = 1280;
            Height = 720;
        }

        string mode = Environment.GetEnvironmentVariable("MUSICPLAYER_PERFTEST_ALLSONGS_MODE") ?? "list";
        IsSongsGridView = mode.Equals("grid", StringComparison.OrdinalIgnoreCase);

        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(1000);

        var dpi = VisualTreeHelper.GetDpi(this);
        LogHelper.LogInfo($"[ALLSONGS-SETUP] windowMode={winSizeStr} actualSize={ActualWidth:0.0}x{ActualHeight:0.0} state={WindowState} clientRect={RootBorder.ActualWidth:0.0}x{RootBorder.ActualHeight:0.0} dpi={dpi.DpiScaleX:0.00} viewMode={mode}");

        // Scenario 1: Cold Entry (Home -> Songs)
        LogHelper.LogInfo($"[ALLSONGS-CAMPAIGN] Scenario 1: Cold Entry -> songs ({mode})");
        MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "songs", "Enter");
        ViewModel?.NavigateCommand.Execute("songs");
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(1200);

        var itemsCtrl = FindTracksItemsControl(mode);
        int genCount = itemsCtrl != null ? CountGeneratedContainers(itemsCtrl) : 0;
        int pnlCount = itemsCtrl != null ? GetItemsPanelChildCount(itemsCtrl) : 0;
        double vpW = (itemsCtrl as ListBox)?.ActualWidth ?? SongsGridScroller.ViewportWidth;
        double vpH = (itemsCtrl as ListBox)?.ActualHeight ?? SongsGridScroller.ViewportHeight;
        LogHelper.LogInfo($"[ALLSONGS-SNAPSHOT] phase=cold mode={mode} source={itemsCtrl?.Items.Count ?? 0} generated={genCount} panelChildren={pnlCount} vpWidth={vpW:0.0} vpHeight={vpH:0.0}");

        // Return to home
        MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("songs", "home", "Back");
        ViewModel?.GoBackCommand.Execute(null);
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(600);

        // Scenario 2: Warm Entry (5 iterations)
        LogHelper.LogInfo($"[ALLSONGS-CAMPAIGN] Scenario 2: Warm Entry -> songs ({mode})");
        for (int i = 0; i < 5; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "songs", "Enter");
            ViewModel?.NavigateCommand.Execute("songs");
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(600);

            var ctrl = FindTracksItemsControl(mode);
            int gen = ctrl != null ? CountGeneratedContainers(ctrl) : 0;
            int pnl = ctrl != null ? GetItemsPanelChildCount(ctrl) : 0;
            LogHelper.LogInfo($"[ALLSONGS-SNAPSHOT] phase=warm iter={i + 1} mode={mode} generated={gen} panelChildren={pnl}");

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("songs", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await WaitForDispatcherIdleAsync();
            await System.Threading.Tasks.Task.Delay(600);
        }

        // Scenario 3: Rapid Switch (5 transitions)
        LogHelper.LogInfo($"[ALLSONGS-CAMPAIGN] Scenario 3: Rapid Switch (5 transitions) ({mode})");
        for (int i = 0; i < 5; i++)
        {
            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", "songs", "Enter");
            ViewModel?.NavigateCommand.Execute("songs");
            await System.Threading.Tasks.Task.Delay(80);

            MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("songs", "home", "Back");
            ViewModel?.GoBackCommand.Execute(null);
            await System.Threading.Tasks.Task.Delay(80);
        }
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(1000);

        LogHelper.LogInfo("[ALLSONGS-CAMPAIGN] complete");
        LogHelper.Flush();
        await Dispatcher.InvokeAsync(() => Application.Current.Shutdown());
    }

    private async System.Threading.Tasks.Task RunScrollDiagCampaignAsync()
    {
        var deadline = DateTime.UtcNow.AddSeconds(25);
        while ((ViewModel?.IsInitializing == true || (ViewModel?.Tracks.Count ?? 0) == 0) && DateTime.UtcNow < deadline)
        {
            await System.Threading.Tasks.Task.Delay(200);
        }
        await System.Threading.Tasks.Task.Delay(1000);

        WindowState = WindowState.Maximized;
        if (Environment.GetEnvironmentVariable("MUSICPLAYER_DIAG_NOBG") == "1" && WallpaperBackdropGrid != null)
            WallpaperBackdropGrid.Visibility = Visibility.Collapsed;
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(800);

        var mode = MusicPlayer.Diagnostics.ScrollDiagHarness.Mode;
        if (mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.C ||
            mode == MusicPlayer.Diagnostics.ScrollDiagHarness.DiagMode.D)
        {
            ViewModel?.ArtistImageCache.Clear();
            AlbumArtLoader.Instance?.ClearMemoryCachesForDiag();
        }

        // 1. Tracks Grid
        IsSongsGridView = true;
        ViewModel?.NavigateCommand.Execute("songs");
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(800);

        var tracksGridCtrl = FindTracksItemsControl("grid");
        await RunScrollBurstDiagAsync("tracks_grid", SongsGridScroller, () => tracksGridCtrl != null ? GetItemsPanelChildCount(tracksGridCtrl) : 0);

        // 1b. Tracks List
        IsSongsGridView = false;
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(600);
        var tracksListScroller = FindVisualChild<ScrollViewer>(AllSongsListBox);
        await RunScrollBurstDiagAsync("tracks_list", tracksListScroller, () => AllSongsListBox != null ? GetItemsPanelChildCount(AllSongsListBox.InnerListBox) : 0);

        // 2. Artists Tab
        SwitchTab("artists");
        await WaitForDispatcherIdleAsync();
        await System.Threading.Tasks.Task.Delay(800);

        var artistsCtrl = ArtistsSearchScroll?.Content as ItemsControl ?? FindVisualChild<ItemsControl>(TabContent_Artists);
        await RunScrollBurstDiagAsync("artists", ArtistsSearchScroll, () => artistsCtrl != null ? GetItemsPanelChildCount(artistsCtrl) : 0);
        if (artistsCtrl != null)
        {
            var panel = FindVisualChild<VirtualizingBalancedPanel>(artistsCtrl);
            if (panel != null)
            {
                int nonZero = 0, visible = 0;
                for (int i = 0; i < panel.Children.Count; i++)
                {
                    if (panel.Children[i] is FrameworkElement fe)
                    {
                        if (fe.RenderSize.Width > 0 && fe.RenderSize.Height > 0) nonZero++;
                        if (fe.IsVisible) visible++;
                    }
                }
                LogHelper.LogInfo($"[DIAG-PANEL-STATE] tab=artists children={panel.Children.Count} nonZero={nonZero} visible={visible} offset={ArtistsSearchScroll?.VerticalOffset:0.0} extent={ArtistsSearchScroll?.ExtentHeight:0.0} vp={ArtistsSearchScroll?.ViewportHeight:0.0}");
            }
        }

        LogHelper.Flush();
        await Dispatcher.InvokeAsync(() => Application.Current.Shutdown());
    }

    private async System.Threading.Tasks.Task RunScrollBurstDiagAsync(string tabName, ScrollViewer? scroller, Func<int> realizedCounter)
    {
        if (scroller == null) return;
        MusicPlayer.Diagnostics.ScrollDiagHarness.BeginWindow(Dispatcher, realizedCounter);

        // 3.0s smooth wheel scroll burst: 90 ticks down (~1.5s) + 90 ticks up (~1.5s)
        for (int i = 0; i < 180; i++)
        {
            int delta = i < 90 ? -120 : 120;
            var args = new System.Windows.Input.MouseWheelEventArgs(System.Windows.Input.Mouse.PrimaryDevice, Environment.TickCount, delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = scroller
            };
            scroller.RaiseEvent(args);
            await System.Threading.Tasks.Task.Delay(16);
        }

        await System.Threading.Tasks.Task.Delay(250);
        MusicPlayer.Diagnostics.ScrollDiagHarness.EndWindow(tabName);
    }

    private void RunPendingNavigation()
    {
        var nav = _pendingNavAction;
        _pendingNavAction = null;
        nav?.Invoke();
        LogHelper.LogInfo($"RunPendingNavigation: executed={(nav != null)}");
    }

    private void AnimateOverlay(FrameworkElement overlay, FrameworkElement panel, bool show)
    {
        if (overlay == null || panel == null) return;
        var dur = TimeSpan.FromMilliseconds(240);
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        var backdrop = (overlay as Panel)?.Children.OfType<Border>().FirstOrDefault(b => b != panel);

        panel.CacheMode = null;

        if (panel.RenderTransform is TranslateTransform tr)
        {
            double panelH = panel.ActualHeight > 50 ? panel.ActualHeight : 300;
            if (show)
            {
                double currentY = (tr.Y > 0 && tr.Y <= panelH) ? tr.Y : panelH;
                tr.Y = currentY;
                overlay.Opacity = 1;
                overlay.Visibility = Visibility.Visible;

                if (backdrop != null)
                {
                    backdrop.BeginAnimation(OpacityProperty, null);
                    backdrop.Opacity = 1;
                }

                // Card animation: GPU-only translation and opacity on the 440px card (identical to LyricsSettings)
                panel.BeginAnimation(OpacityProperty, null);
                panel.Opacity = 0;
                var panelFade = new DoubleAnimation(0, 1, dur) { EasingFunction = easeOut };
                var slide = new DoubleAnimation(currentY, 0, dur) { EasingFunction = easeOut };
                tr.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
                panel.BeginAnimation(OpacityProperty, panelFade, HandoffBehavior.SnapshotAndReplace);
            }
            else
            {
                if (overlay.Visibility != Visibility.Visible) return;
                double currentY = (tr.Y >= 0 && tr.Y < panelH) ? tr.Y : 0;
                var slide = new DoubleAnimation(currentY, panelH, dur) { EasingFunction = easeIn };
                var panelFade = new DoubleAnimation(panel.Opacity, 0, dur) { EasingFunction = easeIn };
                slide.Completed += (_, _) =>
                {
                    overlay.Visibility = Visibility.Collapsed;
                    tr.BeginAnimation(TranslateTransform.YProperty, null);
                    tr.Y = panelH;
                    panel.BeginAnimation(OpacityProperty, null);
                    panel.Opacity = 1;
                    if (backdrop != null)
                    {
                        backdrop.BeginAnimation(OpacityProperty, null);
                        backdrop.Opacity = 1;
                    }
                };
                tr.BeginAnimation(TranslateTransform.YProperty, slide, HandoffBehavior.SnapshotAndReplace);
                panel.BeginAnimation(OpacityProperty, panelFade, HandoffBehavior.SnapshotAndReplace);
            }
        }
        else
        {
            if (show)
            {
                if (panel.RenderTransform is ScaleTransform sc)
                {
                    sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                    sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                    sc.ScaleX = 0.92;
                    sc.ScaleY = 0.92;
                    var zx = new DoubleAnimation(0.92, 1, dur) { EasingFunction = easeOut };
                    var zy = new DoubleAnimation(0.92, 1, dur) { EasingFunction = easeOut };
                    sc.BeginAnimation(ScaleTransform.ScaleXProperty, zx);
                    sc.BeginAnimation(ScaleTransform.ScaleYProperty, zy);
                }
                overlay.Opacity = 1;
                overlay.Visibility = Visibility.Visible;
                if (backdrop != null)
                {
                    backdrop.BeginAnimation(OpacityProperty, null);
                    backdrop.Opacity = 1;
                }
                panel.BeginAnimation(OpacityProperty, null);
                panel.Opacity = 0;
                var panelFade = new DoubleAnimation(0, 1, dur) { EasingFunction = easeOut };
                panel.BeginAnimation(OpacityProperty, panelFade);
            }
            else
            {
                if (overlay.Visibility != Visibility.Visible) return;
                var fadeOut = new DoubleAnimation(panel.Opacity, 0, dur) { EasingFunction = easeIn };
                if (panel.RenderTransform is ScaleTransform sc2)
                {
                    var zx = new DoubleAnimation(sc2.ScaleX, 0.92, dur) { EasingFunction = easeIn };
                    var zy = new DoubleAnimation(sc2.ScaleY, 0.92, dur) { EasingFunction = easeIn };
                    sc2.BeginAnimation(ScaleTransform.ScaleXProperty, zx);
                    sc2.BeginAnimation(ScaleTransform.ScaleYProperty, zy);
                }
                fadeOut.Completed += (_, _) =>
                {
                    overlay.Visibility = Visibility.Collapsed;
                    panel.BeginAnimation(OpacityProperty, null);
                    panel.Opacity = 1;
                    if (backdrop != null)
                    {
                        backdrop.BeginAnimation(OpacityProperty, null);
                        backdrop.Opacity = 1;
                    }
                };
                panel.BeginAnimation(OpacityProperty, fadeOut);
            }
        }
    }

    private void DumpNavState(string tag)
    {
        try
        {
            string yy = "n/a";
            var tt0 = FullPlayerGrid?.RenderTransform as TranslateTransform;
            if (tt0 != null) yy = tt0.Y.ToString("0.0");
            LogHelper.LogInfo($"[{tag}] view='{ViewModel?.CurrentView}' " +
                $"AD isVisible={ArtistDetailView.IsVisible} vis={ArtistDetailView.Visibility} op={ArtistDetailView.Opacity:0.00} size={ArtistDetailView.ActualWidth:0}x{ArtistDetailView.ActualHeight:0} " +
                $"backRow vis={ArtistDetailBackRow?.Visibility} op={ArtistDetailBackRow?.Opacity:0.00} isVis={ArtistDetailBackRow?.IsVisible} " +
                $"info op={ArtistDetailInfo?.Opacity:0.00} isVis={ArtistDetailInfo?.IsVisible} " +
                $"circle op={ArtistDetailCircle?.Opacity:0.00} isVis={ArtistDetailCircle?.IsVisible} " +
                $"CG isVisible={ContentGrid.IsVisible} vis={ContentGrid.Visibility} op={ContentGrid.Opacity:0.00} size={ContentGrid.ActualWidth:0}x{ContentGrid.ActualHeight:0} " +
                $"FP isVisible={FullPlayerGrid?.IsVisible} vis={FullPlayerGrid?.Visibility} op={FullPlayerGrid?.Opacity:0.00} y={yy} " +
                $"");
        }
        catch (Exception ex)
        {
            LogHelper.LogInfo($"[{tag}] dump error: {ex.Message}");
        }
    }

    private void EnsureDetailPageOpacity()
    {
        if (_heroTransitionPending || ContentGrid == null) return;

        RestoreDetailTrackLists();

        // Reset inner children that PrepareDetailMixReveal hides during hero forward
        // but never restores on non-hero navigation paths.
        void ResetChild(FrameworkElement? fe)
        {
            if (fe == null) return;
            fe.BeginAnimation(OpacityProperty, null);
            fe.Opacity = 1;
            if (fe.RenderTransform is ScaleTransform scale)
            {
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                scale.ScaleX = 1;
                scale.ScaleY = 1;
                fe.RenderTransform = Transform.Identity;
            }
            else if (fe.RenderTransform is TranslateTransform tr)
            {
                tr.BeginAnimation(TranslateTransform.YProperty, null);
                tr.Y = 0;
            }
        }
        ResetChild(ArtistDetailBackRow);
        ResetChild(ArtistDetailInfo);
        ResetChild(ArtistDetailCircle);
        ResetChild(ArtistDetailContentHost);

        foreach (var child in ContentGrid.Children)
        {
            if (child is not FrameworkElement fe) continue;
            if (fe != ArtistDetailView && fe != AlbumDetailView) continue;
            fe.BeginAnimation(OpacityProperty, null);
            fe.Opacity = 1;
            fe.RenderTransform = Transform.Identity;
            fe.IsHitTestVisible = true;
        }

        // Library tab surfaces must never inherit blocked input / dimmed
        // opacity from a transition interrupted by FullPlayer/detail hops.
        // Skipped while a tab slide is legitimately animating opacity/offset.
        if (!_isTabSliding)
        {
            foreach (var panel in new[] { TabContent_Songs, TabContent_Artists, TabContent_Albums, TabContent_Genres, TabContent_Folders })
            {
                if (panel == null) continue;
                panel.BeginAnimation(UIElement.OpacityProperty, null);
                panel.Opacity = 1;
                panel.RenderTransform = Transform.Identity;
                panel.IsHitTestVisible = true;
            }
            if (TabSlideHost != null)
            {
                TabSlideHost.RenderTransform = Transform.Identity;
                TabSlideHost.IsHitTestVisible = true;
            }
        }
        Mouse.OverrideCursor = null;
        Cursor = null;
        ContentGrid.IsHitTestVisible = true;
        // Defer the recursive image-opacity reset so it cannot block the
        // Page Enter Animation's first frames. Visual correctness is preserved
        // because ContentGrid opacity animation still runs synchronously.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            foreach (var child in ContentGrid.Children)
            {
                if (child is not FrameworkElement fe) continue;
                if (fe != ArtistDetailView && fe != AlbumDetailView) continue;
                var imgs = new List<Image>();
                CollectImages(fe, imgs);
                foreach (var img in imgs)
                {
                    img.BeginAnimation(OpacityProperty, null);
                    img.Opacity = 1;
                }
            }
        });
        // CacheMode was removed from AnimatePageEnter; guard left for safety only.
        if (ContentGrid != null && ContentGrid.CacheMode != null)
            ContentGrid.CacheMode = null;
        LogHelper.LogInfo($"EnsureDetailPageOpacity: reset detail page + inner children");
    }


    // Page zoom-out for plain view changes (both directions: home -> ALL SONGS
    // and ALL SONGS -> home). The page starts slightly zoomed-in (1.05) and dim,
    // and settles to 1.0 / full opacity â€” a clean "camera pulls out" feel.
    //
    // Two rules make this look right (the old implementation violated both and
    // read as a "grows then shrinks" bounce):
    //  1. Callers must invoke this SYNCHRONOUSLY with the CurrentView change,
    //     so the FIRST presented frame is already at 1.05/dim. Deferring one
    //     frame lets the swap render at full size first â€” that jump is the bounce.
    //  2. ClipToBounds while scaled, so the oversized page never bleeds over
    //     the fixed header bar above ContentGrid.
    // Arrival-side navigation choreographies. Hero/reverse flights own their own
    // reveal and skip this entirely (see the guards at the call site).
    private void RunSongsEntryChoreography()
    {
        if (MusicPlayer.Diagnostics.NavigationProbe.IsPageZoomDisabled) return;
        AnimatePageEnterZoom();
    }

    private void RunPageZoomChoreography()
    {
        if (MusicPlayer.Diagnostics.NavigationProbe.IsPageZoomDisabled) return;
        AnimatePageEnterZoom();
    }

    // Full zoom + fade entrance â€” camera pulls out (1.05 -> 1.0) with smooth fade-in (0.55 -> 1.0).
    // Zero BitmapCache backing ensures GPU never stalls on Intel HD Graphics.
    private long _pageEnterAnimStart;
    private int _pageEnterFrameCount;
    private EventHandler? _pageEnterRenderingHandler;

    private void AnimatePageEnterZoom()
    {
        if (ContentGrid == null) return;
        var dur  = MotionTokens.PageEnter;
        var ease = MotionTokens.EaseOut;

        if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
        {
            _pageEnterAnimStart = Stopwatch.GetTimestamp();
            _pageEnterFrameCount = 0;
            _pageEnterRenderingHandler = (_, _) => _pageEnterFrameCount++;
            System.Windows.Media.CompositionTarget.Rendering += _pageEnterRenderingHandler;
        }

        // Reset scale transform if present so GPU avoids rasterization/resizing stalls
        if (ContentGrid.RenderTransform is ScaleTransform st && (st.ScaleX != 1.0 || st.ScaleY != 1.0))
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = 1.0;
            st.ScaleY = 1.0;
        }

        ContentGrid.BeginAnimation(OpacityProperty, null);
        ContentGrid.Opacity = 0.85;

        var fade = new DoubleAnimation(0.85, 1.0, dur) { EasingFunction = ease };
        long gen = _navGen;
        fade.Completed += (_, _) =>
        {
            if (_pageEnterRenderingHandler != null)
            {
                System.Windows.Media.CompositionTarget.Rendering -= _pageEnterRenderingHandler;
                _pageEnterRenderingHandler = null;
            }
            if (MusicPlayer.Diagnostics.NavigationProbe.Enabled)
            {
                double ms = (Stopwatch.GetTimestamp() - _pageEnterAnimStart) * 1000.0 / Stopwatch.Frequency;
                int expected = (int)Math.Ceiling(MotionTokens.PageEnter.TotalMilliseconds / 16.67);
                LogHelper.LogInfo($"PAGE-ENTER-ANIM animMs={ms:0.00} renderCallbacks={_pageEnterFrameCount} expectedFrames~={expected} droppedEst={Math.Max(0, expected - _pageEnterFrameCount)} (render callbacks are not proof of on-screen frames)");
            }
            if (!NavGate.IsCurrent(gen)) return;
            ContentGrid.Opacity = 1.0;
        };
        ContentGrid.BeginAnimation(OpacityProperty, fade);
    }

    private ScaleTransform EnsureZoomTransform()
    {
        ContentGrid.RenderTransformOrigin = new Point(0.5, 0.5);
        if (ContentGrid.RenderTransform is ScaleTransform st) return st;
        st = new ScaleTransform(1, 1);
        ContentGrid.RenderTransform = st;
        return st;
    }

    private void AnimateCloseZoom()
    {
        FrameworkElement? target = ContentGrid != null ? ContentGrid : RootBorder;
        if (target == null)
        {
            Close();
            return;
        }
        if (target.RenderTransform is not ScaleTransform st)
        {
            st = new ScaleTransform(1, 1);
            target.RenderTransform = st;
            target.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var dur = TimeSpan.FromMilliseconds(300);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.95, dur) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.95, dur) { EasingFunction = ease });
        var op = new DoubleAnimation(1, 0.3, dur) { EasingFunction = ease };
        op.Completed += (_, _) => Close();
        target.BeginAnimation(OpacityProperty, op);
    }

    private bool _sidebarSelectionInitialized;
    private bool _sidebarAutoScrollInProgress;
    private bool _sidebarSlideInProgress;
    // Sidebar target of the page open underneath an Equalizer / Sound
    // Effects modal, captured on open and restored on close (WinUI parity).
    private string? _underlyingSidebarRoute;
    private string? _activeSidebarTarget = "home";
    private string? _previousSidebarTarget = "home";
    private List<(TextBlock Label, TranslateTransform Transform)>? _sidebarNavLabels;

    private List<(TextBlock Label, TranslateTransform Transform)> GetSidebarNavLabels()
    {
        if (_sidebarNavLabels != null) return _sidebarNavLabels;
        var list = new List<(TextBlock, TranslateTransform)>(12);
        Button?[] buttons =
        {
            NavHome, NavSongs, NavFolders, NavPlaylists, NavFavorites, NavRecent,
            NavEqualizer, NavSoundEffects, NavThemes, NavSleepTimer, NavSettings
        };
        for (int i = 0; i < buttons.Length; i++)
        {
            if (buttons[i]?.Content is Grid g && g.Children.Count > 0)
            {
                for (int c = 0; c < g.Children.Count; c++)
                {
                    if (g.Children[c] is TextBlock tb && tb.RenderTransform is TranslateTransform tt)
                    {
                        list.Add((tb, tt));
                        break;
                    }
                }
            }
        }
        _sidebarNavLabels = list;
        return list;
    }

    private string? ResolveSidebarSelectionTarget()
    {
        var vm = ViewModel;
        if (vm == null) return "home";
        if (vm.ShowEqualizer) return "equalizer";
        if (vm.ShowSoundEffects) return "sound_effects";
        if (vm.ShowPlaylistsOverlay) return "playlists";
        return ResolveRouteSidebarTarget();
    }

    /// <summary>Sidebar target derived only from the current route page
    /// (ignoring modal overlays) - the underlying page a modal sits over.</summary>
    private string? ResolveRouteSidebarTarget()
    {
        var vm = ViewModel;
        if (vm == null) return "home";
        return (vm.CurrentView ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "home" => "home",
            "songs" or "hidden_files" or "artist_detail" or "album_detail" or "genre_detail" => "songs",
            "folders" or "folder_detail" => "folders",
            "playlists" or "playlist_detail" => "playlists",
            "favorites" => "favorites",
            "recent" or "recent_add" or "most_played" => "recent",
            "theme" or "themes" or "theme_edit" => "themes",
            "sleep_timer" => "sleep_timer",
            "settings" or "status_bar_lyrics" => "settings",
            _ => null
        };
    }

    private Button? ResolveSidebarButton(string? target) => target switch
    {
        "home" => NavHome,
        "songs" => NavSongs,
        "folders" => NavFolders,
        "playlists" => NavPlaylists,
        "favorites" => NavFavorites,
        "recent" => NavRecent,
        "equalizer" => NavEqualizer,
        "sound_effects" => NavSoundEffects,
        "themes" => NavThemes,
        "sleep_timer" => NavSleepTimer,
        "settings" => NavSettings,
        _ => null
    };

    /// <summary>Suppresses WPF's built-in instant bring-into-view jump
    /// (triggered when a clicked nav button takes keyboard focus). Clipped
    /// nav items are revealed smoothly by <see cref="SmoothScrollSidebarTo"/>.</summary>
    private void SidebarNavButton_RequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
        => e.Handled = true;

    private void SidebarNavScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_sidebarAutoScrollInProgress)
        {
            // The combined scroll+pill animation owns the pill Y; only keep
            // the viewport clip exact on every frame (no snap, no restart).
            UpdateSidebarSelectionClip(ReferenceEquals(ResolveSidebarButton(_activeSidebarTarget), NavSettings));
            return;
        }
        // Manual wheel/scrollbar scrolling: NEVER auto-scroll here.
        UpdateSidebarSelectionIndicator(animate: false, allowAutoScroll: false);
    }

    private void SidebarNavScrollViewer_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSidebarSelectionIndicator(animate: false);

    /// <summary>Clips the shared selection canvas to the nav viewport while the
    /// active item is inside the scroll list, so the pill stops at the exact
    /// same pixel line as the icon. Cleared for Settings (or during the slide),
    /// letting the pill cross the divider smoothly.</summary>
    private void UpdateSidebarSelectionClip(bool targetIsFooter)
    {
        if (SidebarSelectionCanvas == null) return;
        if (targetIsFooter || SidebarNavScrollViewer is not { ActualHeight: > 0 })
        {
            SidebarSelectionCanvas.Clip = null;
            return;
        }
        if (SidebarNavScrollViewer.ActualWidth <= 0 || SidebarNavScrollViewer.ActualHeight <= 0) return;
        try
        {
            // TransformToVisual (like WinUI's TransformToVisual): the Canvas and
            // the ScrollViewer are SIBLINGS, so TransformToAncestor would throw
            // and silently leave the clip unset (the bleed).
            Point origin = SidebarNavScrollViewer.TransformToVisual(SidebarSelectionCanvas).Transform(new Point(0, 0));
            var viewport = new Rect(origin.X, origin.Y, SidebarNavScrollViewer.ActualWidth, SidebarNavScrollViewer.ActualHeight);
            SidebarSelectionCanvas.Clip = new RectangleGeometry(viewport);
        }
        catch (InvalidOperationException) { }
    }

    /// <summary>220ms CubicEase scroll + pill slide, run together so the pill
    /// lands on the button's final post-scroll position with no bleed.</summary>
    private void SmoothScrollSidebarTo(Rect pillBounds, double targetOffset, double currentOffset)
    {
        _sidebarAutoScrollInProgress = true;
        double finalY = pillBounds.Y - (targetOffset - currentOffset);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var pillAnim = new DoubleAnimation
        {
            From = SidebarSelectionTranslateY.Y,
            To = finalY,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease
        };
        pillAnim.Completed += (_, _) =>
        {
            SidebarSelectionTranslateY.BeginAnimation(TranslateTransform.YProperty, null);
            _sidebarAutoScrollInProgress = false;
            UpdateSidebarSelectionIndicator(animate: false);
        };
        SidebarSelectionTranslateY.BeginAnimation(TranslateTransform.YProperty, pillAnim, HandoffBehavior.SnapshotAndReplace);

        var scrollAnim = new DoubleAnimation
        {
            From = currentOffset,
            To = targetOffset,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        };
        scrollAnim.Completed += (_, _) =>
        {
            // Safety net if the pill animation completed a frame earlier:
            // land the scroll exactly on target and settle the pill.
            _sidebarAutoScrollInProgress = false;
            BeginAnimation(SidebarScrollOffsetProperty, null);
            SidebarNavScrollViewer?.ScrollToVerticalOffset(targetOffset);
            UpdateSidebarSelectionIndicator(animate: false);
        };
        BeginAnimation(SidebarScrollOffsetProperty, scrollAnim, HandoffBehavior.SnapshotAndReplace);
    }

    private void SidebarNavButton_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSidebarSelectionIndicator(animate: false);

    private void UpdateSidebarSelectionIndicator(bool animate, string? targetOverride = null, bool allowAutoScroll = false)
    {
        if (SidebarBorder == null || SidebarSelectionHost == null || SidebarSelectionTranslateY == null
            || SidebarSelectionPillHost == null || SidebarSelectionPillClip == null)
            return;

        string? target = targetOverride ?? ResolveSidebarSelectionTarget();
        bool targetChanged = !string.Equals(_activeSidebarTarget, target, StringComparison.OrdinalIgnoreCase);
        _activeSidebarTarget = target;

        Button? selected = ResolveSidebarButton(target);
        if (selected == null)
        {
            _sidebarSlideInProgress = false;
            SidebarSelectionTranslateY.BeginAnimation(TranslateTransform.YProperty, null);
            SidebarSelectionHost.Visibility = Visibility.Collapsed;
            SidebarSelectionHost.Opacity = 0;
            UpdateSidebarSelectionClip(targetIsFooter: false);
            _sidebarSelectionInitialized = false;
            return;
        }

        bool isFooterTarget = ReferenceEquals(selected, NavSettings);
        // Keep the pill unclipped ONLY while sliding to/from Settings; for
        // every scrollable target the canvas is clipped to the viewport.
        bool crossingFooter = targetChanged
            && (isFooterTarget || string.Equals(_previousSidebarTarget, "settings", StringComparison.OrdinalIgnoreCase));
        _previousSidebarTarget = target;
        if (crossingFooter) SidebarSelectionCanvas.Clip = null;
        else UpdateSidebarSelectionClip(isFooterTarget);

        if (!IsLoaded || !SidebarBorder.IsLoaded || !selected.IsLoaded
            || SidebarBorder.ActualWidth <= 0 || selected.ActualHeight <= 0)
            return;

        Rect bounds;
        try
        {
            // One shared pill over the whole sidebar: coordinates relative to
            // the sidebar container so it can slide between the scrollable
            // list and the fixed Settings footer.
            bounds = selected.TransformToAncestor(SidebarBorder)
                .TransformBounds(new Rect(0, 0, selected.ActualWidth, selected.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (bounds.Height <= 0) return;

        // Items inside the scroll viewport must not paint over the footer:
        // hide the pill when its button scrolled out (Settings is exempt).
        if (!ReferenceEquals(selected, NavSettings) && !_sidebarAutoScrollInProgress)
        {
            try
            {
                var inViewport = selected.TransformToAncestor(SidebarNavScrollViewer)
                    .TransformBounds(new Rect(0, 0, selected.ActualWidth, selected.ActualHeight));
                if (inViewport.Bottom <= 0 || inViewport.Top >= SidebarNavScrollViewer.ViewportHeight)
                {
                    // Modal-owned selections still reveal their button via
                    // the clipped smooth-scroll below; ordinary syncs keep
                    // hiding the pill when scrolled out. "Modal-owned" must
                    // also cover override-less syncs (drawer-collapse /
                    // size / scroll callbacks) that fire while an EQ / Sound
                    // Effects / Playlists modal is open - hiding there killed the slide
                    // and left the pill on the underlying page.
                    bool modalOwnsSelection = targetOverride is not null
                        || ViewModel?.ShowEqualizer == true
                        || ViewModel?.ShowSoundEffects == true
                        || ViewModel?.ShowPlaylistsOverlay == true;
                    if (!modalOwnsSelection)
                    {
                        _sidebarSlideInProgress = false;
                        SidebarSelectionTranslateY.BeginAnimation(TranslateTransform.YProperty, null);
                        SidebarSelectionHost.Visibility = Visibility.Collapsed;
                        SidebarSelectionHost.Opacity = 0;
                        _sidebarSelectionInitialized = false;
                        return;
                    }
                }
                if (allowAutoScroll && (inViewport.Top < 0 || inViewport.Bottom > SidebarNavScrollViewer.ViewportHeight))
                {
                    // Partially clipped AND this sync is allowed to reveal
                    // (nav click / modal open-close, once): smooth-scroll the
                    // list and slide the pill to its final post-scroll Y.
                    // Manual scrolling (allowAutoScroll: false) never enters
                    // here - the pill just tracks its button live below and
                    // is cleanly clipped by the canvas as it leaves view,
                    // instead of fighting the wheel and snapping back.
                    double current = SidebarNavScrollViewer.VerticalOffset;
                    double scrollTarget = inViewport.Top < 0
                        ? current + inViewport.Top
                        : current + (inViewport.Bottom - SidebarNavScrollViewer.ViewportHeight);
                    scrollTarget = Math.Clamp(scrollTarget, 0, Math.Max(0, SidebarNavScrollViewer.ScrollableHeight));
                    if (Math.Abs(scrollTarget - current) >= 0.5)
                    {
                        if (!_sidebarAnimInProgress)
                        {
                            double pillW = (ViewModel?.IsDrawerOpen ?? false) ? 202d : 38d;
                            SidebarSelectionPillHost.Width = pillW;
                            SidebarSelectionPillClip.Rect = new Rect(0, 0, pillW, 36d);
                        }
                        SidebarSelectionHost.Height = bounds.Height;
                        SidebarSelectionHost.Visibility = Visibility.Visible;
                        SidebarSelectionHost.Opacity = 1;
                        SmoothScrollSidebarTo(bounds, scrollTarget, current);
                    }
                    return;
                }
            }
            catch (InvalidOperationException) { }
        }

        if (!_sidebarAnimInProgress)
        {
            double pillW = (ViewModel?.IsDrawerOpen ?? false) ? 202d : 38d;
            SidebarSelectionPillHost.Width = pillW;
            SidebarSelectionPillClip.Rect = new Rect(0, 0, pillW, 36d);
        }

        SidebarSelectionHost.Height = bounds.Height;
        bool wasVisible = _sidebarSelectionInitialized && SidebarSelectionHost.Visibility == Visibility.Visible;
        SidebarSelectionHost.Visibility = Visibility.Visible;
        SidebarSelectionHost.Opacity = 1;

        double previousY = SidebarSelectionTranslateY.Y;
        if (!animate && (_sidebarAutoScrollInProgress || _sidebarSlideInProgress))
        {
            // A scroll-frame / drawer-collapse SizeChanged sync must not kill
            // the running pill slide (modal opens collapse the drawer at the
            // same moment) or snap to an intermediate position; the clip was
            // already refreshed above. Completion settles the pill exactly.
            return;
        }
        if (!animate || !targetChanged || !wasVisible || Math.Abs(previousY - bounds.Y) < 0.5)
        {
            _sidebarSlideInProgress = false;
            SidebarSelectionTranslateY.BeginAnimation(TranslateTransform.YProperty, null);
            SidebarSelectionTranslateY.Y = bounds.Y;
            _sidebarSelectionInitialized = true;
            return;
        }

        var slideAnim = new DoubleAnimation
        {
            From = previousY,
            To = bounds.Y,
            Duration = TimeSpan.FromMilliseconds(260),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(slideAnim, 60);
        // Re-apply the viewport clip once the slide settles (it was cleared
        // only if the animation crossed the Settings footer).
        slideAnim.Completed += (_, _) =>
        {
            _sidebarSlideInProgress = false;
            if (!ReferenceEquals(ResolveSidebarButton(_activeSidebarTarget), NavSettings))
                UpdateSidebarSelectionClip(targetIsFooter: false);
        };
        _sidebarSlideInProgress = true;
        SidebarSelectionTranslateY.BeginAnimation(TranslateTransform.YProperty, slideAnim, HandoffBehavior.SnapshotAndReplace);
        _sidebarSelectionInitialized = true;
    }

    private void SidebarDrawerHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double h = Math.Max(0, e.NewSize.Height);
        if (SidebarOuterBorderRect != null) SidebarOuterBorderRect.Height = h;
        if (SidebarInnerBorderRect != null) SidebarInnerBorderRect.Height = Math.Max(0, h - 2);
        if (SidebarClipGeometry != null && !_sidebarAnimInProgress)
        {
            double w = (ViewModel?.IsDrawerOpen ?? false) ? 216d : 52d;
            SidebarClipGeometry.Rect = new Rect(0, 0, w, h);
            UpdateSidebarDividerMargins(w);
        }
        UpdateSidebarSelectionIndicator(animate: false);
    }

    // The sidebar content is laid out at the full 216 width and revealed by
    // animating the clip (52 collapsed <-> 216 expanded), so a plain stretched
    // divider would always run into the clip's right edge when collapsed.
    // Compensate the right margin against the current clip width so the line
    // keeps a constant 10px visual inset from both capsule edges at any width
    // (10..206 expanded, 10..42 collapsed - dead-center in the 52 pill).
    private void UpdateSidebarDividerMargins(double clipWidth)
    {
        if (!double.IsFinite(clipWidth)) return;
        double right = Math.Clamp(226d - clipWidth, 10d, 174d);
        var margin = new Thickness(10, 6, right, 6);
        if (SidebarNavSeparator != null && SidebarNavSeparator.Margin != margin)
            SidebarNavSeparator.Margin = margin;
        // Footer divider meets the ScrollViewer row pixel-to-pixel.
        var footerMargin = new Thickness(10, 0, right, 6);
        if (SidebarFooterSeparator != null && SidebarFooterSeparator.Margin != footerMargin)
            SidebarFooterSeparator.Margin = footerMargin;
    }

    private TrackTableView?[] _trackTableViews = Array.Empty<TrackTableView?>();
    private List<VirtualizingBalancedPanel>? _togglePanels;
    private EventHandler? _sidebarRenderHandler;

    private void FreezeTrackTableTransitionState(bool freeze)
    {
        for (int i = 0; i < _trackTableViews.Length; i++)
        {
            var list = _trackTableViews[i];
            if (list == null || !list.IsVisible) continue;
            list.SetDrawerTransitionActive(freeze);
        }
    }

    private void StopSidebarRenderLoop()
    {
        if (_sidebarRenderHandler is not null)
        {
            CompositionTarget.Rendering -= _sidebarRenderHandler;
            _sidebarRenderHandler = null;
        }
    }

    private void AnimateDrawerToggle(bool open)
    {
        if (SidebarBorder == null || SidebarDrawerHost == null || SidebarClipGeometry == null || SidebarBrandName == null || SidebarColumn == null) return;

        int generation = ++_sidebarAnimGeneration;
        StopSidebarRenderLoop();

        // Clear any leftover animation clocks so direct property writes apply immediately.
        SidebarClipGeometry.BeginAnimation(RectangleGeometry.RectProperty, null);
        SidebarClipGeometry.BeginAnimation(RectangleGeometry.RadiusXProperty, null);
        SidebarClipGeometry.BeginAnimation(RectangleGeometry.RadiusYProperty, null);
        SidebarOuterBorderRect?.BeginAnimation(FrameworkElement.WidthProperty, null);
        SidebarOuterBorderRect?.BeginAnimation(System.Windows.Shapes.Rectangle.RadiusXProperty, null);
        SidebarOuterBorderRect?.BeginAnimation(System.Windows.Shapes.Rectangle.RadiusYProperty, null);
        SidebarInnerBorderRect?.BeginAnimation(FrameworkElement.WidthProperty, null);
        SidebarInnerBorderRect?.BeginAnimation(System.Windows.Shapes.Rectangle.RadiusXProperty, null);
        SidebarInnerBorderRect?.BeginAnimation(System.Windows.Shapes.Rectangle.RadiusYProperty, null);
        SidebarBrandName.BeginAnimation(UIElement.OpacityProperty, null);
        SidebarBrandNameTransform?.BeginAnimation(TranslateTransform.XProperty, null);

        double startColW = SidebarColumn.ActualWidth > 0 ? SidebarColumn.ActualWidth : (open ? 68d : 232d);
        double targetColW = open ? 232d : 68d;
        _sidebarAnimInProgress = true;
        double startClipW = SidebarClipGeometry.Rect.Width > 0 ? SidebarClipGeometry.Rect.Width : (open ? 52d : 216d);
        double targetClipW = open ? 216d : 52d;
        ResetAllCollectionGridOpacityAndCache();
        var (activeScroller, activeItems, activePanel, isTrackGroup) = FindActiveCollectionGrid();
        bool hasActiveCollectionGrid = activeScroller != null && activeItems != null && activePanel != null;
        _togglePanels = hasActiveCollectionGrid ? new List<VirtualizingBalancedPanel> { activePanel! } : null;
        // Always FLIP (single or rapid toggle): StartTrackGridFlip first stops
        // any conflicting previous animation cleanly (no extra UpdateLayout)
        // and then inverts FIRST → LAST for the latest target layout.
        if (hasActiveCollectionGrid)
            StartTrackGridFlip(activeScroller!, activeItems!, activePanel!, targetColW);
        // Uniform soft-squircle outer corners (16) in both states: the clip,
        // glass background and outer/inner border rects all share this
        // radius, so the selection pill (12) nests cleanly with no bleed.
        double startRadius = SidebarClipGeometry.RadiusX > 0 ? SidebarClipGeometry.RadiusX : 16d;
        double targetRadius = 16d;
        double startBrandX = SidebarBrandNameTransform?.X ?? (open ? -12d : 0d);
        double targetBrandX = open ? 0d : -12d;
        double startBrandOpacity = SidebarBrandName.Opacity;
        double targetBrandOpacity = open ? 1d : 0d;

        var navLabels = GetSidebarNavLabels();
        double startLabelOpacity = navLabels.Count > 0 ? navLabels[0].Label.Opacity : (open ? 0d : 1d);
        double targetLabelOpacity = open ? 1d : 0d;
        double startLabelX = navLabels.Count > 0 ? navLabels[0].Transform.X : (open ? -12d : 0d);
        double targetLabelX = open ? 0d : -12d;

        if (open && SidebarBrandName.Visibility != Visibility.Visible)
        {
            SidebarBrandName.Opacity = 0d;
            if (SidebarBrandNameTransform != null) SidebarBrandNameTransform.X = -12d;
            SidebarBrandName.Visibility = Visibility.Visible;
        }

        SidebarPerfProbe.BeginToggle(open, ViewModel?.CurrentView ?? "?",
            SidebarBorder, HeaderGlassSurface, ContentGrid, SidebarColumn);

        var cacheMode = SidebarPerfProbe.CacheMode;
        bool cacheFixed = cacheMode == SidebarCacheMode.All || cacheMode == SidebarCacheMode.FixedOnly;
        bool cacheBackground = cacheFixed && BackgroundImage != null;
        bool cacheGradient = cacheFixed && BackgroundGradientOverlay != null;
        bool cacheMiniPlayer = cacheFixed && MiniPlayerBorder != null;

        long cacheApplyStart = SidebarPerfProbe.BeginCacheApply();
        FreezeTrackTableTransitionState(true);
        if (ContentGrid != null) ContentGrid.IsHitTestVisible = false;
        else if (AllSongsListBox != null) AllSongsListBox.IsHitTestVisible = false;
        if (cacheBackground) BackgroundImage!.CacheMode = _fpTransitionCache;
        if (cacheGradient) BackgroundGradientOverlay!.CacheMode = _fpTransitionCache;
        if (cacheMiniPlayer) MiniPlayerBorder!.CacheMode = _fpTransitionCache;
        SidebarPerfProbe.EndCacheApply(cacheApplyStart);

        const double durationMs = 200d;
        long startTicks = Stopwatch.GetTimestamp();
        double headerOriginY = 0d;
        if (HeaderGlassSurface != null && HeaderGlassSurface.IsLoaded && RootBorder != null)
            headerOriginY = HeaderGlassSurface.TransformToAncestor(RootBorder).Transform(new Point(0, 0)).Y;

        _sidebarRenderHandler = (_, _) =>
        {
            if (generation != _sidebarAnimGeneration)
            {
                StopSidebarRenderLoop();
                return;
            }

            double elapsedMs = (Stopwatch.GetTimestamp() - startTicks) * 1000d / Stopwatch.Frequency;
            double t = Math.Clamp(elapsedMs / durationMs, 0d, 1d);
            double eased = 1d - Math.Pow(1d - t, 3d);

            // ONE easedT drives column width, clip width, radius, pill,
            // labels and brand: page and sidebar shrink/expand in lockstep.
            double colW = Math.Round(startColW + (targetColW - startColW) * eased);
            double clipW = startClipW + (targetClipW - startClipW) * eased;
            double pillW = Math.Max(0d, clipW - 14d);
            double radius = startRadius + (targetRadius - startRadius) * eased;
            double brandX = startBrandX + (targetBrandX - startBrandX) * eased;
            // Fade retiming on the same eased clock: expand fades in delayed
            // (last 85%), collapse fades out within the first 65% so text is
            // gone before the shrinking edge can slice through it. Slide X
            // above/below stays on the full eased progress.
            double fadeT = open
                ? Math.Clamp((eased - 0.15) / 0.85, 0, 1)
                : Math.Clamp((0.65 - eased) / 0.65, 0, 1);
            double brandOp = open
                ? startBrandOpacity + (targetBrandOpacity - startBrandOpacity) * fadeT
                : startBrandOpacity * fadeT;
            double labelOp = open
                ? startLabelOpacity + (targetLabelOpacity - startLabelOpacity) * fadeT
                : startLabelOpacity * fadeT;
            double labelX = startLabelX + (targetLabelX - startLabelX) * eased;
            double h = Math.Max(0d, SidebarDrawerHost.ActualHeight > 0 ? SidebarDrawerHost.ActualHeight : SidebarBorder.ActualHeight);

            SidebarColumn.Width = new GridLength(colW, GridUnitType.Pixel);
            SidebarClipGeometry.Rect = new Rect(0, 0, clipW, h);
            UpdateSidebarDividerMargins(clipW);
            SidebarClipGeometry.RadiusX = radius;
            SidebarClipGeometry.RadiusY = radius;

            if (SidebarSelectionPillHost != null && SidebarSelectionPillClip != null)
            {
                SidebarSelectionPillHost.Width = pillW;
                SidebarSelectionPillClip.Rect = new Rect(0, 0, pillW, 36d);
            }

            if (SidebarOuterBorderRect != null)
            {
                SidebarOuterBorderRect.Width = clipW;
                SidebarOuterBorderRect.RadiusX = radius;
                SidebarOuterBorderRect.RadiusY = radius;
            }
            if (SidebarInnerBorderRect != null)
            {
                double innerRadius = Math.Max(0d, radius - 1d);
                SidebarInnerBorderRect.Width = Math.Max(0d, clipW - 2d);
                SidebarInnerBorderRect.RadiusX = innerRadius;
                SidebarInnerBorderRect.RadiusY = innerRadius;
            }

            for (int i = 0; i < navLabels.Count; i++)
            {
                navLabels[i].Label.Opacity = labelOp;
                navLabels[i].Transform.X = labelX;
            }

            if (_headerGlassBrush != null && RootBorder != null
                && RootBorder.ActualWidth > 0 && RootBorder.ActualHeight > 0
                && HeaderGlassSurface != null && HeaderGlassSurface.IsVisible && HeaderGlassSurface.ActualHeight > 0
                && !(SidebarPerfProbe.FreezeGlassViewboxDuringMotion && SidebarPerfProbe.IsMotionActive))
            {
                // VisualBrush viewbox is in BackgroundImage local coordinates,
                // which coincide with RootBorder coordinates (no bitmap scale).
                double surfaceW = Math.Max(0d, RootBorder.ActualWidth - colW);
                _headerGlassBrush.Viewbox = new Rect(
                    colW,
                    headerOriginY,
                    surfaceW,
                    HeaderGlassSurface.ActualHeight);
            }

            SidebarBrandName.Opacity = brandOp;
            if (SidebarBrandNameTransform != null)
                SidebarBrandNameTransform.X = brandX;
            // Clip the title to the live sidebar width every frame (title
            // starts at abs x=70, sidebar right edge = 10 + clipW) so it can
            // never bleed onto page content mid-transition.
            if (SidebarBrandName.Clip is RectangleGeometry brandClip)
                brandClip.Rect = new Rect(0, -10, Math.Max(0, clipW - 60), 80);

            if (t < 1d) return;

            StopSidebarRenderLoop();
            _sidebarAnimInProgress = false;
            ResetActiveTrackGridFlip();
            ResetAllCollectionGridOpacityAndCache();
            if (_togglePanels is { } togglePanels)
            {
                foreach (var panel in togglePanels)
                    // Always settle immediately at the end of the drawer
                    // transition: no deferral, no freeze window.
                    panel.SetTransitionFrozen(false, double.NaN, relayout: true);
                _togglePanels = null;
            }
            if (!open)
                SidebarBrandName.Visibility = Visibility.Collapsed;
            FreezeTrackTableTransitionState(false);
            if (ContentGrid != null) ContentGrid.IsHitTestVisible = true;
            else if (AllSongsListBox != null) AllSongsListBox.IsHitTestVisible = true;
            SidebarPerfProbe.EndMotion();

            long cacheReleaseStart = SidebarPerfProbe.BeginCacheRelease();
            if (cacheBackground) BackgroundImage!.CacheMode = null;
            if (cacheGradient) BackgroundGradientOverlay!.CacheMode = null;
            if (cacheMiniPlayer) MiniPlayerBorder!.CacheMode = null;
            SidebarPerfProbe.EndCacheRelease(cacheReleaseStart);

            try
            {
                long finalGlassStart = SidebarPerfProbe.BeginFinalGlassUpdate();
                UpdateGlassSurfaceBrushes();
                SidebarPerfProbe.EndFinalGlassUpdate(finalGlassStart);
                UpdateSidebarSelectionIndicator(animate: false);

                long titleBarStart = SidebarPerfProbe.BeginTitleBarUpdate();
                SidebarPerfProbe.EndTitleBarUpdate(titleBarStart);
            }
            finally
            {
                Dispatcher.BeginInvoke(
                    new Action(() => SidebarPerfProbe.EndToggle("completed")),
                    System.Windows.Threading.DispatcherPriority.Background);
            }
        };

        CompositionTarget.Rendering += _sidebarRenderHandler;
    }

    private void AnimateSlideToPage()
    {
        var vm = ViewModel;
        if (vm == null) return;

        var targetPage = vm.CurrentlyPlayingPage;
        if (vm.ShowFullPlayer != true || FullPlayerGrid?.Visibility != Visibility.Visible)
        {
            SynchronizeFullPlayerPage(targetPage);
            return;
        }

        var prevPage = _previousPlayingPage;
        if (targetPage == prevPage) return;

        double w = SlideHost?.ActualWidth ?? PlayingPageArea?.ActualWidth ?? ActualWidth;
        if (w <= 0) w = 560;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(220);

        FrameworkElement? GetGrid(CurrentlyPlayingPage page) => page switch
        {
            CurrentlyPlayingPage.Visualizer => VisualizerPageGrid,
            CurrentlyPlayingPage.AlbumArt => AlbumArtPageGrid,
            CurrentlyPlayingPage.Lyrics => LyricsPageGrid,
            _ => AlbumArtPageGrid
        };

        TranslateTransform? GetTransform(CurrentlyPlayingPage page) => page switch
        {
            CurrentlyPlayingPage.Visualizer => VisualizerTransform,
            CurrentlyPlayingPage.AlbumArt => AlbumArtTransform,
            CurrentlyPlayingPage.Lyrics => LyricsTransform,
            _ => AlbumArtTransform
        };

        // Logical page layout: Visualizer = -1 (left), AlbumArt = 0 (center), Lyrics = +1 (right)
        int GetPageIndex(CurrentlyPlayingPage page) => page switch
        {
            CurrentlyPlayingPage.Visualizer => -1,
            CurrentlyPlayingPage.AlbumArt => 0,
            CurrentlyPlayingPage.Lyrics => 1,
            _ => 0
        };

        int prevIndex = GetPageIndex(prevPage);
        int targetIndex = GetPageIndex(targetPage);
        bool movingRight = targetIndex > prevIndex; // e.g. Visualizer -> AlbumArt or AlbumArt -> Lyrics
        long myVersion = ++_pageTransitionVersion;
        _previousPlayingPage = targetPage;

        var outgoingGrid = GetGrid(prevPage);
        var outgoingTrans = GetTransform(prevPage);
        var incomingGrid = GetGrid(targetPage);
        var incomingTrans = GetTransform(targetPage);

        // ── KEY FIX: Abandon the Storyboard approach entirely ──
        // Storyboard.SetTarget on TranslateTransform (a Freezable, not a
        // FrameworkElement) silently fails because there is no namescope.
        // _pageSlideStoryboard.Stop() on an un-scoped storyboard snaps
        // animated values to their base value (0) rather than holding the
        // current position, causing visual jumps on rapid clicking.
        // We now use direct BeginAnimation on each transform.

        // Collapse any third page that is neither outgoing nor incoming
        var allGrids = new[] { VisualizerPageGrid, AlbumArtPageGrid, LyricsPageGrid };
        var allTransforms = new[] { VisualizerTransform, AlbumArtTransform, LyricsTransform };
        for (int i = 0; i < allGrids.Length; i++)
        {
            var g = allGrids[i];
            var t = allTransforms[i];
            if (g != null && g != outgoingGrid && g != incomingGrid)
            {
                if (t != null)
                {
                    t.BeginAnimation(TranslateTransform.XProperty, null);
                    t.X = 0;
                }
                g.CacheMode = null;
                g.Visibility = Visibility.Collapsed;
            }
        }

        if (outgoingGrid != null && outgoingTrans != null && incomingGrid != null && incomingTrans != null)
        {
            bool isIncomingMidFlight = incomingGrid.Visibility == Visibility.Visible;

            if (!isIncomingMidFlight)
            {
                // Incoming was hidden at rest: position it offscreen
                incomingTrans.BeginAnimation(TranslateTransform.XProperty, null);
                incomingTrans.X = movingRight ? w : -w;
            }

            outgoingGrid.Visibility = Visibility.Visible;
            incomingGrid.Visibility = Visibility.Visible;
            if (incomingGrid == LyricsPageGrid)
            {
                ViewModel?.RefreshLyricHighlight();
                ScrollLyricsToCurrent(immediate: true);
            }

            if (outgoingGrid != VisualizerPageGrid) outgoingGrid.CacheMode = _fpTransitionCache;
            if (incomingGrid != VisualizerPageGrid) incomingGrid.CacheMode = _fpTransitionCache;

            outgoingGrid.IsHitTestVisible = false;
            incomingGrid.IsHitTestVisible = true;

            // Visualizer must NEVER be paused during transition!
            var vizControl = GetFpVisualizer();
            if (targetPage == CurrentlyPlayingPage.Visualizer || prevPage == CurrentlyPlayingPage.Visualizer)
            {
                vizControl?.ResumeRendering();
            }

            double outgoingTarget = movingRight ? -w : w;
            double incomingTarget = 0;

            // HandoffBehavior.SnapshotAndReplace guarantees seamless subpixel continuity on rapid reversal
            var inAnim = new DoubleAnimation { To = incomingTarget, Duration = dur, EasingFunction = ease };
            inAnim.Completed += (_, _) =>
            {
                if (myVersion == _pageTransitionVersion)
                {
                    SettleFullPlayerPages(targetPage);
                }
            };
            incomingTrans.BeginAnimation(TranslateTransform.XProperty, inAnim, HandoffBehavior.SnapshotAndReplace);

            var outAnim = new DoubleAnimation { To = outgoingTarget, Duration = dur, EasingFunction = ease };
            outgoingTrans.BeginAnimation(TranslateTransform.XProperty, outAnim, HandoffBehavior.SnapshotAndReplace);

            // Synchronized small album art fade
            if (SmallAlbumArtBorder != null)
            {
                bool showSmallArt = targetPage != CurrentlyPlayingPage.AlbumArt;
                if (showSmallArt) SmallAlbumArtBorder.Visibility = Visibility.Visible;
                var fadeAnim = new DoubleAnimation(showSmallArt ? 1.0 : 0.0, dur)
                {
                    EasingFunction = ease
                };
                if (!showSmallArt)
                {
                    fadeAnim.Completed += (_, _) =>
                    {
                        if (ViewModel?.CurrentlyPlayingPage == CurrentlyPlayingPage.AlbumArt)
                            SmallAlbumArtBorder.Visibility = Visibility.Collapsed;
                    };
                }
                SmallAlbumArtBorder.BeginAnimation(OpacityProperty, fadeAnim, HandoffBehavior.SnapshotAndReplace);
            }

            AnimateLyricsButtons(targetPage == CurrentlyPlayingPage.Lyrics);
        }
        else
        {
            SynchronizeFullPlayerPage(targetPage);
        }
    }

    private void SynchronizeFullPlayerPage(CurrentlyPlayingPage page)
    {
        _pageTransitionVersion++;
        _previousPlayingPage = page;

        var pages = new[]
        {
            (Page: CurrentlyPlayingPage.Visualizer, Grid: (FrameworkElement?)VisualizerPageGrid, Transform: VisualizerTransform),
            (Page: CurrentlyPlayingPage.AlbumArt, Grid: (FrameworkElement?)AlbumArtPageGrid, Transform: AlbumArtTransform),
            (Page: CurrentlyPlayingPage.Lyrics, Grid: (FrameworkElement?)LyricsPageGrid, Transform: LyricsTransform)
        };

        foreach (var item in pages)
        {
            if (item.Grid == null || item.Transform == null) continue;
            item.Transform.BeginAnimation(TranslateTransform.XProperty, null);
            item.Transform.X = 0;
            item.Grid.CacheMode = null;
            item.Grid.Visibility = item.Page == page ? Visibility.Visible : Visibility.Collapsed;
            item.Grid.IsHitTestVisible = item.Page == page;
        }
        if (FullPlayerGrid != null) FullPlayerGrid.CacheMode = null;

        if (SmallAlbumArtBorder != null)
        {
            SmallAlbumArtBorder.BeginAnimation(OpacityProperty, null);
            bool isSmallArt = page != CurrentlyPlayingPage.AlbumArt;
            SmallAlbumArtBorder.Visibility = isSmallArt ? Visibility.Visible : Visibility.Collapsed;
            SmallAlbumArtBorder.Opacity = isSmallArt ? 1 : 0;
        }

        SetLyricsButtonsWithoutAnimation(page == CurrentlyPlayingPage.Lyrics);
        var visualizer = GetFpVisualizer();
        if (page == CurrentlyPlayingPage.Visualizer)
            visualizer?.ResumeRendering();
        else
            visualizer?.PauseRendering();
    }

    /// <summary>
    /// Ironclad post-transition reset: guarantees that ONLY <paramref name="activePage"/>
    /// is Visible with Transform.X == 0, and all other pages are Collapsed with X == 0.
    /// Called from the Completed handler of page-slide BeginAnimation, and also used
    /// as the emergency cleanup in SynchronizeFullPlayerPage.
    /// </summary>
    private void SettleFullPlayerPages(CurrentlyPlayingPage activePage)
    {
        var pages = new[]
        {
            (Page: CurrentlyPlayingPage.Visualizer, Grid: (FrameworkElement?)VisualizerPageGrid, Transform: VisualizerTransform),
            (Page: CurrentlyPlayingPage.AlbumArt, Grid: (FrameworkElement?)AlbumArtPageGrid, Transform: AlbumArtTransform),
            (Page: CurrentlyPlayingPage.Lyrics, Grid: (FrameworkElement?)LyricsPageGrid, Transform: LyricsTransform)
        };

        foreach (var item in pages)
        {
            if (item.Grid == null) continue;
            if (item.Transform != null)
            {
                item.Transform.BeginAnimation(TranslateTransform.XProperty, null);
                item.Transform.X = 0;
            }
            item.Grid.CacheMode = null;
            item.Grid.Visibility = item.Page == activePage ? Visibility.Visible : Visibility.Collapsed;
            item.Grid.IsHitTestVisible = item.Page == activePage;
        }

        // Manage visualizer rendering state
        var visualizer = GetFpVisualizer();
        if (activePage == CurrentlyPlayingPage.Visualizer)
            visualizer?.ResumeRendering();
        else
            visualizer?.PauseRendering();

        // Trigger lyrics auto-scroll ONLY after page transition has fully settled
        if (activePage == CurrentlyPlayingPage.Lyrics)
        {
            ViewModel?.RefreshLyricHighlight();
            ScrollLyricsToCurrent(immediate: true);
        }
        else
        {
            StopLyricsScroll();
        }
    }

    private bool _isFpVolumeDragging;
    private System.Windows.Threading.DispatcherTimer? _fpVolumeCollapseTimer;

    private void FpVolume_MouseEnter(object sender, MouseEventArgs e)
    {
        _fpVolumeCollapseTimer?.Stop();
        ExpandFpVolumeSlider();
    }

    private void FpVolume_MouseLeave(object sender, MouseEventArgs e) => ScheduleFpVolumeCollapse();

    private void FpVolume_DragStarted(object sender, System.Windows.Controls.Primitives.DragStartedEventArgs e)
    {
        _isFpVolumeDragging = true;
        _fpVolumeCollapseTimer?.Stop();
    }

    private void FpVolume_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _isFpVolumeDragging = false;
        if (!FpVolumeControl.IsMouseOver) ScheduleFpVolumeCollapse();
    }

    private void ScheduleFpVolumeCollapse()
    {
        _fpVolumeCollapseTimer ??= new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(90)
        };
        _fpVolumeCollapseTimer.Tick -= FpVolumeCollapseTimer_Tick;
        _fpVolumeCollapseTimer.Tick += FpVolumeCollapseTimer_Tick;
        _fpVolumeCollapseTimer.Stop();
        _fpVolumeCollapseTimer.Start();
    }

    private void FpVolumeCollapseTimer_Tick(object? sender, EventArgs e)
    {
        _fpVolumeCollapseTimer?.Stop();
        if (_isFpVolumeDragging || FpVolumeControl.IsMouseOver) return;
        CollapseFpVolumeSlider();
    }

    private void ExpandFpVolumeSlider()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var duration = TimeSpan.FromMilliseconds(200);
        FpVolumeSliderHost.BeginAnimation(FrameworkElement.WidthProperty,
            new DoubleAnimation(FpVolumeSliderHost.Width, 136, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
        FpVolumeSliderHost.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(FpVolumeSliderHost.Opacity, 1, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
        FpVolumeSliderTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(FpVolumeSliderTransform.X, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
    }

    private void CollapseFpVolumeSlider()
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var duration = TimeSpan.FromMilliseconds(180);
        FpVolumeSliderHost.BeginAnimation(FrameworkElement.WidthProperty,
            new DoubleAnimation(FpVolumeSliderHost.Width, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
        FpVolumeSliderHost.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(FpVolumeSliderHost.Opacity, 0, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
        FpVolumeSliderTransform.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(FpVolumeSliderTransform.X, -12, duration) { EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd }, HandoffBehavior.SnapshotAndReplace);
    }

    private void ResetFpVolumeSlider()
    {
        _isFpVolumeDragging = false;
        _fpVolumeCollapseTimer?.Stop();
        FpVolumeSliderHost.BeginAnimation(FrameworkElement.WidthProperty, null);
        FpVolumeSliderHost.BeginAnimation(UIElement.OpacityProperty, null);
        FpVolumeSliderTransform.BeginAnimation(TranslateTransform.XProperty, null);
        FpVolumeSliderHost.Width = 0;
        FpVolumeSliderHost.Opacity = 0;
        FpVolumeSliderTransform.X = -12;
    }

    private void SetFpVolumeForLyricsPage(bool lyrics)
    {
        if (lyrics)
        {
            ResetFpVolumeSlider();
            FpVolumeControl.Visibility = Visibility.Collapsed;
        }
        else
        {
            FpVolumeControl.Visibility = Visibility.Visible;
        }
    }

    private void SetLyricsButtonsWithoutAnimation(bool show)
    {
        SetFpVolumeForLyricsPage(show);
        double lyricsOpacity = show ? 1 : 0;
        if (FpLyricsTextBtn != null)
        {
            FpLyricsTextBtn.BeginAnimation(OpacityProperty, null);
            FpLyricsTextBtn.Opacity = lyricsOpacity;
            FpLyricsTextBtn.IsHitTestVisible = show;
        }
        if (FpLrcSearchBtn != null)
        {
            FpLrcSearchBtn.BeginAnimation(OpacityProperty, null);
            FpLrcSearchBtn.Opacity = lyricsOpacity;
            FpLrcSearchBtn.IsHitTestVisible = show;
        }
        if (FpSoundEffectsBtn != null)
        {
            FpSoundEffectsBtn.BeginAnimation(OpacityProperty, null);
            FpSoundEffectsBtn.Opacity = show ? 0 : 1;
        }
    }

    private System.Windows.Threading.DispatcherTimer? _resizeMarqueeTimer;
    private double _lyricsScrollFrom;
    private void AnimateLyricsButtons(bool show)
    {
        SetFpVolumeForLyricsPage(show);
        var fadeDur = TimeSpan.FromMilliseconds(240);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        double appear = show ? 1.0 : 0.0;
        double disappear = show ? 0.0 : 1.0;

        if (FpLyricsTextBtn != null)
        {
            FpLyricsTextBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(FpLyricsTextBtn.Opacity, appear, fadeDur) { EasingFunction = ease });
            FpLyricsTextBtn.IsHitTestVisible = show;
        }
        if (FpLrcSearchBtn != null)
        {
            FpLrcSearchBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(FpLrcSearchBtn.Opacity, appear, fadeDur) { EasingFunction = ease });
            FpLrcSearchBtn.IsHitTestVisible = show;
        }
        if (FpSoundEffectsBtn != null)
        {
            FpSoundEffectsBtn.BeginAnimation(OpacityProperty, new DoubleAnimation(FpSoundEffectsBtn.Opacity, disappear, fadeDur) { EasingFunction = ease });
        }
    }

    private void FpLyricsTextBtn_Click(object sender, RoutedEventArgs e)
    {
        ViewModel!.ShowLyricsSpeedPanel = false;
        ViewModel!.ShowLyricsSettings = !ViewModel!.ShowLyricsSettings;
        UpdateLyricsColorSwatches(ViewModel!.LyricsColor);
        AnimateLyricsSettingsPanel();
    }

    private void AnimateLyricsSettingsPanel()
    {
        if (LyricsSettingsBackdrop == null || LyricsSettingsPanel == null) return;
        var dur = TimeSpan.FromMilliseconds(340);
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        if (ViewModel?.ShowLyricsSettings == true)
        {
            LyricsSettingsBackdrop.Visibility = Visibility.Visible;
            LyricsSettingsPanel.Visibility = Visibility.Visible;
            LyricsSettingsTransform.Y = 300;
            LyricsSettingsPanel.Opacity = 0;
            LyricsSettingsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
            LyricsSettingsTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(300, 0, dur) { EasingFunction = ease });
        }
        else
        {
            var animOut = new DoubleAnimation(0, 300, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            var fadeOut = new DoubleAnimation(1, 0, dur) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
            fadeOut.Completed += (_, _) => { LyricsSettingsPanel.Visibility = Visibility.Collapsed; LyricsSettingsBackdrop.Visibility = Visibility.Collapsed; };
            LyricsSettingsPanel.BeginAnimation(OpacityProperty, fadeOut);
            LyricsSettingsTransform.BeginAnimation(TranslateTransform.YProperty, animOut);
        }
    }

    private void LyricsSettingsBackdrop_Click(object sender, MouseButtonEventArgs e)
    {
    }

    private void LyricsSettingsPanel_MouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void LyricsSpeedAdjust_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && ViewModel != null)
        {
            if (double.TryParse(tag, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var delta))
                ViewModel.LyricsSpeedOffset = Math.Round(ViewModel.LyricsSpeedOffset + delta, 1);
        }
    }

    private void LyricsSpeedUndo_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel != null) ViewModel.LyricsSpeedOffset = 0;
    }

    private void LyricsSpeedClose_Click(object sender, RoutedEventArgs e)
    {
        ViewModel!.ShowLyricsSpeedPanel = false;
        if (LyricsSpeedPanel == null) return;
        var dur = TimeSpan.FromMilliseconds(250);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
        fadeOut.Completed += (_, _) => LyricsSpeedPanel.Visibility = Visibility.Collapsed;
        LyricsSpeedPanel.BeginAnimation(OpacityProperty, fadeOut);
        LyricsSpeedTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0.85, dur) { EasingFunction = ease });
        LyricsSpeedTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, 0.85, dur) { EasingFunction = ease });
    }

    private void LyricsColor_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border { Tag: string color } && ViewModel != null)
        {
            ViewModel.LyricsColor = color;
            UpdateLyricsColorSwatches(color);
        }
    }

    private void LyricsDesktopToggle_Click(object sender, MouseButtonEventArgs e)
    {
        if (ViewModel == null) return;
        ViewModel.DesktopLyricsToggle = !ViewModel.DesktopLyricsToggle;
        UpdateDesktopLyricsToggle();
    }

    private void UpdateDesktopLyricsToggle()
    {
        if (DesktopLyricsToggleDot == null || ViewModel == null) return;
        DesktopLyricsToggleDot.HorizontalAlignment = ViewModel.DesktopLyricsToggle ? HorizontalAlignment.Right : HorizontalAlignment.Left;
    }

    private void LyricsSpeedOpen_Click(object sender, MouseButtonEventArgs e)
    {
        ViewModel!.ShowLyricsSettings = false;
        AnimateLyricsSettingsPanel();
        ViewModel!.ShowLyricsSpeedPanel = true;
        if (LyricsSpeedPanel == null) return;
        LyricsSpeedPanel.Visibility = Visibility.Visible;
        LyricsSpeedPanel.Opacity = 0;
        LyricsSpeedTransform.ScaleX = 0.85;
        LyricsSpeedTransform.ScaleY = 0.85;
        var dur = TimeSpan.FromMilliseconds(250);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        LyricsSpeedPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        LyricsSpeedTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, 1, dur) { EasingFunction = ease });
        LyricsSpeedTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.85, 1, dur) { EasingFunction = ease });
    }

    private void FpLrcSearchBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowRelatedLyricsPopup();
    }

    private void ShowRelatedLyricsPopup()
    {
        if (RelatedLyricsPopup == null) return;
        RelatedLyricsPopup.Visibility = Visibility.Visible;
        RelatedLyricsPopup.Opacity = 0;
        RelatedLyricsTransform.ScaleX = 0.85;
        RelatedLyricsTransform.ScaleY = 0.85;
        var dur = TimeSpan.FromMilliseconds(220);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        RelatedLyricsPopup.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        RelatedLyricsTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.85, 1, dur) { EasingFunction = ease });
        RelatedLyricsTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.85, 1, dur) { EasingFunction = ease });
    }

    private void HideRelatedLyricsPopup()
    {
        if (RelatedLyricsPopup == null || RelatedLyricsPopup.Visibility != Visibility.Visible) return;
        var dur = TimeSpan.FromMilliseconds(180);
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var fadeOut = new DoubleAnimation(1, 0, dur) { EasingFunction = ease };
        var scaleX = new DoubleAnimation(1, 0.85, dur) { EasingFunction = ease };
        var scaleY = new DoubleAnimation(1, 0.85, dur) { EasingFunction = ease };
        fadeOut.Completed += (_, _) => RelatedLyricsPopup.Visibility = Visibility.Collapsed;
        RelatedLyricsPopup.BeginAnimation(OpacityProperty, fadeOut);
        RelatedLyricsTransform.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        RelatedLyricsTransform.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
    }

    private void RelatedLyricsBackdrop_Click(object sender, MouseButtonEventArgs e) => HideRelatedLyricsPopup();

    private void RelatedLyricsEdit_Click(object sender, RoutedEventArgs e)
    {
        HideRelatedLyricsPopup();
        // Stay on the FullPlayer: the editor is an in-player overlay.
        ViewModel?.OpenLrcEditCommand.Execute(null);
    }

    private void LrcEditBackdrop_Click(object sender, MouseButtonEventArgs e)
        => ViewModel?.CancelLrcEditCommand.Execute(null);

    private void RelatedLyricsOnline_Click(object sender, RoutedEventArgs e)
    {
        var query = RelatedLyricsTrackName?.Text?.Trim();
        HideRelatedLyricsPopup();
        if (!string.IsNullOrWhiteSpace(query))
        {
            var url = $"https://www.google.com/search?q={Uri.EscapeDataString(query + " lyrics")}";
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
        }
    }

    private void RelatedLyricsLocal_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel?.CurrentTrack is not { FilePath: { Length: > 0 } trackPath }) return;

        // Native Windows picker, like WinUI 3. Stay in FullPlayer: no
        // navigation, no player teardown.
        string? folder = System.IO.Path.GetDirectoryName(trackPath);
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select lyrics file",
            Filter = "LRC Files (*.lrc)|*.lrc|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            InitialDirectory = !string.IsNullOrEmpty(folder) && System.IO.Directory.Exists(folder)
                ? folder
                : Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)
        };

        if (dialog.ShowDialog() != true) return; // Cancel: player + lyrics untouched

        HideRelatedLyricsPopup();
        // Same attach path the removed BROWSE LYRICS page used: bind the
        // chosen .lrc to the current track and reload the active lyrics.
        ViewModel.BindLyricFileCommand.Execute(dialog.FileName);
    }

    private double _lyricsScrollTo;
    private DateTime _lyricsScrollStart;
    private static readonly TimeSpan LyricsScrollDuration = TimeSpan.FromMilliseconds(200);
    private bool _lyricsScrollProgrammatic;
    private System.Windows.Threading.DispatcherTimer? _lyricsUserScrollPause;

    private void LyricsScrollViewer_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_lyricsScrollProgrammatic) return;

        // Single reused timer (created in the constructor) â€” no per-event allocation.
        _lyricsUserScrollPause?.Stop();
        _lyricsUserScrollPause?.Start();
    }

    // Driven from the rendering loop; returns false once the glide is complete.
    private bool AdvanceLyricsScroll()
    {
        if (!CanAutoScrollLyrics || LyricsScrollViewer == null) return false;

        var elapsed = DateTime.UtcNow - _lyricsScrollStart;
        var t = Math.Min(1.0, elapsed.TotalMilliseconds / LyricsScrollDuration.TotalMilliseconds);
        var eased = t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3) / 2.0;
        _lyricsScrollProgrammatic = true;
        LyricsScrollViewer.ScrollToVerticalOffset(_lyricsScrollFrom + (_lyricsScrollTo - _lyricsScrollFrom) * eased);
        _lyricsScrollProgrammatic = false;
        return t < 1.0;
    }

    private void UpdateLyricsPadding()
    {
        if (LyricsScrollViewer == null || LyricsStack == null) return;
        var h = LyricsScrollViewer.ActualHeight;
        if (h <= 0) return;
        var pad = h / 2.0;
        LyricsStack.Margin = new Thickness(0, pad, 0, pad);
    }

    private int _lyricsScrollRetryCount;
    private bool _scrollLyricsQueued;
    // Coalesces bursted lyrics-scroll requests (page change, reopen, lyric index
    // change) so they all collapse into one glide instead of rebuilding/restarting
    // the animation repeatedly.
    private void QueueScrollLyricsToCurrent()
    {
        if (_scrollLyricsQueued) return;
        _scrollLyricsQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _scrollLyricsQueued = false;
            ScrollLyricsToCurrent();
        }));
    }

    private void ScrollLyricsToCurrent(bool immediate = false)
    {
        var vm = ViewModel;
        if (!CanAutoScrollLyrics || vm == null || LyricsList == null || LyricsScrollViewer == null) return;
        if (LyricsList.Items.Count == 0) return;

        var idx = vm.CurrentLyricIndex;

        void ApplyScroll()
        {
            if (!CanAutoScrollLyrics) return;
            if (LyricsScrollViewer.ActualHeight <= 0)
            {
                if (_lyricsScrollRetryCount < 5)
                {
                    _lyricsScrollRetryCount++;
                    var retryTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
                    retryTimer.Tick += (_, _) => { retryTimer.Stop(); ScrollLyricsToCurrent(immediate); };
                    retryTimer.Start();
                }
                return;
            }
            _lyricsScrollRetryCount = 0;

            UpdateLyricsPadding();

            double targetOffset = 0.0;
            if (idx >= 0 && idx < LyricsList.Items.Count)
            {
                var container = LyricsList.ItemContainerGenerator.ContainerFromIndex(idx) as FrameworkElement;
                if (container == null)
                {
                    if (LyricsList.ItemContainerGenerator.Status != System.Windows.Controls.Primitives.GeneratorStatus.ContainersGenerated)
                    {
                        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() => ScrollLyricsToCurrent(immediate)));
                    }
                    return;
                }

                var containerTop = container.TranslatePoint(new Point(0, 0), LyricsScrollViewer);
                var containerHeight = container.ActualHeight;
                var visibleHeight = LyricsScrollViewer.ActualHeight;

                targetOffset = LyricsScrollViewer.VerticalOffset + containerTop.Y + containerHeight / 2.0 - visibleHeight / 2.0;
                targetOffset = Math.Max(0, targetOffset);
            }

            if (immediate)
            {
                StopLyricsScroll();
                _lyricsScrollProgrammatic = true;
                LyricsScrollViewer.ScrollToVerticalOffset(targetOffset);
                _lyricsScrollProgrammatic = false;
                return;
            }

            _lyricsScrollFrom = LyricsScrollViewer.VerticalOffset;
            _lyricsScrollTo = targetOffset;
            _lyricsScrollStart = DateTime.UtcNow;

            if (Math.Abs(_lyricsScrollFrom - _lyricsScrollTo) < 0.5) return;

            _lyricsScrollActive = true;
            EnsurePerfRenderActive();
        }

        if (immediate && LyricsScrollViewer.ActualHeight > 0)
        {
            LyricsScrollViewer.UpdateLayout();
            ApplyScroll();
        }
        else
        {
            Dispatcher.BeginInvoke(new Action(ApplyScroll));
        }
    }

    // Hidden Lyrics scrolls still call ScrollToVerticalOffset and can trigger layout.
    private bool CanAutoScrollLyrics =>
        ViewModel?.ShowFullPlayer == true &&
        ViewModel.CurrentlyPlayingPage == CurrentlyPlayingPage.Lyrics &&
        FullPlayerGrid?.Visibility == Visibility.Visible &&
        LyricsPageGrid?.Visibility == Visibility.Visible;

    private void StopLyricsScroll()
    {
        if (!_lyricsScrollActive) return;
        _lyricsScrollActive = false;
        UpdatePerfRenderAfterMarqueeStop();
    }

    private static void ClearAnimations(FrameworkElement? element)
    {
        if (element?.RenderTransform is TranslateTransform transform)
            transform.BeginAnimation(TranslateTransform.XProperty, null);
    }

    private void AnimateSearchBar()
    {
        var vm = ViewModel;
        if (vm == null) return;

        var dur = TimeSpan.FromMilliseconds(200);
        var ease = new System.Windows.Media.Animation.QuarticEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };

        var allBorders = new Border?[] { SearchBarBorder, RecentSearchBarBorder, RecentAddSearchBarBorder, MostPlayedSearchBarBorder, FavoritesSearchBarBorder, FolderDetailSearchBarBorder };
        var allBoxes = new FrameworkElement?[] { SearchBox, RecentSearchBox, RecentAddSearchBox, MostPlayedSearchBox, FavoritesSearchBox, FolderDetailSearchBox };

        if (vm.IsSearching)
        {
            int idx = vm.CurrentView switch
            {
                "recent" => 1,
                "recent_add" => 2,
                "most_played" => 3,
                "favorites" => 4,
                "folder_detail" => 5,
                _ => 0
            };
            for (int i = 0; i < allBorders.Length; i++)
            {
                var b = allBorders[i];
                if (b == null) continue;
                if (i == idx)
                {
                    b.BeginAnimation(OpacityProperty, null);
                    b.BeginAnimation(MaxHeightProperty, null);
                    b.Visibility = Visibility.Visible;
                    var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(0, 1, dur) { EasingFunction = ease };
                    var grow = new System.Windows.Media.Animation.DoubleAnimation(0, 50, dur) { EasingFunction = ease };
                    b.BeginAnimation(OpacityProperty, fadeIn);
                    b.BeginAnimation(MaxHeightProperty, grow);
                    allBoxes[i]?.Focus();
                }
                else
                {
                    b.Visibility = Visibility.Collapsed;
                    b.Opacity = 0;
                    b.MaxHeight = 0;
                    b.BeginAnimation(OpacityProperty, null);
                    b.BeginAnimation(MaxHeightProperty, null);
                }
            }
        }
        else
        {
            foreach (var b in allBorders)
            {
                if (b == null || b.Visibility == Visibility.Collapsed) continue;
                b.BeginAnimation(OpacityProperty, null);
                b.BeginAnimation(MaxHeightProperty, null);
                var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1, 0, dur) { EasingFunction = ease };
                var shrink = new System.Windows.Media.Animation.DoubleAnimation(50, 0, dur) { EasingFunction = ease };
                var captured = b;
                fadeOut.Completed += (_, _) => { captured.Visibility = Visibility.Collapsed; };
                b.BeginAnimation(OpacityProperty, fadeOut);
                b.BeginAnimation(MaxHeightProperty, shrink);
            }
            foreach (var b in allBorders)
            {
                if (b == null) continue;
                b.BeginAnimation(OpacityProperty, null);
                b.BeginAnimation(MaxHeightProperty, null);
                b.Visibility = Visibility.Collapsed;
                b.Opacity = 0;
                b.MaxHeight = 0;
            }
        }
    }

    private static AudioVisualizerControl? FindVisualizerControl(DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is AudioVisualizerControl viz) return viz;
            var found = FindVisualizerControl(child);
            if (found != null) return found;
        }
        return null;
    }

    private void OnViewModelTrackChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CurrentTrack) && ViewModel?.CurrentTrack != null)
        {
            var track = ViewModel.CurrentTrack;
            _trayService?.UpdateTooltip($"{track.Title} - {track.Artist}");
            if (Visibility == Visibility.Visible) return;
            _trayService?.ShowBalloon("Now Playing", $"{track.Title} - {track.Artist}");
        }
    }

    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".mp3", ".wav", ".flac", ".m4a", ".ogg", ".wma", ".opus", ".aiff", ".ape", ".ac3" };

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null && files.Any(f => SupportedExtensions.Contains(Path.GetExtension(f))))
                e.Effects = DragDropEffects.Copy;
        }
        e.Handled = true;
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        var files = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (files == null) return;

        var audioFiles = files.Where(f => SupportedExtensions.Contains(Path.GetExtension(f))).ToList();
        if (audioFiles.Count == 0) return;

        if (audioFiles.Count == 1)
            ViewModel?.PlayFileCommand.Execute(audioFiles[0]);
        else
            ViewModel?.PlayFilesCommand.Execute(audioFiles);

        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void OpenFile(string filePath)
    {
        if (!File.Exists(filePath)) return;
        if (!SupportedExtensions.Contains(Path.GetExtension(filePath))) return;
        ViewModel?.PlayFileCommand.Execute(filePath);
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private double _marqueeOffset;
    private double _marqueeSingleTextWidth;
    private double _marqueePauseRemainingMs;
    private const double MarqueeSpeed = 40;

    private void StartMiniTitleMarquee()
    {
        if (FullPlayerGrid?.Visibility == Visibility.Visible) return;
        StopMiniTitleMarquee();
        if (MiniTitleTransform != null) MiniTitleTransform.X = 0;

        if (MiniTitleText == null || MiniTitleCanvas == null || MiniTitleBorder == null) return;

        MiniTitleText.UpdateLayout();
        double textWidth = MiniTitleText.ActualWidth;
        double containerWidth = MiniTitleBorder.ActualWidth;

        if (textWidth <= 0 || containerWidth <= 0) return;

        MiniTitleCanvas.Height = MiniTitleText.ActualHeight;
        Canvas.SetLeft(MiniTitleTextCopy, textWidth + 60);

        if (textWidth <= containerWidth + 2)
        {
            MiniTitleTextCopy.Visibility = Visibility.Collapsed;
            return;
        }

        MiniTitleTextCopy.Visibility = Visibility.Visible;
        _marqueeSingleTextWidth = textWidth;
        _marqueeOffset = 0;
        _marqueePauseRemainingMs = MarqueePauseMs;
        _miniMarqueeActive = true;
        EnsurePerfRenderActive();
    }

    private void StopMiniTitleMarquee()
    {
        _miniMarqueeActive = false;
        UpdatePerfRenderAfterMarqueeStop();
        if (MiniTitleTransform != null) MiniTitleTransform.X = 0;
        if (MiniTitleTextCopy != null) MiniTitleTextCopy.Visibility = Visibility.Collapsed;
    }

    private void PauseMiniTitleMarquee()
    {
        _miniMarqueeActive = false;
        UpdatePerfRenderAfterMarqueeStop();
    }

    private double _fpMarqueeOffset;
    private double _fpMarqueeSingleTextWidth;
    private double _fpMarqueePauseRemainingMs;

    private void StartFpTitleMarquee()
    {
        if (_fullPlayerTransitionInProgress) return;
        StopFpTitleMarquee();
        if (FpTitleTransform != null) FpTitleTransform.X = 0;

        if (FpTitleText == null || FpTitleCanvas == null || FpTitleBorder == null) return;

        // Ensure the title is visible even before the marquee starts: on the first
        // entry the canvas height is 0 (it is only ever set inside this method),
        // which clips the title to nothing until the animation finishes.
        if (FpTitleCanvas.Height <= 0 && FpTitleText.ActualHeight > 0)
            FpTitleCanvas.Height = FpTitleText.ActualHeight;
        if (FpTitleText.ActualWidth <= 0)
        {
            FpTitleText.UpdateLayout();
        }
        double textWidth = FpTitleText.ActualWidth;
        double containerWidth = FpTitleBorder.ActualWidth;

        if (textWidth <= 0 || containerWidth <= 0) return;

        FpTitleCanvas.Height = FpTitleText.ActualHeight;
        Canvas.SetLeft(FpTitleTextCopy, textWidth + 60);

        if (textWidth <= containerWidth + 2)
        {
            FpTitleTextCopy.Visibility = Visibility.Collapsed;
            return;
        }

        FpTitleTextCopy.Visibility = Visibility.Visible;
        _fpMarqueeSingleTextWidth = textWidth;
        _fpMarqueeOffset = 0;
        _fpMarqueePauseRemainingMs = MarqueePauseMs;
        _fpMarqueeActive = true;
        EnsurePerfRenderActive();
    }

    private void UpdatePerfRenderAfterMarqueeStop()
    {
        if (!_miniMarqueeActive && !_fpMarqueeActive && !_lyricsScrollActive && !_queueAutoScrollActive)
            StopPerfRender();
    }

    private void StopFpTitleMarquee()
    {
        _fpMarqueeActive = false;
        UpdatePerfRenderAfterMarqueeStop();
        if (FpTitleTransform != null) FpTitleTransform.X = 0;
        if (FpTitleTextCopy != null) FpTitleTextCopy.Visibility = Visibility.Collapsed;
    }

    private static void CountVisuals(System.Windows.DependencyObject node, ref int total, ref int scrollable)
    {
        if (node == null) return;
        total++;
        if (node is System.Windows.Controls.ScrollViewer sv && sv.ScrollableHeight > 0)
            scrollable++;
        if (node is System.Windows.Controls.Panel || node is System.Windows.Controls.ContentPresenter)
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                CountVisuals(System.Windows.Media.VisualTreeHelper.GetChild(node, i), ref total, ref scrollable);
        }
    }

    private static T? FindDescendant<T>(System.Windows.DependencyObject? start) where T : System.Windows.DependencyObject
    {
        if (start == null) return null;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(start); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(start, i);
            if (child is T match) return match;
            var deep = FindDescendant<T>(child);
            if (deep != null) return deep;
        }
        return null;
    }
}
}

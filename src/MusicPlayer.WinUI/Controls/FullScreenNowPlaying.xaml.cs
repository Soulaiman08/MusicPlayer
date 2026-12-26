using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using MusicPlayer.Lyrics;
using MusicPlayer.Models;
using MusicPlayer.ViewModels;
using MusicPlayer.WinUI.Appearance;
using Windows.Foundation;

namespace MusicPlayer.WinUI.Controls;

public sealed partial class FullScreenNowPlaying : UserControl
{
    private enum NowPlayingMode { Visualizer = -1, CoverArt = 0, Lyrics = 1 }

    private PlayerViewModel? _player;
    private bool _isOpen;
    private Storyboard? _visibilityTransitionStoryboard;
    private bool _playerSubscriptionsAttached;
    private bool _isSeeking;
    private NowPlayingMode _mode = NowPlayingMode.CoverArt;
    private long _modeAnimationGeneration;
    private Point? _swipeStart;
    private bool _swipeHandled;
    private DateTime _lastWheelSwipe = DateTime.MinValue;
    private int _lyricsFontSize = 26;
    private string _lyricsColor = "#FFF0C040";
    private string _lyricsFontStyle = "Normal";
    private readonly SpeakerIconAnimator _speakerIconAnimator;
    private bool _isPointerOverFpVolume;
    private bool _isFpVolumeDragging;
    private bool _isSyncingFpVolume;
    private Microsoft.UI.Xaml.DispatcherTimer? _fpVolumeCollapseTimer;

    public PlayerViewModel Player { get; private set; } = null!;
    public Border Surface => Overlay;
    public Image Artwork => NowPlayingArtwork;
    public void SetArtwork(Microsoft.UI.Xaml.Media.Imaging.BitmapImage? image)
    {
        NowPlayingArtwork.Source = image;
        // Rounded background instead of a child Image: the Border clips its
        // own Background to CornerRadius, so the artwork corners stay smooth.
        MiniArtworkFrame.Background = image is null
            ? new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF))
            : new Microsoft.UI.Xaml.Media.ImageBrush { ImageSource = image, Stretch = Microsoft.UI.Xaml.Media.Stretch.UniformToFill };
        MiniArtworkPlaceholder.Visibility = image is null ? Visibility.Visible : Visibility.Collapsed;
    }
    public Button ToggleButton => NowPlayingToggleButton;
    public bool IsOpen => _isOpen;
    public Button BackButton => FullPlayerBackButton;
    public Button QueueButton => NowPlayingQueueButton;
    public FrameworkElement SoundEffectsAnchor => SoundEffectsButton;
    public FrameworkElement EqualizerAnchor => EqualizerButton;

    public event RoutedEventHandler? PreviousRequested;
    public event RoutedEventHandler? PlayPauseRequested;
    public event RoutedEventHandler? NextRequested;
    public event RoutedEventHandler? QueueRequested;
    public event RoutedEventHandler? FavoriteRequested;
    public event RoutedEventHandler? PlaybackModeRequested;
    public event RoutedEventHandler? SoundEffectsRequested;
    public event RoutedEventHandler? SpeedPitchRequested;
    public event RoutedEventHandler? EqualizerRequested;
    public event RoutedEventHandler? LyricsStyleRequested;
    public event RoutedEventHandler? RelatedLyricsRequested;
    public event RoutedEventHandler? MoreActionsRequested;
    public event RoutedEventHandler? VolumeMuteRequested;
    public event Action<bool>? OpenStateChanged;
    public event Action<bool>? VisibilityTransitionCompleted;

    public FullScreenNowPlaying()
    {
        InitializeComponent();
        NowPlayingSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Seek_PointerPressed), true);
        NowPlayingSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(Seek_PointerReleased), true);
        NowPlayingSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(Seek_PointerCaptureLost), true);
        NowPlayingSeekSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(Seek_PointerCanceled), true);
        NowPlayingSeekSlider.ValueChanged += Seek_ValueChanged;
        AdaptiveSliderContrast.Apply(NowPlayingSeekSlider, 0.035, 0, 0);
        _speakerIconAnimator = new SpeakerIconAnimator(FullPlayerSpeakerBodyPath, FullPlayerSpeakerWave1Path, FullPlayerSpeakerWave2Path, FullPlayerSpeakerMutePath);
        VolumeSliderInteraction.Attach(FpVolumeSlider);
        AdaptiveSliderContrast.Apply(FpVolumeSlider, 0.18, 0.20, 0);
        FpVolumeSlider.ValueChanged += FpVolumeSlider_ValueChanged;
        FpVolumeSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(FpVolumeSlider_PointerPressed), true);
        FpVolumeSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(FpVolumeSlider_PointerReleased), true);
        FpVolumeSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(FpVolumeSlider_PointerReleased), true);
        FpVolumeSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(FpVolumeSlider_PointerReleased), true);
        Loaded += (_, _) =>
        {
            AttachPlayerSubscriptions();
            UpdatePlayerSnapshot();
            SelectMode(_mode, animate: false);
        };
        Unloaded += (_, _) =>
        {
            DetachPlayerSubscriptions();
            Visualizer.SetActive(false);
        };
    }

    public void UpdateAdaptiveSliderContrast(double dimAlpha, double blur)
        => AdaptiveSliderContrast.Apply(NowPlayingSeekSlider, 0.035, dimAlpha, blur);

    public void SetPlayer(PlayerViewModel player)
    {
        DetachPlayerSubscriptions();

        _player = player;
        Player = player;
        DataContext = player;
        Bindings.Update();
        AttachPlayerSubscriptions();
        UpdatePlayerSnapshot();
        ApplyLyricsPresentation();
    }

    private void AttachPlayerSubscriptions()
    {
        if (_playerSubscriptionsAttached || !IsLoaded || _player is null) return;
        _playerSubscriptionsAttached = true;
        _player.PropertyChanged += Player_PropertyChanged;
        _player.Lyrics.CollectionChanged += Lyrics_CollectionChanged;
    }

    private void DetachPlayerSubscriptions()
    {
        if (!_playerSubscriptionsAttached || _player is null) return;
        _playerSubscriptionsAttached = false;
        _player.PropertyChanged -= Player_PropertyChanged;
        _player.Lyrics.CollectionChanged -= Lyrics_CollectionChanged;
    }

    public void Toggle()
    {
        if (_isOpen) Close(); else Open();
    }

    public void Open()
    {
        if (_isOpen) return;
        bool wasHidden = Visibility != Visibility.Visible || Overlay.Visibility != Visibility.Visible;
        _isSeeking = false;
        UpdatePlayerSnapshot();
        _isOpen = true;
        Visibility = Visibility.Visible;
        Overlay.Visibility = Visibility.Visible;
        NowPlayingTitleMarquee.IsMarqueeActive = true;
        OpenStateChanged?.Invoke(true);
        Overlay.Opacity = 1;
        if (wasHidden)
        {
            OverlayTransform.Y = Math.Max(ActualHeight, 480);
        }
        BeginVisibilityTransition(opening: true);
        Focus(FocusState.Programmatic);
        if (_mode == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
    }

    public void Close()
    {
        if (!_isOpen) return;
        _isOpen = false;
        NowPlayingTitleMarquee.IsMarqueeActive = false;
        OpenStateChanged?.Invoke(false);
        Visualizer.SetActive(false);
        BeginVisibilityTransition(opening: false);
    }

    private void BeginVisibilityTransition(bool opening)
    {
        _visibilityTransitionStoryboard?.Stop();
        double targetY = opening ? 0 : Math.Max(ActualHeight, 480);
        var storyboard = new Storyboard();
        var slide = new DoubleAnimation
        {
            From = OverlayTransform.Y,
            To = targetY,
            Duration = TimeSpan.FromMilliseconds(300),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        storyboard.Children.Add(slide);
        Storyboard.SetTarget(slide, OverlayTransform);
        Storyboard.SetTargetProperty(slide, nameof(TranslateTransform.Y));
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_visibilityTransitionStoryboard, storyboard) || _isOpen != opening) return;
            storyboard.Stop();
            _visibilityTransitionStoryboard = null;
            OverlayTransform.Y = targetY;
            Overlay.Opacity = 1;

            if (opening)
            {
                Visualizer.SetActive(_mode == NowPlayingMode.Visualizer);
                if (_mode == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
            }
            else
            {
                Overlay.Visibility = Visibility.Collapsed;
                Visibility = Visibility.Collapsed;
                OverlayTransform.Y = 0;
            }
            VisibilityTransitionCompleted?.Invoke(opening);
        };
        _visibilityTransitionStoryboard = storyboard;
        storyboard.Begin();
    }

    private void Animate(DependencyObject target, string property, double from, double to, int durationMs, Action? completed)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EnableDependentAnimation = true,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        storyboard.Completed += (_, _) =>
        {
            storyboard.Stop();
            if (target is TranslateTransform transform)
            {
                if (property == nameof(TranslateTransform.X)) transform.X = to;
                else if (property == nameof(TranslateTransform.Y)) transform.Y = to;
            }
            else if (target is UIElement element && property == nameof(UIElement.Opacity)
                && element is FrameworkElement frameworkElement)
            {
                frameworkElement.Opacity = to;
            }
            completed?.Invoke();
        };
        storyboard.Begin();
    }

    private void SelectMode(NowPlayingMode next, bool animate)
    {
        // Entering the lyrics page always re-centers once, even if the active
        // line has not changed since the last time it was shown.
        if (next == NowPlayingMode.Lyrics) _lastLyricScrollIndex = -1;
        if (_mode == next && ((FrameworkElement)GetPage(next)).Visibility == Visibility.Visible)
        {
            Visualizer.SetActive(_isOpen && next == NowPlayingMode.Visualizer);
            UpdateModeButtons();
            if (next == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
            return;
        }

        var oldMode = _mode;
        _mode = next;
        UpdateModeButtons();
        Visualizer.SetActive(_isOpen && next == NowPlayingMode.Visualizer);
        var outgoing = GetPage(oldMode);
        var incoming = GetPage(next);
        if (!animate || !_isOpen || SlideHost.ActualWidth <= 0 || outgoing.Visibility != Visibility.Visible)
        {
            outgoing.Visibility = Visibility.Collapsed;
            ResetPageTransform(oldMode);
            incoming.Visibility = Visibility.Visible;
            ResetPageTransform(next);
            if (next == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
            return;
        }

        double width = SlideHost.ActualWidth;
        bool movingRight = (int)next > (int)oldMode;
        var outgoingTransform = GetPageTransform(oldMode);
        var incomingTransform = GetPageTransform(next);
        incomingTransform.X = movingRight ? width : -width;
        incoming.Visibility = Visibility.Visible;
        outgoing.IsHitTestVisible = false;
        incoming.IsHitTestVisible = true;
        long generation = ++_modeAnimationGeneration;
        if (next == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
        Animate(outgoingTransform, nameof(TranslateTransform.X), outgoingTransform.X, movingRight ? -width : width, 220,
            () =>
            {
                if (generation != _modeAnimationGeneration) return;
                outgoing.Visibility = Visibility.Collapsed;
                ResetPageTransform(oldMode);
                incoming.IsHitTestVisible = true;
            });
        Animate(incomingTransform, nameof(TranslateTransform.X), incomingTransform.X, 0, 220, null);
    }

    private UIElement GetPage(NowPlayingMode mode) => mode switch
    {
        NowPlayingMode.Visualizer => VisualizerPage,
        NowPlayingMode.Lyrics => LyricsPage,
        _ => CoverPage
    };

    private TranslateTransform GetPageTransform(NowPlayingMode mode) => mode switch
    {
        NowPlayingMode.Visualizer => VisualizerTransform,
        NowPlayingMode.Lyrics => LyricsTransform,
        _ => CoverTransform
    };

    private void ResetPageTransform(NowPlayingMode mode)
    {
        var transform = GetPageTransform(mode);
        transform.X = 0;
    }

    private void UpdateModeButtons()
    {
        VisualizerDot.Opacity = _mode == NowPlayingMode.Visualizer ? 1 : 0.35;
        CoverDot.Opacity = _mode == NowPlayingMode.CoverArt ? 1 : 0.35;
        LyricsDot.Opacity = _mode == NowPlayingMode.Lyrics ? 1 : 0.35;
        MiniArtworkFrame.Visibility = _mode == NowPlayingMode.CoverArt ? Visibility.Collapsed : Visibility.Visible;
        LyricsStyleButton.Visibility = _mode == NowPlayingMode.Lyrics ? Visibility.Visible : Visibility.Collapsed;
        if (_mode == NowPlayingMode.Lyrics)
        {
            ResetFpVolumeSlider();
            FullPlayerVolumeControl.Visibility = Visibility.Collapsed;
        }
        else
        {
            FullPlayerVolumeControl.Visibility = Visibility.Visible;
        }
        SoundEffectsButton.Visibility = _mode == NowPlayingMode.Lyrics ? Visibility.Collapsed : Visibility.Visible;
        LyricsSearchButton.Visibility = _mode == NowPlayingMode.Lyrics ? Visibility.Visible : Visibility.Collapsed;
    }

    private void DotVisualizer_Tapped(object sender, TappedRoutedEventArgs e) => SelectMode(NowPlayingMode.Visualizer, animate: true);
    private void DotCover_Tapped(object sender, TappedRoutedEventArgs e) => SelectMode(NowPlayingMode.CoverArt, animate: true);
    private void DotLyrics_Tapped(object sender, TappedRoutedEventArgs e) => SelectMode(NowPlayingMode.Lyrics, animate: true);

    private void SlideHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _swipeHandled = false;
        _swipeStart = e.GetCurrentPoint(SlideHost).Position;
    }

    private void SlideHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_swipeStart is not Point start || _swipeHandled) return;
        double dx = e.GetCurrentPoint(SlideHost).Position.X - start.X;
        if (Math.Abs(dx) > 28)
        {
            _swipeHandled = true;
            SelectMode((NowPlayingMode)Math.Clamp((int)_mode + (dx < 0 ? 1 : -1), -1, 1), animate: true);
        }
    }

    private void SlideHost_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_mode == NowPlayingMode.Lyrics && _player is { Lyrics.Count: > 0 }) return;
        int delta = e.GetCurrentPoint(SlideHost).Properties.MouseWheelDelta;
        if (Math.Abs(delta) < 25) return;
        if ((DateTime.Now - _lastWheelSwipe).TotalMilliseconds < 300) return;
        _lastWheelSwipe = DateTime.Now;
        SelectMode((NowPlayingMode)Math.Clamp((int)_mode + (delta > 0 ? 1 : -1), -1, 1), animate: true);
        e.Handled = true;
    }

    private void SlideHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_swipeStart is not Point start) return;
        _swipeStart = null;
        if (_swipeHandled)
        {
            _swipeHandled = false;
            return;
        }
        Point end = e.GetCurrentPoint(SlideHost).Position;
        double dx = end.X - start.X;
        if (Math.Abs(dx) < 60 || Math.Abs(dx) < Math.Abs(end.Y - start.Y) * 1.25) return;
        SelectMode((NowPlayingMode)Math.Clamp((int)_mode + (dx < 0 ? 1 : -1), -1, 1), animate: true);
    }

    private void Player_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(PlayerViewModel.IsPlaying) or nameof(PlayerViewModel.IsCurrentFavorite)
            or nameof(PlayerViewModel.PlayMode) or nameof(PlayerViewModel.PositionSeconds)
            or nameof(PlayerViewModel.DurationSeconds) or nameof(PlayerViewModel.PositionText)
            or nameof(PlayerViewModel.DurationText) or nameof(PlayerViewModel.Volume) or nameof(PlayerViewModel.IsMuted) or nameof(PlayerViewModel.PlaybackSpeed) or nameof(PlayerViewModel.Pitch))
        {
            if (DispatcherQueue.HasThreadAccess) UpdatePlayerSnapshot();
            else DispatcherQueue.TryEnqueue(UpdatePlayerSnapshot);
        }
        if (e.PropertyName == nameof(PlayerViewModel.CurrentLyricIndex))
        {
            ApplyLyricsPresentation();
            if (_mode == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
        }
        if (e.PropertyName == nameof(PlayerViewModel.HasLyrics)) UpdateLyricsAvailability();
    }

    private void Lyrics_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _lastLyricScrollIndex = -1;
        UpdateLyricsAvailability();
        if (_mode == NowPlayingMode.Lyrics) QueueLyricAutoScroll();
        DispatcherQueue.TryEnqueue(ApplyLyricsPresentation);
    }

    private void UpdatePlayerSnapshot()
    {
        if (_player is null) return;
        if (!_isSeeking)
        {
            NowPlayingSeekSlider.Maximum = Math.Max(0, _player.DurationSeconds);
            NowPlayingSeekSlider.Value = Math.Clamp(_player.PositionSeconds, 0, NowPlayingSeekSlider.Maximum);
            NowPlayingPositionText.Text = _player.PositionText;
        }
        NowPlayingDurationText.Text = _player.DurationText;
        PlayPauseGlyph.Glyph = _player.IsPlaying ? "\uE769" : "\uE768";
        FavoriteGlyph.Glyph = _player.IsCurrentFavorite ? "\uE0A5" : "\uE006";
        FavoriteGlyph.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(_player.IsCurrentFavorite
            ? Windows.UI.Color.FromArgb(255, 255, 90, 90)
            : Windows.UI.Color.FromArgb(204, 255, 255, 255));
        SyncFpVolume();
        SpeedPitchLabel.Text = BottomPlayerBar.FormatSpeedLabel(_player.PlaybackSpeed);
        double pitchMultiplier = Math.Pow(2, _player.Pitch / 12d);
        bool speedPitchActive = Math.Abs(_player.PlaybackSpeed - 1.0) > 0.005 || Math.Abs(pitchMultiplier - 1.0) > 0.005;
        SpeedPitchLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(speedPitchActive
            ? Windows.UI.Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF)
            : Windows.UI.Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        ShuffleModeIcon.Visibility = _player.PlayMode == PlayMode.Shuffle ? Visibility.Visible : Visibility.Collapsed;
        OrderModeIcon.Visibility = _player.PlayMode == PlayMode.Order ? Visibility.Visible : Visibility.Collapsed;
        RepeatAllModeIcon.Visibility = _player.PlayMode == PlayMode.LoopAll ? Visibility.Visible : Visibility.Collapsed;
        RepeatOneModeIcon.Visibility = _player.PlayMode == PlayMode.Single ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SyncPlaybackProgress(double positionSeconds, double durationSeconds, string positionText, string durationText)
    {
        NowPlayingSeekSlider.Maximum = Math.Max(0, durationSeconds);
        if (!_isSeeking)
        {
            NowPlayingSeekSlider.Value = Math.Clamp(positionSeconds, 0, NowPlayingSeekSlider.Maximum);
            NowPlayingPositionText.Text = positionText;
        }
        NowPlayingDurationText.Text = durationText;
    }

    private void UpdateLyricsAvailability()
    {
        if (_player is null) return;
        NoLyricsMessage.Visibility = _player.Lyrics.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LyricsList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.ItemIndex < 0 || args.Item is not LyricLine line) return;
        StyleLyricContainer(args.ItemContainer, line);
    }

    private void ApplyLyricsPresentation()
    {
        if (_player is null) return;
        UpdateLyricsAvailability();
        for (int i = 0; i < LyricsList.Items.Count; i++)
        {
            if (LyricsList.Items[i] is LyricLine line && LyricsList.ContainerFromIndex(i) is ListViewItem container)
                StyleLyricContainer(container, line);
        }
    }

    private void StyleLyricContainer(DependencyObject container, LyricLine line)
    {
        TextBlock? text = FindText(container);
        if (text is null) return;
        bool current = line.IsCurrent;
        text.Opacity = current ? 1 : 0.38;
        text.FontSize = current ? _lyricsFontSize : Math.Max(14, _lyricsFontSize * 0.62);
        text.FontWeight = current || _lyricsFontStyle is "Bold" or "Medium" ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.Normal;
        text.FontStyle = _lyricsFontStyle == "Italic" ? Windows.UI.Text.FontStyle.Italic : Windows.UI.Text.FontStyle.Normal;
        text.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(current
            ? ParseLyricsColor(_lyricsColor)
            : Windows.UI.Color.FromArgb(255, 221, 228, 238));
    }

    private static Windows.UI.Color ParseLyricsColor(string value)
    {
        try
        {
            return Windows.UI.Color.FromArgb(
                Convert.ToByte(value.Substring(1, 2), 16), Convert.ToByte(value.Substring(3, 2), 16),
                Convert.ToByte(value.Substring(5, 2), 16), Convert.ToByte(value.Substring(7, 2), 16));
        }
        catch { return Windows.UI.Color.FromArgb(255, 240, 192, 64); }
    }

    private static TextBlock? FindText(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBlock text) return text;
            var found = FindText(child);
            if (found is not null) return found;
        }
        return null;
    }

    // Last line we centered: normal playback scrolls once per line change, not
    // on every position tick (which would fight the running animation).
    private int _lastLyricScrollIndex = -1;
    // Bumped per request so a queued scroll from an older seek can never
    // re-balance the list after a newer one.
    private int _lyricScrollGeneration;

    private void QueueLyricAutoScroll(bool snap = false)
    {
        if (!_isOpen || _mode != NowPlayingMode.Lyrics || _player is null) return;
        int index = _player.CurrentLyricIndex;
        if (index < 0) return;
        // Dedupe only against a scroll that actually happened; never against
        // one that bailed out before ChangeView (container not realized yet).
        if (!snap && index == _lastLyricScrollIndex) return;
        int generation = ++_lyricScrollGeneration;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => TryScrollToLyric(generation, snap, attempt: 0));
    }

    private void TryScrollToLyric(int generation, bool snap, int attempt)
    {
        if (generation != _lyricScrollGeneration || !_isOpen || _mode != NowPlayingMode.Lyrics || _player is null) return;
        if (LyricsPage.Visibility != Visibility.Visible || !LyricsList.IsLoaded) return;
        // Re-read after the seek/tick settled: the index may have advanced
        // between enqueue and layout.
        int index = _player.CurrentLyricIndex;
        if (index < 0 || index >= LyricsList.Items.Count) return;
        if (LyricsList.ContainerFromIndex(index) is null)
        {
            // Realize the container, then retry after the layout pass. Bounded
            // so a recycled/virtualized list can never spin forever.
            LyricsList.ScrollIntoView(LyricsList.Items[index]);
            if (attempt < 3)
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () => TryScrollToLyric(generation, snap, attempt + 1));
            return;
        }
        CenterLyric(index, snap);
    }

    private void CenterLyric(int index, bool snap)
    {
        if (index < 0 || index >= LyricsList.Items.Count) return;
        if (LyricsList.ContainerFromIndex(index) is not FrameworkElement item) return;
        ScrollViewer? scroll = FindScrollViewer(LyricsList);
        if (scroll is null || scroll.ViewportHeight <= 0) return;
        try
        {
            // The active line is enlarged/bold and may have wrapped: force a
            // layout pass FIRST so its post-resize height and Y are exact.
            LyricsList.UpdateLayout();
            item.UpdateLayout();
            // TransformToVisual(scroll) is viewport-relative: convert to
            // content coordinates by adding the current vertical offset.
            var point = item.TransformToVisual(scroll).TransformPoint(new Point(0, 0));
            double itemCenterY = point.Y + item.ActualHeight / 2.0;
            double target = Math.Clamp(scroll.VerticalOffset + itemCenterY - (scroll.ViewportHeight / 2.0), 0, scroll.ScrollableHeight);
            // A seek forces a re-center even when the target is close to the
            // current offset; normal playback ignores sub-2px differences to
            // avoid oscillation.
            if (!snap && Math.Abs(scroll.VerticalOffset - target) < 2.0)
            {
                _lastLyricScrollIndex = index; // already centered: nothing to retry
                return;
            }
            // Always glide smoothly (seeks included) instead of snapping; the
            // post-layout target above makes the animation land exactly centered.
            // Lock only after the view actually changed; if ChangeView is
            // refused (e.g. another animation is in flight) a later request can
            // still retry the same line.
            if (scroll.ChangeView(null, target, null, disableAnimation: false))
                _lastLyricScrollIndex = index;
        }
        catch { }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer scroll) return scroll;
            var found = FindScrollViewer(child);
            if (found is not null) return found;
        }
        return null;
    }

    private void LyricsList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not LyricLine line || _player is null) return;
        _player.CommitSeek(line.Time.TotalSeconds);
        QueueLyricAutoScroll(snap: true);
    }

    private void Seek_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isSeeking = true;
        _player?.BeginSeek();
        if (!IsPointerOverSeekThumb(e.OriginalSource as DependencyObject))
        {
            SetSeekValueFromPointer(e);
            NowPlayingSeekSlider.CapturePointer(e.Pointer);
            e.Handled = true;
        }
        UpdateSeekPositionPreview();
    }

    private void Seek_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_player is not null) _player.CommitSeek(NowPlayingSeekSlider.Value);
        _isSeeking = false;
        UpdateSeekPositionPreview();
        // Snap the active line dead-center immediately (also while paused),
        // cancelling any in-flight smooth scroll.
        QueueLyricAutoScroll(snap: true);
    }

    private void Seek_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        bool committed = _isSeeking && _player is not null;
        if (committed) _player!.CommitSeek(NowPlayingSeekSlider.Value);
        _isSeeking = false;
        UpdateSeekPositionPreview();
        if (committed) QueueLyricAutoScroll(snap: true);
    }

    private void Seek_PointerCanceled(object sender, PointerRoutedEventArgs e)
        => Seek_PointerCaptureLost(sender, e);

    private void Seek_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSeeking) UpdateSeekPositionPreview();
    }

    private void SetSeekValueFromPointer(PointerRoutedEventArgs e)
    {
        double width = NowPlayingSeekSlider.ActualWidth;
        if (width <= 0) return;
        double x = e.GetCurrentPoint(NowPlayingSeekSlider).Position.X;
        double progress = Math.Clamp(x / width, 0, 1);
        NowPlayingSeekSlider.Value = NowPlayingSeekSlider.Minimum
            + progress * (NowPlayingSeekSlider.Maximum - NowPlayingSeekSlider.Minimum);
    }

    private bool IsPointerOverSeekThumb(DependencyObject? source)
    {
        while (source is not null && source != NowPlayingSeekSlider)
        {
            if (source is FrameworkElement element && element.Name == "HorizontalThumb") return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void UpdateSeekPositionPreview()
    {
        NowPlayingPositionText.Text = FormatSeekTime(NowPlayingSeekSlider.Value);
    }

    private static string FormatSeekTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }

    private void SlideHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // WPF parity: the artwork Border is bound to the page area's
        // ActualHeight (square), and its Viewbox (Uniform, DownOnly,
        // Margin 24,16) clamps it to the available width/height.
        CoverArtworkFrame.Width = e.NewSize.Height;
        CoverArtworkFrame.Height = e.NewSize.Height;
        SlideHost.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
    }

    private void NowPlaying_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape) { Close(); e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Left) { SelectMode((NowPlayingMode)Math.Max(-1, (int)_mode - 1), animate: true); e.Handled = true; }
        else if (e.Key == Windows.System.VirtualKey.Right) { SelectMode((NowPlayingMode)Math.Min(1, (int)_mode + 1), animate: true); e.Handled = true; }
    }

    private void NowPlaying_Click(object sender, RoutedEventArgs e) => Close();
    private void Previous_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke(sender, e);
    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke(sender, e);
    private void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke(sender, e);
    private void Queue_Click(object sender, RoutedEventArgs e) => QueueRequested?.Invoke(sender, e);

    private void VolumeMute_Click(object sender, RoutedEventArgs e) => VolumeMuteRequested?.Invoke(sender, e);

    private void FpVolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isSyncingFpVolume || _player is null) return;
        float normalized = (float)Math.Clamp(e.NewValue / 100d, 0, 1);
        _player.Volume = normalized;
        _player.IsMuted = normalized <= 0.001f;
    }

    private void FpVolume_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverFpVolume = true;
        _fpVolumeCollapseTimer?.Stop();
        ExpandFpVolumeSlider();
    }

    private void FpVolume_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _isPointerOverFpVolume = false;
        ScheduleFpVolumeCollapse();
    }

    private void FpVolumeSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isFpVolumeDragging = true;
        _fpVolumeCollapseTimer?.Stop();
    }

    private void FpVolumeSlider_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _isFpVolumeDragging = false;
        if (!_isPointerOverFpVolume) ScheduleFpVolumeCollapse();
    }

    private void ScheduleFpVolumeCollapse()
    {
        _fpVolumeCollapseTimer ??= new Microsoft.UI.Xaml.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _fpVolumeCollapseTimer.Tick -= FpVolumeCollapseTimer_Tick;
        _fpVolumeCollapseTimer.Tick += FpVolumeCollapseTimer_Tick;
        _fpVolumeCollapseTimer.Stop();
        _fpVolumeCollapseTimer.Start();
    }

    private void FpVolumeCollapseTimer_Tick(object? sender, object e)
    {
        _fpVolumeCollapseTimer?.Stop();
        if (_isFpVolumeDragging || _isPointerOverFpVolume) return;
        CollapseFpVolumeSlider();
    }

    private void AnimateFpVolume(double toWidth, double toOpacity, double toX, int durationMs, bool easeOut)
    {
        var ease = new CubicEase { EasingMode = easeOut ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();
        var widthAnim = new DoubleAnimation { From = FpVolumeSliderHost.Width, To = toWidth, Duration = TimeSpan.FromMilliseconds(durationMs), EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(widthAnim, FpVolumeSliderHost);
        Storyboard.SetTargetProperty(widthAnim, "Width");
        storyboard.Children.Add(widthAnim);
        var opacityAnim = new DoubleAnimation { From = FpVolumeSliderHost.Opacity, To = toOpacity, Duration = TimeSpan.FromMilliseconds(durationMs), EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(opacityAnim, FpVolumeSliderHost);
        Storyboard.SetTargetProperty(opacityAnim, "Opacity");
        storyboard.Children.Add(opacityAnim);
        var xAnim = new DoubleAnimation { From = FpVolumeSliderTransform.X, To = toX, Duration = TimeSpan.FromMilliseconds(durationMs), EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(xAnim, FpVolumeSliderTransform);
        Storyboard.SetTargetProperty(xAnim, "X");
        storyboard.Children.Add(xAnim);
        storyboard.Completed += (_, _) =>
        {
            storyboard.Stop();
            FpVolumeSliderHost.Width = toWidth;
            FpVolumeSliderHost.Opacity = toOpacity;
            FpVolumeSliderTransform.X = toX;
        };
        storyboard.Begin();
    }

    private void ExpandFpVolumeSlider() => AnimateFpVolume(138, 1, 0, 200, easeOut: true);

    private void CollapseFpVolumeSlider() => AnimateFpVolume(0, 0, -12, 180, easeOut: false);

    private void ResetFpVolumeSlider()
    {
        _isFpVolumeDragging = false;
        _isPointerOverFpVolume = false;
        _fpVolumeCollapseTimer?.Stop();
        FpVolumeSliderHost.Width = 0;
        FpVolumeSliderHost.Opacity = 0;
        FpVolumeSliderTransform.X = -12;
    }

    private void SyncFpVolume()
    {
        if (_player is null) return;
        double normalized = Math.Clamp(_player.Volume, 0, 1);
        _isSyncingFpVolume = true;
        FpVolumeSlider.Value = normalized * 100;
        _isSyncingFpVolume = false;
        _speakerIconAnimator.Update(normalized, _player.IsMuted);
    }

    private void Favorite_Click(object sender, RoutedEventArgs e) => FavoriteRequested?.Invoke(sender, e);
    private void PlaybackMode_Click(object sender, RoutedEventArgs e) => PlaybackModeRequested?.Invoke(sender, e);
    private void SoundEffects_Click(object sender, RoutedEventArgs e) => SoundEffectsRequested?.Invoke(sender, e);
    private void SpeedPitch_Click(object sender, RoutedEventArgs e) => SpeedPitchRequested?.Invoke(sender, e);
    private void Equalizer_Click(object sender, RoutedEventArgs e) => EqualizerRequested?.Invoke(sender, e);
    private void LyricsStyle_Click(object sender, RoutedEventArgs e) => LyricsStyleRequested?.Invoke(sender, e);
    private void MoreActions_Click(object sender, RoutedEventArgs e) => MoreActionsRequested?.Invoke(sender, e);
    private void LyricsSearch_Click(object sender, RoutedEventArgs e) => RelatedLyricsRequested?.Invoke(sender, e);

    public void ApplyLyricsAppearance(int fontSize, string color, string fontStyle)
    {
        _lyricsFontSize = Math.Clamp(fontSize, 12, 40);
        _lyricsColor = color;
        _lyricsFontStyle = fontStyle;
        ApplyLyricsPresentation();
    }
}

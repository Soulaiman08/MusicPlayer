using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MusicPlayer.Models;
using MusicPlayer.ViewModels;
using MusicPlayer.WinUI.Appearance;

namespace MusicPlayer.WinUI.Controls;

public sealed partial class BottomPlayerBar : UserControl
{
    private bool _isUserSeeking;
    private readonly SpeakerIconAnimator _speakerIconAnimator;

    public PlayerViewModel Player { get; private set; } = null!;
    public Border Surface => PlaybackBar;
    public Border ArtworkFrame => PlaybackArtworkFrame;
    public Image Artwork => PlaybackArtwork;
    public Button FavoriteButton => FavoritePlaybackButton;
    public Button ModeButton => PlaybackModeButton;
    public Slider SeekSlider => PlaybackSeekSlider;
    public TextBlock PositionText => PlaybackPositionText;
    public TextBlock DurationText => PlaybackDurationText;
    public Slider VolumeSlider => PlaybackVolumeSlider;
    public Button SoundEffectsAnchor => SoundEffectsButton;
    public Button EqualizerAnchor => EqualizerButton;
    public Button PlaylistAnchor => PlaylistsButton;

    public void SetFavoriteState(bool isFavorite)
    {
        FavoriteOutlinePath.Visibility = isFavorite ? Visibility.Collapsed : Visibility.Visible;
        FavoriteFilledPath.Visibility = isFavorite ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetPlayingState(bool isPlaying)
    {
        PlayPath.Visibility = isPlaying ? Visibility.Collapsed : Visibility.Visible;
        PausePath.Visibility = isPlaying ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetVolumeState(double normalizedVolume, bool isMuted)
    {
        _speakerIconAnimator.Update(normalizedVolume, isMuted);
    }

    public static string FormatSpeedLabel(float speed)
        => speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "x";

    public void SetSpeedPitchState(float speed, float pitchSemitones)
    {
        var text = FormatSpeedLabel(speed);
        SpeedPitchLabel.Text = text;
        SpeedPitchLabel.FontSize = text.Length > 3 ? 11 : 12;
        double pitchMultiplier = Math.Pow(2, pitchSemitones / 12d);
        bool active = Math.Abs(speed - 1.0) > 0.005 || Math.Abs(pitchMultiplier - 1.0) > 0.005;
        SpeedPitchLabel.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(active
            ? Windows.UI.Color.FromArgb(0xFF, 0x4C, 0xC2, 0xFF)
            : Windows.UI.Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF));
    }

    public event RoutedEventHandler? SoundEffectsRequested;
    public event RoutedEventHandler? FavoriteRequested;
    public event RoutedEventHandler? PreviousRequested;
    public event RoutedEventHandler? PlayPauseRequested;
    public event RoutedEventHandler? NextRequested;
    public event RoutedEventHandler? PlaybackModeRequested;
    public event RoutedEventHandler? EqualizerRequested;
    public event RoutedEventHandler? QueueRequested;
    public event RoutedEventHandler? SpeedPitchRequested;
    public event RoutedEventHandler? MuteRequested;
    public event RoutedEventHandler? NowPlayingRequested;
    public event RoutedEventHandler? PlaylistsRequested;
    public event Action<object, PointerRoutedEventArgs>? SeekPressed;
    public event Action<object, PointerRoutedEventArgs>? SeekReleased;
    public event Action<object, PointerRoutedEventArgs>? SeekCaptureLost;
    public event RangeBaseValueChangedEventHandler? VolumeChanged;

    public BottomPlayerBar()
    {
        InitializeComponent();
        _speakerIconAnimator = new SpeakerIconAnimator(SpeakerBodyPath, SpeakerWave1Path, SpeakerWave2Path, SpeakerMutePath);
        PlaybackSeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PlaybackSeek_PointerPressed), true);
        PlaybackSeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(PlaybackSeek_PointerReleased), true);
        PlaybackSeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(PlaybackSeek_PointerCaptureLost), true);
        PlaybackSeekSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(PlaybackSeek_PointerCanceled), true);
        PlaybackSeekSlider.ValueChanged += PlaybackSeek_ValueChanged;
        VolumeSliderInteraction.Attach(PlaybackVolumeSlider);
        Loaded += (_, _) => UpdateSeekBarLayout();
        AdaptiveSliderContrast.Apply(PlaybackSeekSlider, 0.58, 0.20, 0);
        AdaptiveSliderContrast.Apply(PlaybackVolumeSlider, 0.18, 0.20, 0);
        SoundEffectsButton.Content = NavigationSidebar.CreateSoundEffectsIcon(16, new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xC0, 255, 255, 255)));
        PlaylistsButton.Content = CreateWpfVector(NavigationSidebar.GetIconData("playlists"), 16);
        foreach (var button in new[] { SoundEffectsButton, FavoritePlaybackButton, PreviousButton, PlayPauseButton, NextButton, PlaybackModeButton, EqualizerButton, MutePlaybackButton, QueueButton, PlaylistsButton, SpeedPitchButton })
        {
            button.PointerEntered += (_, _) => SetButtonSurface(button, 31);
            button.PointerExited += (_, _) => SetButtonSurface(button, 0);
            button.PointerPressed += (_, _) => SetButtonSurface(button, 51);
            button.PointerReleased += (_, _) => SetButtonSurface(button, 31);
            button.PointerCaptureLost += (_, _) => SetButtonSurface(button, 0);
        }
    }

    private void PlayerBarGrid_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateSeekBarLayout();

    private void UpdateSeekBarLayout()
    {
        if (PlayerBarGrid.ActualWidth <= 0 || TransportControls.XamlRoot is null) return;

        var centerPoint = TransportControls.TransformToVisual(PlayerBarGrid).TransformPoint(
            new Windows.Foundation.Point(TransportControls.ActualWidth / 2, TransportControls.ActualHeight / 2));
        var leftEdge = LeftTrackInfoPanel.TransformToVisual(PlayerBarGrid).TransformPoint(
            new Windows.Foundation.Point(LeftTrackInfoPanel.ActualWidth, LeftTrackInfoPanel.ActualHeight / 2)).X;
        var rightEdge = RightUtilityPanel.TransformToVisual(PlayerBarGrid).TransformPoint(
            new Windows.Foundation.Point(0, RightUtilityPanel.ActualHeight / 2)).X;

        const double wallClearance = 24;
        double halfSpan = Math.Max(80, Math.Min(centerPoint.X - leftEdge, rightEdge - centerPoint.X) - wallClearance);
        SeekBarContainer.Width = Math.Clamp(halfSpan * 2, 160, 1200);
        SeekBarContainer.Margin = new Thickness(0, 0, 0, 10);
    }

    private static UIElement CreateWpfVector(string data, double size)
    {
        var path = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load($"<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"{data}\" Stretch=\"Uniform\" Width=\"{size}\" Height=\"{size}\" Fill=\"#C0FFFFFF\" />");
        return path;
    }

    public void UpdatePlayMode(PlayMode mode)
    {
        ShuffleModeIcon.Visibility = mode == PlayMode.Shuffle ? Visibility.Visible : Visibility.Collapsed;
        OrderModeIcon.Visibility = mode == PlayMode.Order ? Visibility.Visible : Visibility.Collapsed;
        RepeatAllModeIcon.Visibility = mode == PlayMode.LoopAll ? Visibility.Visible : Visibility.Collapsed;
        RepeatOneModeIcon.Visibility = mode == PlayMode.Single ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(PlaybackModeButton, mode switch
        {
            PlayMode.Shuffle => "Shuffle",
            PlayMode.Order => "Repeat off",
            PlayMode.LoopAll => "Repeat all",
            PlayMode.Single => "Repeat one",
            _ => "Play mode"
        });
    }

    public void SetPlayer(PlayerViewModel player)
    {
        Player = player;
        DataContext = player;
        Bindings.Update();
    }

    public void UpdateAdaptiveSliderContrast(double dimAlpha, double blur, double wallpaperLuminance = 0.58)
    {
        AdaptiveSliderContrast.Apply(PlaybackSeekSlider, wallpaperLuminance, dimAlpha, blur);
        AdaptiveSliderContrast.Apply(PlaybackVolumeSlider, 0.18, dimAlpha, blur);
    }

    public void SetMarqueePaused(bool paused)
    {
        if (paused)
        {
            MiniTitleMarquee.IsMarqueeActive = false;
            return;
        }

        MiniTitleMarquee.IsMarqueeActive = true;
        MiniTitleMarquee.RefreshMarquee();
    }

    public void RefreshMarquee() => MiniTitleMarquee.RefreshMarquee();

    private static void SetButtonSurface(Button button, byte alpha)
        => button.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(alpha, 255, 255, 255));

    private void SoundEffects_Click(object sender, RoutedEventArgs e) => SoundEffectsRequested?.Invoke(sender, e);
    private void PlaybackFavorite_Click(object sender, RoutedEventArgs e) => FavoriteRequested?.Invoke(sender, e);
    private void PreviousPlayback_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke(sender, e);
    private void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke(sender, e);
    private void NextPlayback_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke(sender, e);
    private void PlaybackMode_Click(object sender, RoutedEventArgs e) => PlaybackModeRequested?.Invoke(sender, e);
    private void Equalizer_Click(object sender, RoutedEventArgs e) => EqualizerRequested?.Invoke(sender, e);
    private void QueuePlayback_Click(object sender, RoutedEventArgs e) => QueueRequested?.Invoke(sender, e);
    private void SpeedPitch_Click(object sender, RoutedEventArgs e) => SpeedPitchRequested?.Invoke(sender, e);
    private void MutePlayback_Click(object sender, RoutedEventArgs e) => MuteRequested?.Invoke(sender, e);
    private void NowPlaying_Tapped(object sender, TappedRoutedEventArgs e) => NowPlayingRequested?.Invoke(sender, new RoutedEventArgs());
    private void NowPlaying_Click(object sender, RoutedEventArgs e) => NowPlayingRequested?.Invoke(sender, e);
    private void Playlists_Click(object sender, RoutedEventArgs e) => PlaylistsRequested?.Invoke(sender, e);
    private void PlaybackSeek_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _isUserSeeking = true;
        if (!IsPointerOverThumb(e.OriginalSource as DependencyObject))
        {
            SetSeekValueFromPointer(e);
            PlaybackSeekSlider.CapturePointer(e.Pointer);
            e.Handled = true;
        }
        UpdateSeekPositionPreview();
        SeekPressed?.Invoke(sender, e);
    }

    private void PlaybackSeek_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        SeekReleased?.Invoke(sender, e);
        _isUserSeeking = false;
        UpdateSeekPositionPreview();
    }

    private void PlaybackSeek_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        SeekCaptureLost?.Invoke(sender, e);
        _isUserSeeking = false;
        UpdateSeekPositionPreview();
    }

    private void PlaybackSeek_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        SeekCaptureLost?.Invoke(sender, e);
        _isUserSeeking = false;
        UpdateSeekPositionPreview();
    }

    private void PlaybackSeek_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_isUserSeeking) UpdateSeekPositionPreview();
    }

    private void SetSeekValueFromPointer(PointerRoutedEventArgs e)
    {
        double width = PlaybackSeekSlider.ActualWidth;
        if (width <= 0) return;
        double x = e.GetCurrentPoint(PlaybackSeekSlider).Position.X;
        double progress = Math.Clamp(x / width, 0, 1);
        PlaybackSeekSlider.Value = PlaybackSeekSlider.Minimum + progress * (PlaybackSeekSlider.Maximum - PlaybackSeekSlider.Minimum);
    }

    private bool IsPointerOverThumb(DependencyObject? source)
    {
        while (source is not null && source != PlaybackSeekSlider)
        {
            if (source is FrameworkElement element && element.Name == "HorizontalThumb") return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }

    private void UpdateSeekPositionPreview()
    {
        if (Player is null) return;
        PlaybackPositionText.Text = FormatPosition(PlaybackSeekSlider.Value);
    }

    private static string FormatPosition(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return time.TotalHours >= 1 ? time.ToString(@"h\:mm\:ss") : time.ToString(@"m\:ss");
    }
    private void PlaybackVolume_Changed(object sender, RangeBaseValueChangedEventArgs e) => VolumeChanged?.Invoke(sender, e);
}

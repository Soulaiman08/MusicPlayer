using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using MusicPlayer.Audio;
using MusicPlayer.DSP;
using MusicPlayer.Lyrics;
using MusicPlayer.Models;
using MusicPlayer.Services;
using MusicPlayer.ViewModels;
using Windows.UI;

namespace MusicPlayer.WinUI.Controls;

/// <summary>Centered light-dismiss panels for the larger playback and lyrics tools.</summary>
public sealed partial class DspOverlayHost : UserControl
{
    private static Style SharedHorizontalSliderStyle
        => (Style)Application.Current.Resources["UnifiedSliderStyle"];

    private static readonly string[] BandNames = ["31Hz", "62Hz", "125Hz", "250Hz", "500Hz", "1kHz", "2kHz", "4kHz", "8kHz", "16kHz"];
    private readonly string[] _lyricsColors = ["#FFFF5A5A", "#FF4CD964", "#FF4A90D9", "#FF5AC8FA", "#FFFFCF4D", "#FFFF9500", "#FFFFFFFF"];
    private PlayerViewModel? _player;
    // Live label in the Lyrics Appearance card; kept in sync with the
    // Lyrics speed popup so both always show the same value.
    private Button? _lyricsSpeedRowButton;
    private EqualizerViewModel? _equalizer;
    private AudioEngine? _audioEngine;
    private SettingsService? _settings;
    private LyricsFileService? _lyricsFiles;
    private string? _lyricsEditPath;
    private System.ComponentModel.PropertyChangedEventHandler? _effectChangedHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _equalizerValueHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _speedPitchChangedHandler;
    private readonly List<System.ComponentModel.PropertyChangedEventHandler> _speedPitchValueHandlers = [];
    private Flyout? _speedPitchFlyout;
    private bool _isClosing;
    private bool _speedPitchLinked;
    private bool _isSyncingSpeedPitch;

    public event Action<MusicTrack, string>? MoreActionRequested;
    public event Action<MusicTrack, string>? TrackRowActionRequested;
    public event Action<string, string>? RelatedLyricsActionRequested;
    public event Action<int, string, string>? LyricsAppearanceChanged;
    public event Action<string, string>? ErrorRequested;
    /// <summary>Raised after the overlay finished closing, so the shell can
    /// return the sidebar selection to the page still open underneath.</summary>
    public event EventHandler? Closed;

    public DspOverlayHost()
    {
        InitializeComponent();
        OverlayRoot.SizeChanged += (_, _) => UpdatePanelCenter();
        PanelSurface.SizeChanged += (_, _) => UpdatePanelCenter();
        OverlayCloseButton.PointerEntered += (_, _) => OverlayCloseButton.Background = BrushFromHex("#14FFFFFF");
        OverlayCloseButton.PointerExited += (_, _) => OverlayCloseButton.Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255));
    }

    public void Configure(PlayerViewModel player, EqualizerViewModel equalizer, AudioEngine audioEngine, SettingsService settings)
    {
        _player = player;
        _equalizer = equalizer;
        _audioEngine = audioEngine;
        _settings = settings;
        _player.LyricsOffsetSeconds = settings.LyricsSpeedOffset;
        _lyricsFiles = new LyricsFileService();
    }

    public void ShowEqualizer()
    {
        if (_equalizer is null) return;
        if (_equalizerValueHandler is not null) _equalizer.PropertyChanged -= _equalizerValueHandler;
        var body = new StackPanel { Spacing = 0 };

        var enableRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 12), MinHeight = 34 };
        enableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        enableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        enableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        enableRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        enableRow.Children.Add(new TextBlock { Text = "10-Band Equalizer", FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var enableLabel = new TextBlock { Text = "Enable EQ", FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) };
        Grid.SetColumn(enableLabel, 1);
        enableRow.Children.Add(enableLabel);
        var enabled = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, MinWidth = 44, HorizontalAlignment = HorizontalAlignment.Right };
        Bind(enabled, ToggleSwitch.IsOnProperty, _equalizer, "EqEnabled");
        Grid.SetColumn(enabled, 2);
        enableRow.Children.Add(enabled);
        var headerClose = new Button { Width = 34, Height = 34, Padding = new Thickness(0), Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0), Content = new FontIcon { Glyph = "\uE8BB", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13 } };
        headerClose.Click += (_, _) => Close();
        Grid.SetColumn(headerClose, 3);
        enableRow.Children.Add(headerClose);
        body.Children.Add(enableRow);

        var presetRow = new Grid { ColumnSpacing = 10, Margin = new Thickness(0, 0, 0, 8), MinHeight = 36 };
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        presetRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        presetRow.Children.Add(new TextBlock { Text = "Preset:", FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) });
        var presets = new ComboBox { ItemsSource = _equalizer.EqPresets, DisplayMemberPath = "Name", Width = 170, VerticalAlignment = VerticalAlignment.Center };
        Bind(presets, Selector.SelectedItemProperty, _equalizer, "CurrentEqPreset");
        Grid.SetColumn(presets, 1);
        presetRow.Children.Add(presets);
        var reset = new Button
        {
            Content = "Flat / Reset",
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(14, 6, 14, 6),
            CornerRadius = new CornerRadius(8),
            Background = BrushFromHex("#26FFFFFF"),
            BorderBrush = BrushFromHex("#33FFFFFF"),
            BorderThickness = new Thickness(1),
            FontSize = 12,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        reset.Click += (_, _) => _equalizer.ResetEqualizer();
        Grid.SetColumn(reset, 3);
        presetRow.Children.Add(reset);
        body.Children.Add(presetRow);

        var bands = new Grid { ColumnSpacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 10, 0, 10) };
        string[] propertyNames = ["Band0", "Band1", "Band2", "Band3", "Band4", "Band5", "Band6", "Band7", "Band8", "Band9"];
        var bipolarUpdaters = new List<Action>();
        for (int index = 0; index < propertyNames.Length; index++)
        {
            bands.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var band = new Grid { RowSpacing = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
            band.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            band.RowDefinitions.Add(new RowDefinition { Height = new GridLength(150) });
            band.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var value = new TextBlock { FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4), Opacity = 0.86 };
            var propertyName = propertyNames[index];
            value.Text = FormatDb(ReadEqualizerValue(_equalizer, propertyName));
            var sliderTrack = new Grid { Width = 32, Height = 150, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            sliderTrack.Children.Add(new Border { Width = 10, Height = 2, CornerRadius = new CornerRadius(1), Background = BrushFromHex("#40FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false });
            foreach (double db in new[] { 12.0, 8.0, 4.0, 0.0, -4.0, -8.0, -12.0 })
            {
                bool isCenter = db == 0;
                double tickY = 11 + (12 - db) / 24.0 * (150 - 22);
                sliderTrack.Children.Add(new Border
                {
                    Width = isCenter ? 36 : 18,
                    Height = 1,
                    Background = BrushFromHex(isCenter ? "#2429B6F6" : "#12FFFFFF"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, tickY, 0, 0),
                    IsHitTestVisible = false
                });
            }
            // No custom template: WinUI has no Track/DataTrigger, so the bands use
            // the default vertical slider template; parts are adjusted in Loaded.
            var slider = new Slider { Orientation = Orientation.Vertical, Width = 32, Height = 150, MinHeight = 150, Margin = new Thickness(0), Minimum = -12, Maximum = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Bind(slider, RangeBase.ValueProperty, _equalizer, propertyNames[index]);
            // Center-origin (0 dB) bipolar accent bar: replaces the default
            // bottom-anchored decrease fill (hidden below) so the blue segment
            // spans only center -> thumb center, and is 0px tall at 0 dB.
            var bipolarBar = new Microsoft.UI.Xaml.Shapes.Rectangle
            {
                Width = 4,
                Fill = BrushFromHex("#FF29B6F6"),
                RadiusX = 2,
                RadiusY = 2,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false
            };
            sliderTrack.Children.Add(bipolarBar);
            sliderTrack.Children.Add(slider);
            // Half the default vertical thumb height (travel inset); re-measured
            // from the real thumb on Loaded/SizeChanged below.
            double thumbHalfInset = 11;
            void UpdateBipolarBar()
            {
                double trackH = sliderTrack.ActualHeight;
                if (trackH <= 2 * thumbHalfInset || slider.Maximum <= slider.Minimum) { bipolarBar.Margin = new Thickness(0, trackH / 2, 0, trackH / 2); return; }
                if (!slider.IsEnabled || Math.Abs(slider.Value) < 0.01) { bipolarBar.Margin = new Thickness(0, trackH / 2, 0, trackH / 2); return; }
                double t = Math.Clamp((slider.Value - slider.Minimum) / (slider.Maximum - slider.Minimum), 0, 1);
                double yThumb = thumbHalfInset + (1 - t) * (trackH - 2 * thumbHalfInset);
                double yZero = trackH / 2.0;
                bipolarBar.Margin = slider.Value > 0
                    ? new Thickness(0, yThumb, 0, trackH - yZero)
                    : slider.Value < 0
                        ? new Thickness(0, yZero, 0, trackH - yThumb)
                        : new Thickness(0, yZero, 0, trackH - yZero);
            }
            bipolarUpdaters.Add(UpdateBipolarBar);
            slider.ValueChanged += (_, _) => UpdateBipolarBar();
            slider.IsEnabledChanged += (_, _) => UpdateBipolarBar();
            sliderTrack.SizeChanged += (_, _) => UpdateBipolarBar();
            FrameworkElement? FindNamedElement(DependencyObject parent, string name)
            {
                var childCount = VisualTreeHelper.GetChildrenCount(parent);
                for (int i = 0; i < childCount; i++)
                {
                    var child = VisualTreeHelper.GetChild(parent, i);
                    if (child is FrameworkElement fe && fe.Name == name) return fe;
                    var match = FindNamedElement(child, name);
                    if (match != null) return match;
                }
                return null;
            }
            slider.Loaded += (_, _) =>
            {
                slider.ApplyTemplate();
                // Hide (do NOT collapse) the bottom-anchored decrease fill: the
                // default vertical template sizes its Auto rows from this rect, so
                // collapsing it dropped the thumb to -12 dB. Opacity 0 keeps layout;
                // the center-origin bipolar bar is the only visible accent fill.
                // Slider.Value itself is verified untouched on EQ toggle (the VM
                // never resets band gains when EqEnabled changes).
                if (FindNamedElement(slider, "VerticalDecreaseRect") is FrameworkElement decrease)
                    decrease.Opacity = 0;
                // Explicit opaque pill fills per VisualState (EqBandThumbTemplate
                // in DspOverlayHost.xaml) - no ClearValue/local-brush juggling.
                var thumb = FindNamedElement(slider, "VerticalThumb") as Thumb;
                if (thumb != null)
                    thumb.Template = (ControlTemplate)Resources["EqBandThumbTemplate"];
                if (thumb != null)
                {
                    if (thumb.ActualHeight > 0) thumbHalfInset = thumb.ActualHeight / 2;
                    thumb.SizeChanged += (_, _) =>
                    {
                        if (thumb.ActualHeight > 0) thumbHalfInset = thumb.ActualHeight / 2;
                        UpdateBipolarBar();
                    };
                }
                UpdateBipolarBar();
            };
            var frequency = new TextBlock { Text = BandNames[index], FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
            Grid.SetRow(value, 0); Grid.SetRow(sliderTrack, 1); Grid.SetRow(frequency, 2);
            band.Children.Add(value); band.Children.Add(sliderTrack); band.Children.Add(frequency);
            Grid.SetColumn(band, index); bands.Children.Add(band);
        }
        var bandsHost = new ContentControl { Content = bands, HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = _equalizer.EqEnabled, Opacity = 1 };
        Bind(bandsHost, Control.IsEnabledProperty, _equalizer, "EqEnabled");
        var bandReadouts = bands.Children.OfType<Grid>().Select(grid => (TextBlock)grid.Children[0]).ToArray();
        body.Children.Add(bandsHost);
        var preampRow = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 2, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        preampRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        preampRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        preampRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        preampRow.Children.Add(new TextBlock { Text = "Preamp", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var preampSliderHost = new Grid { Height = 32, VerticalAlignment = VerticalAlignment.Center };
        preampSliderHost.Children.Add(new Border { Width = 2, Height = 10, CornerRadius = new CornerRadius(1), Background = BrushFromHex("#40FFFFFF"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false });
        var preampBar = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Height = 4,
            Fill = BrushFromHex("#FF38BDF8"),
            RadiusX = 2,
            RadiusY = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(preampBar, 0);
        preampSliderHost.Children.Add(preampBar);
        var preampSlider = new Slider { Style = SharedHorizontalSliderStyle, Minimum = -12, Maximum = 12, StepFrequency = 0.1, VerticalAlignment = VerticalAlignment.Center };
        Canvas.SetZIndex(preampSlider, 1);
        Bind(preampSlider, RangeBase.ValueProperty, _equalizer, nameof(EqualizerViewModel.PreampDb));
        preampSliderHost.Children.Add(preampSlider);
        double preampThumbHalfInset = 11;
        void UpdatePreampBar()
        {
            double hostW = preampSliderHost.ActualWidth;
            if (hostW <= 2 * preampThumbHalfInset || preampSlider.Maximum <= preampSlider.Minimum) { preampBar.Margin = new Thickness(hostW / 2, 0, hostW / 2, 0); return; }
            double centerX = hostW / 2.0;
            double t = Math.Clamp((preampSlider.Value - preampSlider.Minimum) / (preampSlider.Maximum - preampSlider.Minimum), 0, 1);
            double thumbCenterX = preampThumbHalfInset + t * (hostW - 2 * preampThumbHalfInset);
            preampBar.Margin = preampSlider.Value < 0
                ? new Thickness(thumbCenterX, 0, hostW - centerX, 0)
                : preampSlider.Value > 0
                    ? new Thickness(centerX, 0, hostW - thumbCenterX, 0)
                    : new Thickness(centerX, 0, hostW - centerX, 0);
        }
        var preampSnapping = false;
        preampSlider.ValueChanged += (_, e) =>
        {
            if (!preampSnapping && Math.Abs(e.NewValue) <= 0.04 * (preampSlider.Maximum - preampSlider.Minimum))
            {
                preampSnapping = true;
                preampSlider.Value = 0;
                preampSnapping = false;
                return;
            }
            UpdatePreampBar();
        };
        // No DoubleTapped reset (second click to fine-tune must not recenter).
        preampSlider.Loaded += (_, _) =>
        {
            preampSlider.ApplyTemplate();
            if (FindNamedDescendant(preampSlider, "HorizontalDecreaseRect") is FrameworkElement decrease)
                decrease.Opacity = 0;
            if (FindNamedDescendant(preampSlider, "HorizontalThumb") is FrameworkElement thumb)
            {
                if (thumb.ActualWidth > 0) preampThumbHalfInset = thumb.ActualWidth / 2;
                thumb.SizeChanged += (_, _) =>
                {
                    if (thumb.ActualWidth > 0) preampThumbHalfInset = thumb.ActualWidth / 2;
                    UpdatePreampBar();
                };
            }
            UpdatePreampBar();
        };
        preampSlider.SizeChanged += (_, _) => UpdatePreampBar();
        preampSliderHost.SizeChanged += (_, _) => UpdatePreampBar();
        Grid.SetColumn(preampSliderHost, 1);
        preampRow.Children.Add(preampSliderHost);
        var preampValue = new TextBlock { Text = FormatDb(_equalizer.PreampDb), FontSize = 11, Opacity = 0.86, MinWidth = 48, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(preampValue, 2);
        preampRow.Children.Add(preampValue);
        body.Children.Add(preampRow);
        _equalizerValueHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(EqualizerViewModel.EqEnabled))
            {
                bandsHost.Opacity = 1;
                foreach (var update in bipolarUpdaters) update();
            }
            for (int i = 0; i < propertyNames.Length; i++)
                if (args.PropertyName == propertyNames[i]) bandReadouts[i].Text = FormatDb(ReadEqualizerValue(_equalizer, propertyNames[i]));
            if (args.PropertyName == nameof(EqualizerViewModel.PreampDb)) preampValue.Text = FormatDb(_equalizer.PreampDb);
        };
        _equalizer.PropertyChanged += _equalizerValueHandler;
        Show("10-Band Equalizer", 760, body, "#FF1A1D24", "#33FFFFFF", 24, showHeader: false);
    }

    private static float ReadEqualizerValue(EqualizerViewModel source, string propertyName) => propertyName switch
    {
        "Band0" => source.Band0, "Band1" => source.Band1, "Band2" => source.Band2, "Band3" => source.Band3, "Band4" => source.Band4,
        "Band5" => source.Band5, "Band6" => source.Band6, "Band7" => source.Band7, "Band8" => source.Band8, "Band9" => source.Band9,
        _ => 0
    };

    private static string FormatDb(float value) => $"{value:+0;-0;0} dB";

    private void ApplyLinkedFromSpeed()
    {
        if (!_speedPitchLinked || _isSyncingSpeedPitch || _player is null) return;
        _isSyncingSpeedPitch = true;
        try { _player.Pitch = (float)(12d * Math.Log2(Math.Clamp(_player.PlaybackSpeed, 0.5f, 2f))); }
        finally { _isSyncingSpeedPitch = false; }
    }

    private void ApplyLinkedFromPitch()
    {
        if (!_speedPitchLinked || _isSyncingSpeedPitch || _player is null) return;
        _isSyncingSpeedPitch = true;
        try { _player.PlaybackSpeed = (float)Math.Pow(2, Math.Clamp(_player.Pitch / 12f, -1f, 1f)); }
        finally { _isSyncingSpeedPitch = false; }
    }

    public void ShowSpeedPitch(FrameworkElement anchor)
    {
        if (_player is null || anchor.XamlRoot is null) return;
        ClearSpeedPitchHandlers();
        _speedPitchFlyout?.Hide();
        var player = _player;

        var body = new StackPanel { Width = 338, Spacing = 0 };
        var flyout = new Flyout { Placement = FlyoutPlacementMode.TopEdgeAlignedRight, LightDismissOverlayMode = LightDismissOverlayMode.Off, ShouldConstrainToRootBounds = true };
        var presenterStyle = new Style(typeof(FlyoutPresenter));
        presenterStyle.Setters.Add(new Setter(FlyoutPresenter.IsDefaultShadowEnabledProperty, false));
        presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0, 0, 0, 0))));
        presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(0, 0, 0, 0))));
        presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        presenterStyle.Setters.Add(new Setter(Control.MinWidthProperty, 0d));
        presenterStyle.Setters.Add(new Setter(Control.MinHeightProperty, 0d));
        presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(16)));
        flyout.FlyoutPresenterStyle = presenterStyle;
        flyout.Content = new Border
        {
            Background = BrushFromHex("#FF1E222B"),
            BorderBrush = BrushFromHex("#FF2A303C"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Margin = new Thickness(0, 0, 16, 6),
            Width = 372,
            Padding = new Thickness(16),
            Child = body
        };
        _speedPitchFlyout = flyout;
        var titleBar = new Grid { Margin = new Thickness(0, 0, 0, 16) };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleBar.Children.Add(new TextBlock { Text = "Speed & Pitch", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center });
        var close = new Button { Width = 32, Height = 32, Padding = new Thickness(0), Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0), Content = new FontIcon { Glyph = "\uE8BB", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13 } };
        close.Click += (_, _) => flyout.Hide();
        Grid.SetColumn(close, 1);
        titleBar.Children.Add(close);
        body.Children.Add(titleBar);
        AddMultiplierRow(body, "Speed", isPitch: false);

        var presets = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 0, 0, 16) };
        for (int i = 0; i < 6; i++) presets.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var presetButtons = new List<(double Multiplier, Button Button)>();
        var speedPresets = new (double Multiplier, string Label)[]
        {
            (0.5, "0.5x"), (0.75, "0.75x"), (1.0, "1x"), (1.25, "1.25x"), (1.5, "1.5x"), (2.0, "2x")
        };
        for (int index = 0; index < speedPresets.Length; index++)
        {
            var (multiplier, labelText) = speedPresets[index];
            var chip = new Button
            {
                Content = labelText,
                Height = 28,
                MinWidth = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                Background = BrushFromHex("#FF2B303B"),
                BorderBrush = BrushFromHex("#2AFFFFFF"),
                BorderThickness = new Thickness(1),
                FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                MinHeight = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            chip.Click += (_, _) => _player.PlaybackSpeed = (float)multiplier;
            presetButtons.Add((multiplier, chip));
            Grid.SetColumn(chip, index);
            presets.Children.Add(chip);
        }
        void UpdateSpeedPresetState()
        {
            foreach (var (multiplier, button) in presetButtons)
            {
                bool selected = Math.Abs(_player!.PlaybackSpeed - multiplier) < 0.005;
                button.Background = BrushFromHex(selected ? "#334F8EF7" : "#FF2B303B");
                button.BorderBrush = BrushFromHex(selected ? "#FF4F8EF7" : "#2AFFFFFF");
            }
        }
        if (_speedPitchChangedHandler is not null) player.PropertyChanged -= _speedPitchChangedHandler;
        _speedPitchChangedHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(PlayerViewModel.PlaybackSpeed))
            {
                UpdateSpeedPresetState();
                ApplyLinkedFromSpeed();
            }
            else if (args.PropertyName == nameof(PlayerViewModel.Pitch))
            {
                ApplyLinkedFromPitch();
            }
        };
        player.PropertyChanged += _speedPitchChangedHandler;
        UpdateSpeedPresetState();
        body.Children.Add(presets);
        AddMultiplierRow(body, "Pitch", isPitch: true);

        var reset = new Button
        {
            Content = "Reset",
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2),
            Padding = new Thickness(20, 6, 20, 6),
            CornerRadius = new CornerRadius(6),
            Background = BrushFromHex("#33FFFFFF"),
            BorderThickness = new Thickness(0),
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        reset.Click += (_, _) => _player.ResetSpeedPitch();

        var linkLabel = new TextBlock { Text = "Link Speed & Pitch", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushFromHex("#FFB0B3BC") };
        var linkIcon = new FontIcon { Glyph = "\uE71B", FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"), FontSize = 14, VerticalAlignment = VerticalAlignment.Center, Foreground = BrushFromHex("#FFB0B3BC") };
        var linkToggle = new ToggleSwitch { IsOn = _speedPitchLinked, MinWidth = 0, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0) };
        if (_speedPitchLinked)
        {
            linkLabel.Foreground = BrushFromHex("#FF4CC2FF");
            linkIcon.Foreground = BrushFromHex("#FF4CC2FF");
        }
        linkToggle.Toggled += (_, _) =>
        {
            _speedPitchLinked = linkToggle.IsOn;
            linkLabel.Foreground = BrushFromHex(_speedPitchLinked ? "#FF4CC2FF" : "#FFB0B3BC");
            linkIcon.Foreground = BrushFromHex(_speedPitchLinked ? "#FF4CC2FF" : "#FFB0B3BC");
            if (_speedPitchLinked) ApplyLinkedFromSpeed();
        };
        var linkStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        linkStack.Children.Add(linkIcon);
        linkStack.Children.Add(linkLabel);
        linkStack.Children.Add(linkToggle);
        var footer = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(linkStack);
        Grid.SetColumn(reset, 1);
        footer.Children.Add(reset);
        body.Children.Add(footer);
        flyout.Closed += (_, _) =>
        {
            if (ReferenceEquals(_speedPitchFlyout, flyout))
            {
                _speedPitchFlyout = null;
                ClearSpeedPitchHandlers();
            }
        };
        flyout.ShowAt(anchor, new FlyoutShowOptions { Placement = FlyoutPlacementMode.TopEdgeAlignedRight, ShowMode = FlyoutShowMode.Standard });
    }

    private void AddMultiplierRow(Panel parent, string label, bool isPitch)
    {
        var player = _player!;
        var row = new Grid { ColumnSpacing = 10, Margin = isPitch ? new Thickness(0, 0, 0, 16) : new Thickness(0, 0, 0, 6), VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(new TextBlock { Text = label, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });

        var sliderHost = new Grid
        {
            Height = 30,
            MinHeight = 30,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center
        };
        var centerDetent = new Border
        {
            Width = 2,
            Height = 10,
            CornerRadius = new CornerRadius(1),
            Background = BrushFromHex("#FF475569"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(centerDetent, 0);
        sliderHost.Children.Add(centerDetent);
        // Center-anchored bipolar bar for both rows: Speed anchors at log-value
        // 0 (multiplier 1.00x, the 1/3 point of 0.5x-2.0x), Pitch at 0 (1.00).
        var pitchBar = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Height = 4,
            Fill = BrushFromHex("#FF38BDF8"),
            RadiusX = 2,
            RadiusY = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        Canvas.SetZIndex(pitchBar, 0);
        sliderHost.Children.Add(pitchBar);
        var slider = new Slider
        {
            Style = SharedHorizontalSliderStyle,
            Minimum = -1,
            Maximum = 1,
            StepFrequency = 0.1,
            Height = 30,
            MinHeight = 30,
            VerticalAlignment = VerticalAlignment.Center,
            IsThumbToolTipEnabled = false
        };
        Canvas.SetZIndex(slider, 1);
        FrameworkElement? FindNamedElement(DependencyObject parent, string name)
        {
            var childCount = VisualTreeHelper.GetChildrenCount(parent);
            for (var index = 0; index < childCount; index++)
            {
                var child = VisualTreeHelper.GetChild(parent, index);
                if (child is FrameworkElement element && element.Name == name) return element;
                var match = FindNamedElement(child, name);
                if (match is not null) return match;
            }
            return null;
        }
        void AlignDetentToTrack()
        {
            var track = FindNamedElement(slider, "HorizontalTrackRect");
            if (track is null || sliderHost.ActualWidth <= 0 || sliderHost.ActualHeight <= 0) return;

            try
            {
                var trackCenter = track.TransformToVisual(sliderHost).TransformPoint(
                    new Windows.Foundation.Point(track.ActualWidth / 2, track.ActualHeight / 2));
                centerDetent.RenderTransform = new TranslateTransform
                {
                    X = trackCenter.X - sliderHost.ActualWidth / 2,
                    Y = trackCenter.Y - sliderHost.ActualHeight / 2
                };
            }
            catch (InvalidOperationException)
            {
                // The template may be detached while the flyout is closing.
            }
        }
        void UpdatePitchBar()
        {
            var track = FindNamedElement(slider, "HorizontalTrackRect");
            if (track is null || sliderHost.ActualWidth <= 0) return;
            try
            {
                var origin = track.TransformToVisual(sliderHost).TransformPoint(new Windows.Foundation.Point(0, 0));
                double trackLeft = origin.X;
                double trackW = track.ActualWidth;
                const double anchorValue = 0;
                double anchorT = Math.Clamp((anchorValue - slider.Minimum) / (slider.Maximum - slider.Minimum), 0, 1);
                double anchorX = trackLeft + anchorT * trackW;
                double t = Math.Clamp((slider.Value - slider.Minimum) / (slider.Maximum - slider.Minimum), 0, 1);
                double thumbX = trackLeft + t * trackW;
                double hostW = sliderHost.ActualWidth;
                if (Math.Abs(slider.Value - anchorValue) < 1e-4 || Math.Abs(thumbX - anchorX) < 1.0)
                {
                    pitchBar.Visibility = Visibility.Collapsed;
                    return;
                }
                pitchBar.Visibility = Visibility.Visible;
                pitchBar.Margin = slider.Value < anchorValue
                    ? new Thickness(thumbX, 0, hostW - anchorX, 0)
                    : new Thickness(anchorX, 0, hostW - thumbX, 0);
            }
            catch (InvalidOperationException)
            {
                // The template may be detached while the flyout is closing.
            }
        }
        slider.Loaded += (_, _) =>
        {
            AlignDetentToTrack();
            if (FindNamedElement(slider, "HorizontalDecreaseRect") is FrameworkElement decrease)
                decrease.Opacity = 0;
            UpdatePitchBar();
        };
        slider.SizeChanged += (_, _) =>
        {
            AlignDetentToTrack();
            UpdatePitchBar();
        };
        slider.Value = isPitch ? Math.Clamp(player.Pitch / 12d, -1, 1) : Math.Clamp(Math.Log2(Math.Clamp(_player!.PlaybackSpeed, 0.5f, 2f)), -1, 1);
        var input = new TextBox
        {
            Text = (isPitch ? Math.Pow(2, player.Pitch / 12d) : _player!.PlaybackSpeed).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
            Width = 58,
            Height = 30,
            MinHeight = 0,
            MaxLength = 5,
            FontSize = 13,
            FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
            Foreground = BrushFromHex("#FFFFFFFF"),
            Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            TextAlignment = TextAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)Resources["SpeedPitchCenteredTextBoxStyle"]
        };
        var updatingText = false;
        void SetPlayerValue(double logarithmicValue)
        {
            var multiplier = Math.Pow(2, Math.Clamp(logarithmicValue, -1, 1));
            if (isPitch) player.Pitch = (float)(Math.Log2(multiplier) * 12d);
            else _player!.PlaybackSpeed = (float)multiplier;
            updatingText = true;
            input.Text = multiplier.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            updatingText = false;
            UpdatePitchBar();
        }
        var pointerDragging = false;
        var snappingToCenter = false;
        slider.PointerPressed += (_, _) => pointerDragging = true;
        slider.PointerReleased += (_, _) => pointerDragging = false;
        slider.PointerCanceled += (_, _) => pointerDragging = false;
        slider.PointerCaptureLost += (_, _) => pointerDragging = false;
        slider.ValueChanged += (_, args) =>
        {
            // Bar geometry first: the snap guard below must never skip it, so
            // programmatic center snaps/resets can't leave a stale segment.
            UpdatePitchBar();
            var value = args.NewValue;
            var multiplier = Math.Pow(2, value);
            double snapLo = isPitch ? 0.96 : 0.97;
            double snapHi = isPitch ? 1.04 : 1.03;
            if (pointerDragging && !snappingToCenter && multiplier >= snapLo && multiplier <= snapHi)
            {
                if (Math.Abs(value) > 0.0001)
                {
                    snappingToCenter = true;
                    slider.Value = 0;
                    snappingToCenter = false;
                    slider.DispatcherQueue.TryEnqueue(() => UpdatePitchBar());
                    return;
                }
            }

            SetPlayerValue(value);
        };
        System.ComponentModel.PropertyChangedEventHandler valueChanged = (_, args) =>
        {
            var propertyName = isPitch ? nameof(PlayerViewModel.Pitch) : nameof(PlayerViewModel.PlaybackSpeed);
            if (args.PropertyName != propertyName) return;
            var logarithmicValue = isPitch ? Math.Clamp(player.Pitch / 12d, -1, 1) : Math.Clamp(Math.Log2(Math.Clamp(player.PlaybackSpeed, 0.5f, 2f)), -1, 1);
            if (Math.Abs(slider.Value - logarithmicValue) > 0.0001) slider.Value = logarithmicValue;
            var multiplier = isPitch ? Math.Pow(2, player.Pitch / 12d) : player.PlaybackSpeed;
            var formatted = multiplier.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            if (input.Text != formatted)
            {
                updatingText = true;
                input.Text = formatted;
                updatingText = false;
            }
        };
        player.PropertyChanged += valueChanged;
        _speedPitchValueHandlers.Add(valueChanged);
        void CommitInput()
        {
            if (!double.TryParse(input.Text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value))
                value = isPitch ? Math.Pow(2, player.Pitch / 12d) : _player!.PlaybackSpeed;
            value = Math.Clamp(value, 0.5, 2.0);
            var log = Math.Log2(value);
            // Text entry is intentionally not subject to the slider's magnetic snap zone.
            pointerDragging = false;
            slider.Value = log;
            SetPlayerValue(log);
        }
        input.LostFocus += (_, _) => { if (!updatingText) CommitInput(); };
        input.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Enter)
            {
                CommitInput();
                input.SelectionStart = input.Text.Length;
                args.Handled = true;
            }
            else if (args.Key == Windows.System.VirtualKey.Escape)
            {
                input.Text = (isPitch ? Math.Pow(2, player.Pitch / 12d) : _player!.PlaybackSpeed).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
                args.Handled = true;
            }
        };
        sliderHost.Children.Add(slider);
        Grid.SetColumn(sliderHost, 1);
        Grid.SetColumn(input, 2);
        row.Children.Add(sliderHost);
        row.Children.Add(input);
        parent.Children.Add(row);
    }

    public void ShowSoundEffects()
    {
        if (_equalizer is null || _audioEngine is null || _settings is null) return;
        var body = new StackPanel { Spacing = 10 };
        var presets = new Grid { ColumnSpacing = 8, RowSpacing = 8, Margin = new Thickness(0, 0, 0, 2) };
        for (int column = 0; column < 3; column++) presets.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int row = 0; row < 2; row++) presets.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        string[] titles = ["Electronic Tube", "3D Rotate", "Tone Low", "Surround", "Magic Sound", "Live Treble"];
        string[] subtitles = ["Harmonic saturation", "Spatial rotation", "Car Bass & Chamber Reverb", "Stereo field widening", "Flanger & Sparkle Shimmer", "High shelf boost"];
        var presetButtons = new List<Button>();
        for (int i = 0; i < titles.Length; i++)
        {
            int effectIndex = i;
            var text = new StackPanel { Spacing = 3, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock { Text = titles[i], FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center });
            text.Children.Add(new TextBlock { Text = subtitles[i], FontSize = 11, Opacity = 0.68, HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button { Content = text, Height = 76, Padding = new Thickness(8, 5, 8, 5), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(12), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255)), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(34, 255, 255, 255)), BorderThickness = new Thickness(1.5) };
            button.Click += (_, _) => _equalizer.CurrentSoundEffect = _equalizer.CurrentSoundEffect == effectIndex ? -1 : effectIndex;
            presetButtons.Add(button);
            Grid.SetColumn(button, i % 3); Grid.SetRow(button, i / 3); presets.Children.Add(button);
        }
        void UpdatePresetCards()
        {
            for (int i = 0; i < presetButtons.Count; i++)
            {
                bool selected = _equalizer.CurrentSoundEffect == i;
                presetButtons[i].Background = selected ? BrushFromHex("#1829B6F6") : new SolidColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255));
                presetButtons[i].BorderBrush = selected ? BrushFromHex("#FF29B6F6") : new SolidColorBrush(Windows.UI.Color.FromArgb(32, 255, 255, 255));
            }
        }
        if (_effectChangedHandler is not null) _equalizer.PropertyChanged -= _effectChangedHandler;
        _effectChangedHandler = (_, args) =>
        {
            if (args.PropertyName == nameof(EqualizerViewModel.CurrentSoundEffect)) UpdatePresetCards();
        };
        _equalizer.PropertyChanged += _effectChangedHandler;
        UpdatePresetCards();
        body.Children.Add(presets);
        body.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(38, 255, 255, 255)), Margin = new Thickness(0, 4, 0, 3) });
        body.Children.Add(new TextBlock { Text = "ACOUSTIC ENHANCEMENTS", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Opacity = 0.72, Margin = new Thickness(3, 0, 0, 0) });

        var top = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 3; i++) top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.Children.Add(EffectCard("Bass Boost", "BassBoostEnabled", "BassBoostStrength", 0, _equalizer));
        top.Children.Add(EffectCard("3DVr", "VirtualizerEnabled", "VirtualizerStrength", 1, _equalizer, "3D Virtualizer"));
        var balanceCard = Card();
        var balanceStack = (StackPanel)balanceCard.Child;
        var balanceHeader = new Grid { ColumnSpacing = 6, MinHeight = 28, VerticalAlignment = VerticalAlignment.Center };
        balanceHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        balanceHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        balanceHeader.Children.Add(new TextBlock { Text = "L/R Balance", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var balanceReadout = new TextBlock { FontSize = 12, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center };
        var balanceReset = new Button { Content = balanceReadout, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0), Padding = new Thickness(0), MinWidth = 0, MinHeight = 0, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        ToolTipService.SetToolTip(balanceReset, "Click to center balance");
        Grid.SetColumn(balanceReset, 1);
        balanceHeader.Children.Add(balanceReset);
        balanceStack.Children.Add(balanceHeader);
        var balanceSection = new StackPanel { Spacing = 2 };
        balanceSection.Children.Add(new TextBlock { Text = "Channel", FontSize = 12, Opacity = 0.8 });
        var balanceHost = new Grid { Height = 30, VerticalAlignment = VerticalAlignment.Center };
        var balanceBar = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Height = 4,
            Fill = BrushFromHex("#FF38BDF8"),
            RadiusX = 2,
            RadiusY = 2,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        balanceHost.Children.Add(balanceBar);
        var balance = new Slider { Style = SharedHorizontalSliderStyle, Minimum = -1, Maximum = 1, StepFrequency = 0.01, Value = _audioEngine.Balance };
        balanceHost.Children.Add(balance);
        double thumbHalfInset = 11;
        void UpdateBipolarBar()
        {
            double hostW = balanceHost.ActualWidth;
            double mid = (balance.Minimum + balance.Maximum) / 2.0;
            if (hostW <= 2 * thumbHalfInset || balance.Maximum <= balance.Minimum) { balanceBar.Margin = new Thickness(hostW / 2, 0, hostW / 2, 0); return; }
            double centerX = hostW / 2.0;
            double t = Math.Clamp((balance.Value - balance.Minimum) / (balance.Maximum - balance.Minimum), 0, 1);
            double thumbCenterX = thumbHalfInset + t * (hostW - 2 * thumbHalfInset);
            balanceBar.Margin = balance.Value < mid
                ? new Thickness(thumbCenterX, 0, hostW - centerX, 0)
                : balance.Value > mid
                    ? new Thickness(centerX, 0, hostW - thumbCenterX, 0)
                    : new Thickness(centerX, 0, hostW - centerX, 0);
        }
        void UpdateBalanceReadout()
        {
            double v = balance.Value;
            balanceReadout.Text = Math.Abs(v) < 0.005 ? "Center" : v < 0 ? $"L {Math.Round(Math.Abs(v) * 100)}%" : $"R {Math.Round(v * 100)}%";
        }
        var balanceSnapping = false;
        balance.ValueChanged += (_, e) =>
        {
            double mid = (balance.Minimum + balance.Maximum) / 2.0;
            if (!balanceSnapping && Math.Abs(e.NewValue - mid) <= 0.04 * (balance.Maximum - balance.Minimum))
            {
                balanceSnapping = true;
                balance.Value = mid;
                balanceSnapping = false;
                return;
            }
            _audioEngine.Balance = (float)e.NewValue;
            _settings.Balance = (float)e.NewValue;
            UpdateBalanceReadout();
            UpdateBipolarBar();
        };
        // No DoubleTapped reset (second click to fine-tune must not recenter).
        balanceReset.Click += (_, _) => balance.Value = 0;
        balance.Loaded += (_, _) =>
        {
            balance.ApplyTemplate();
            // Hide (do not collapse) the template's left-anchored decrease fill:
            // its Auto column drives thumb travel. The center-origin bar above
            // replaces it visually.
            if (FindNamedDescendant(balance, "HorizontalDecreaseRect") is FrameworkElement decrease)
                decrease.Opacity = 0;
            if (FindNamedDescendant(balance, "HorizontalThumb") is FrameworkElement thumb)
            {
                if (thumb.ActualWidth > 0) thumbHalfInset = thumb.ActualWidth / 2;
                thumb.SizeChanged += (_, _) =>
                {
                    if (thumb.ActualWidth > 0) thumbHalfInset = thumb.ActualWidth / 2;
                    UpdateBipolarBar();
                };
            }
            UpdateBipolarBar();
        };
        balance.SizeChanged += (_, _) => UpdateBipolarBar();
        balanceHost.SizeChanged += (_, _) => UpdateBipolarBar();
        UpdateBalanceReadout();
        balanceSection.Children.Add(balanceHost);
        balanceStack.Children.Add(balanceSection);
        Grid.SetColumn(balanceCard, 2); top.Children.Add(balanceCard);
        body.Children.Add(top);

        var bottom = new Grid { ColumnSpacing = 8 };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var reverb = Card();
        var reverbEnabled = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 0 };
        Bind(reverbEnabled, ToggleSwitch.IsOnProperty, _equalizer, "ReverbEnabled");
        SyncCardActive(reverb, reverbEnabled);
        var reverbStack = (StackPanel)reverb.Child;
        reverbStack.Spacing = 0;
        reverbStack.Children.Add(CardHeaderRow("Reverb", reverbEnabled));
        var reverbPreset = new ComboBox { ItemsSource = Enum.GetValues<ReverbPreset>(), HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 12, 0, 0) };
        Bind(reverbPreset, Selector.SelectedItemProperty, _equalizer, "ReverbPreset");
        SyncChildEnabled(reverbEnabled, reverbPreset);
        reverbStack.Children.Add(reverbPreset);
        Grid.SetColumn(reverb, 0); bottom.Children.Add(reverb);
        var loudness = Card();
        var loudnessEnabled = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 0 };
        Bind(loudnessEnabled, ToggleSwitch.IsOnProperty, _equalizer, "LoudnessEnabled");
        SyncCardActive(loudness, loudnessEnabled);
        var loudnessStack = (StackPanel)loudness.Child;
        loudnessStack.Children.Add(CardHeaderRow("Loudness", loudnessEnabled));
        var loudnessGain = LabeledSlider("Gain", -12, 12, _equalizer, "LoudnessGain");
        SyncChildEnabled(loudnessEnabled, (FrameworkElement)loudnessGain);
        loudnessStack.Children.Add(loudnessGain);
        Grid.SetColumn(loudness, 1); bottom.Children.Add(loudness);
        body.Children.Add(bottom);
        Show("Sound Effects & Acoustic Controls", 700, body, "#FF1A1D24", "#33FFFFFF", 24);
    }

    public void ShowMoreActions(UIElement? anchor = null)
    {
        if (_player is null) return;
        var track = _player.CurrentTrack;
        if (track is null) return;
        var menu = new MenuFlyout();
        void Sep() => menu.Items.Add(new MenuFlyoutSeparator());
        var dangerBrush = BrushFromHex("#FFFF5C5C");
        MenuFlyoutItem Item(string text, string glyph, string tag, bool danger = false)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Tag = tag,
                Icon = new FontIcon
                {
                    Glyph = glyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
                    FontSize = 16,
                    Foreground = danger ? dangerBrush : BrushFromHex("#FFD0D7E5"),
                },
            };
            if (danger) item.Foreground = dangerBrush;
            item.Click += (_, _) => MoreActionRequested?.Invoke(track, tag);
            return item;
        }
        menu.Items.Add(Item("Add to playlist", "\uE710", "Add to"));
        menu.Items.Add(Item("Go to artist", "\uE77B", "Artist"));
        menu.Items.Add(Item("Go to album", "\uE93C", "Album"));
        Sep();
        menu.Items.Add(Item("Sleep timer", "\uE916", "Timer"));
        menu.Items.Add(Item("Edit artwork", "\uE8B9", "Artwork"));
        menu.Items.Add(Item("Set as ringtone", "\uE7E7", "Ringtone"));
        menu.Items.Add(Item("Details", "\uE946", "Info"));
        menu.Items.Add(Item("Share", "\uE72D", "Share"));
        Sep();
        var hideItem = new MenuFlyoutItem { Text = "Hide", Tag = "Hide", Icon = EyeMenuIcon.Create(off: true) };
        hideItem.Click += (_, _) => TrackRowActionRequested?.Invoke(track, "Hide");
        menu.Items.Add(hideItem);
        menu.Items.Add(Item("Delete", "\uE74D", "Delete", danger: true));
        ShowMenuAt(menu, anchor, FlyoutPlacementMode.TopEdgeAlignedRight);
    }

    public void ShowTrackRowActions(MusicTrack track, UIElement? anchor = null)
    {
        if (track.IsHidden)
        {
            // Hidden items (Folders eye-on only): Restore is the ONLY action.
            var restoreMenu = new MenuFlyout();
            var restoreItem = new MenuFlyoutItem
            {
                Text = "Restore",
                Icon = EyeMenuIcon.Create(off: false, BrushFromHex("#FFD0D7E5")),
            };
            restoreItem.Click += (_, _) => TrackRowActionRequested?.Invoke(track, "Restore");
            restoreMenu.Items.Add(restoreItem);
            ShowMenuAt(restoreMenu, anchor, FlyoutPlacementMode.BottomEdgeAlignedRight);
            return;
        }

        var menu = new MenuFlyout();
        void Sep() => menu.Items.Add(new MenuFlyoutSeparator());
        var dangerBrush = BrushFromHex("#FFFF5C5C");
        MenuFlyoutItem Item(string text, string glyph, string tag, bool danger = false)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Tag = tag,
                Icon = new FontIcon
                {
                    Glyph = glyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
                    FontSize = 16,
                    Foreground = danger ? dangerBrush : BrushFromHex("#FFD0D7E5"),
                },
            };
            if (danger) item.Foreground = dangerBrush;
            item.Click += (_, _) => TrackRowActionRequested?.Invoke(track, tag);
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
        Sep();
        menu.Items.Add(Item("Delete", "\uE74D", "Delete", danger: true));
        ShowMenuAt(menu, anchor, FlyoutPlacementMode.BottomEdgeAlignedRight);
    }

    // Dedicated Playlist Details track menu: ONLY Play / Play Next /
    // Add to Queue / Remove from Playlist. General library items (Details,
    // artwork, trim, ringtone, share, hide, delete, favorites…) are excluded.
    public void ShowPlaylistTrackRowActions(MusicTrack track, UIElement? anchor = null)
    {
        var menu = new MenuFlyout();
        void Sep() => menu.Items.Add(new MenuFlyoutSeparator());
        var dangerBrush = BrushFromHex("#FFFF5C5C");
        MenuFlyoutItem Item(string text, string glyph, string tag, bool danger = false)
        {
            var item = new MenuFlyoutItem
            {
                Text = text,
                Tag = tag,
                Icon = new FontIcon
                {
                    Glyph = glyph,
                    FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
                    FontSize = 16,
                    Foreground = danger ? dangerBrush : BrushFromHex("#FFD0D7E5"),
                },
            };
            if (danger) item.Foreground = dangerBrush;
            item.Click += (_, _) => TrackRowActionRequested?.Invoke(track, tag);
            return item;
        }
        menu.Items.Add(Item("Play", "\uE768", "Play"));
        menu.Items.Add(Item("Play next", "\uE893", "Play next"));
        menu.Items.Add(Item("Add to queue", "\uE8B5", "Enqueue"));
        Sep();
        menu.Items.Add(Item("Remove from Playlist", "\uE74D", "RemoveFromPlaylist", danger: true));
        ShowMenuAt(menu, anchor, FlyoutPlacementMode.BottomEdgeAlignedRight);
    }

    private static void ShowMenuAt(MenuFlyout menu, UIElement? anchor, FlyoutPlacementMode placement)
    {
        if (anchor is null) return;
        menu.ShowAt(anchor, new FlyoutShowOptions { Placement = placement });
    }

    private void ShowSheet(UIElement content, string title, string backdropColor)
    {
        OverlayTitle.Text = title;
        OverlayHeader.Visibility = Visibility.Collapsed;
        Backdrop.Background = BrushFromHex(backdropColor);
        PanelSurface.Width = Math.Min(440, Math.Max(360, (OverlayRoot.ActualWidth > 0 ? OverlayRoot.ActualWidth : 440) - 24));
        PanelSurface.MaxWidth = 480; PanelSurface.MaxHeight = Math.Max(300, (OverlayRoot.ActualHeight > 0 ? OverlayRoot.ActualHeight : 800) - 48);
        PanelSurface.HorizontalAlignment = HorizontalAlignment.Center; PanelSurface.VerticalAlignment = VerticalAlignment.Bottom;
        PanelSurface.Background = BrushFromHex("#E61A1E26"); PanelSurface.BorderThickness = new Thickness(1); PanelSurface.CornerRadius = new CornerRadius(20); PanelSurface.Padding = new Thickness(32, 24, 32, 24); PanelSurface.Margin = new Thickness(0, 0, 0, 24);
        OverlayScrollViewer.MaxHeight = 680;
        OverlayContent.Content = content; Visibility = Visibility.Visible;
        AnimatePanelEntrance();
        OverlayRoot.Focus(FocusState.Programmatic);
    }

    public void ShowRelatedLyrics(string initialQuery)
    {
        var body = new StackPanel { Spacing = 12 };
        var trackName = new TextBox { Text = initialQuery, MaxLength = 200, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Header = "Track or search terms" };
        body.Children.Add(trackName);
        body.Children.Add(new TextBlock { Text = "Search online, open a local .lrc file, or edit the lyrics for this track.", TextWrapping = TextWrapping.Wrap, Opacity = 0.68, Margin = new Thickness(0, 0, 0, 6) });
        var actions = new Grid { ColumnSpacing = 16 };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        AddLinkButton(actions, "EDIT", 0, () => RelatedLyricsActionRequested?.Invoke("edit", trackName.Text.Trim()));
        AddLinkButton(actions, "ONLINE", 2, () => RelatedLyricsActionRequested?.Invoke("online", trackName.Text.Trim()));
        AddLinkButton(actions, "LOCAL", 3, () => RelatedLyricsActionRequested?.Invoke("local", trackName.Text.Trim()));
        body.Children.Add(actions);
        Show("Related Lyrics", 390, body);
    }

    public void ShowLyricsStyle()
    {
        if (_settings is null) return;
        var body = new StackPanel { Spacing = 0 };
        var lyricsHeader = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 16) };
        lyricsHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lyricsHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lyricsHeader.Children.Add(new TextBlock { Text = "Lyrics Appearance", FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var lyricsClose = new Button { Width = 32, Height = 32, Padding = new Thickness(0), CornerRadius = new CornerRadius(16), Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Content = new FontIcon { Glyph = "\uE8BB", FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13 } };
        lyricsClose.Click += (_, _) => Close();
        lyricsClose.PointerEntered += (_, _) => lyricsClose.Background = BrushFromHex("#14FFFFFF");
        lyricsClose.PointerExited += (_, _) => lyricsClose.Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255));
        Grid.SetColumn(lyricsClose, 1);
        lyricsHeader.Children.Add(lyricsClose);
        body.Children.Add(lyricsHeader);
        var sizeRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 16), MinHeight = 30, VerticalAlignment = VerticalAlignment.Center };
        sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(32) });
        sizeRow.Children.Add(new TextBlock { Text = "T−", Foreground = BrushFromHex("#99FFFFFF"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var fontSize = new Slider { Style = SharedHorizontalSliderStyle, Minimum = 12, Maximum = 40, StepFrequency = 1, VerticalAlignment = VerticalAlignment.Center, Value = _settings.LyricsFontSize };
        fontSize.ValueChanged += (_, e) => { if (_settings is not null) { _settings.LyricsFontSize = (int)Math.Round(e.NewValue); RaiseLyricsAppearanceChanged(); } };
        Grid.SetColumn(fontSize, 1); sizeRow.Children.Add(fontSize);
        var plus = new TextBlock { Text = "T+", Foreground = BrushFromHex("#99FFFFFF"), FontSize = 13, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(plus, 2); sizeRow.Children.Add(plus); body.Children.Add(sizeRow);

        var colorRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 16) };
        colorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        colorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        colorRow.Children.Add(new TextBlock { Text = "Color", VerticalAlignment = VerticalAlignment.Center, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        var colors = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        string[] wpfColors = ["#FFFF5A5A", "#FF4CD964", "#FF4A90D9", "#FF5AC8FA", "#FFFFCF4D", "#FFFF9500", "#FFFFFFFF"];
        var swatches = new List<Border>();
        foreach (string color in wpfColors)
        {
            var swatch = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(6), Background = BrushFromHex(color), BorderBrush = BrushFromHex("#00FFFFFF"), BorderThickness = new Thickness(2), Margin = new Thickness(4, 0, 4, 0), Tag = color };
            swatch.Tapped += (_, _) => { if (_settings is null) return; _settings.LyricsColor = color; UpdateSwatches(swatches, color); RaiseLyricsAppearanceChanged(); };
            swatches.Add(swatch); colors.Children.Add(swatch);
        }
        UpdateSwatches(swatches, _settings.LyricsColor);
        Grid.SetColumn(colors, 1); colorRow.Children.Add(colors); body.Children.Add(colorRow);

        var styleRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 16) };
        styleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        styleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        styleRow.Children.Add(new TextBlock { Text = "Font Styles", VerticalAlignment = VerticalAlignment.Center, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        // Same four options as the WPF popup, now in a dropdown so the row
        // can never overflow the card.
        string[] styleOptions = ["Normal", "Italic", "Medium", "Bold"];
        string currentStyle = styleOptions.Contains(_settings.LyricsFontStyle) ? _settings.LyricsFontStyle : "Normal";
        var styleCombo = new ComboBox
        {
            ItemsSource = styleOptions,
            SelectedItem = currentStyle,
            Width = 150,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        styleCombo.SelectionChanged += (_, _) =>
        {
            if (_settings is null || styleCombo.SelectedItem is not string style) return;
            _settings.LyricsFontStyle = style;
            RaiseLyricsAppearanceChanged(); // live preview + persistence, as before
        };
        Grid.SetColumn(styleCombo, 1); styleRow.Children.Add(styleCombo); body.Children.Add(styleRow);

        var desktopRow = new Grid { ColumnSpacing = 8, Margin = new Thickness(0, 0, 0, 16) };
        desktopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        desktopRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        desktopRow.Children.Add(new TextBlock { Text = "Desktop lyrics", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        // Strip WinUI's reserved On/Off label space so the switch sits flush
        // right, aligned with the Font Styles ComboBox and speed button above.
        var desktop = new ToggleSwitch
        {
            IsOn = _settings.ShowDesktopLyrics,
            OnContent = string.Empty,
            OffContent = string.Empty,
            MinWidth = 0,
            Margin = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        desktop.Toggled += (_, _) => { if (_settings is not null) _settings.ShowDesktopLyrics = desktop.IsOn; };
        Grid.SetColumn(desktop, 1); desktopRow.Children.Add(desktop); body.Children.Add(desktopRow);

        var speedRow = new Grid { ColumnSpacing = 8 };
        speedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        speedRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        speedRow.Children.Add(new TextBlock { Text = "Adjust lyrics speed", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        var speedButton = new Button { Content = FormatLyricsSpeed(_settings.LyricsSpeedOffset), Padding = new Thickness(10, 4, 10, 4), Background = BrushFromHex("#1AFFFFFF"), BorderThickness = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
        _lyricsSpeedRowButton = speedButton;
        speedButton.Click += (_, _) => ShowLyricsSpeed();
        Grid.SetColumn(speedButton, 1); speedRow.Children.Add(speedButton); body.Children.Add(speedRow);
        ShowSheet(body, string.Empty, "#AA000000");
        RaiseLyricsAppearanceChanged();
    }

    private void ShowLyricsSpeed()
    {
        if (_settings is null) return;
        var body = new StackPanel { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center };
        var title = new TextBlock { Text = $"Lyrics speed : {FormatLyricsSpeed(_settings.LyricsSpeedOffset)}", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
        body.Children.Add(title);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center };
        AddSpeedAction(row, "‹", "-0.1S", -0.1, title); AddSpeedAction(row, "↻", "Undo", null, title); AddSpeedAction(row, "›", "+0.1S", 0.1, title);
        body.Children.Add(row);
        var close = new Button { Content = "Close", Foreground = BrushFromHex("#FF5396FF"), HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(20, 8, 20, 8), Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0) };
        close.Click += (_, _) => ShowLyricsStyle(); body.Children.Add(close);
        Show("Lyrics speed", 360, body);
    }

    private void AddSpeedAction(Panel parent, string glyph, string label, double? delta, TextBlock title)
    {
        var content = new StackPanel { Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(new FontIcon { Glyph = glyph, FontSize = 24, HorizontalAlignment = HorizontalAlignment.Center });
        content.Children.Add(new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button { Width = 82, Padding = new Thickness(8), Background = new SolidColorBrush(Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0), Content = content };
        button.Click += (_, _) =>
        {
            if (_settings is null) return;
            // Round to 0.1 to avoid float drift (-0.30000000000000004).
            _settings.LyricsSpeedOffset = delta.HasValue ? Math.Round(_settings.LyricsSpeedOffset + delta.Value, 1) : 0;
            // Apply to real sync (same sign convention as WPF) and refresh
            // both labels immediately.
            if (_player is not null) _player.LyricsOffsetSeconds = _settings.LyricsSpeedOffset;
            title.Text = $"Lyrics speed : {FormatLyricsSpeed(_settings.LyricsSpeedOffset)}";
            if (_lyricsSpeedRowButton is not null)
                _lyricsSpeedRowButton.Content = FormatLyricsSpeed(_settings.LyricsSpeedOffset);
        };
        parent.Children.Add(button);
    }

    private static string FormatLyricsSpeed(double offset) => offset == 0 ? "Normal" : $"{offset:+0.0;-0.0}S";
    private static void UpdateSwatches(IEnumerable<Border> swatches, string selected)
    {
        foreach (var swatch in swatches) swatch.BorderBrush = BrushFromHex((string)swatch.Tag == selected ? "#FFFFFFFF" : "#00FFFFFF");
    }


    public void ShowLyricsEditor(MusicTrack? track)
    {
        if (_lyricsFiles is null || track is null || string.IsNullOrWhiteSpace(track.FilePath)) return;
        _lyricsEditPath = System.IO.Path.ChangeExtension(track.FilePath, ".lrc");
        try
        {
            var (text, _) = _lyricsFiles.OpenForEditing(_lyricsEditPath);
            var body = new StackPanel { Spacing = 10 };
            body.Children.Add(new TextBlock { Text = _lyricsEditPath, FontSize = 11, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis });
            // WinUI quirk: AcceptsReturn and the sizing/scroll properties must
            // be set BEFORE Text is assigned, or the TextBox treats the value
            // as single-line and keeps only the first line.
            var editor = new TextBox
            {
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MaxLength = 0, // unlimited
                MinHeight = 320,
                MaxHeight = 520,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 13
            };
            ScrollViewer.SetVerticalScrollBarVisibility(editor, ScrollBarVisibility.Auto);
            ScrollViewer.SetHorizontalScrollBarVisibility(editor, ScrollBarVisibility.Disabled);
            // TextBox.Text in WinUI uses CR as its line separator; normalize so
            // every [mm:ss.xx] line from the file is preserved and displayed.
            editor.Text = text.Replace("\r\n", "\r").Replace('\n', '\r');
            body.Children.Add(editor);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
            // Cancel never writes or deletes anything: opening the editor no
            // longer creates the .lrc, so there is no draft to clean up.
            var cancel = new Button { Content = "Cancel" }; cancel.Click += (_, _) => Close();
            var save = new Button { Content = "Save", Style = (Style)Application.Current.Resources["AccentButtonStyle"] }; save.Click += (_, _) => SaveLyrics(editor.Text);
            actions.Children.Add(cancel); actions.Children.Add(save); body.Children.Add(actions);
            Show("Edit Lyrics", 620, body);
        }
        catch (Exception ex) { ErrorRequested?.Invoke("Edit lyrics", ex.Message); }
    }

    public void LoadLyricsFile(string path)
    {
        if (_player is null) return;
        var parser = new LyricParser();
        parser.LoadFromFile(path);
        if (parser.Lines.Count == 0)
        {
            ErrorRequested?.Invoke("Open lyrics", "No lyric lines were found in that .lrc file.");
            return;
        }
        _player.Lyrics.ReplaceAll(parser.Lines);
        _player.HasLyrics = true;
        _player.CurrentLyricIndex = -1;
        Close();
    }

    public void Close()
    {
        if (_isClosing || Visibility != Visibility.Visible) return;
        _isClosing = true;
        ClearSpeedPitchHandlers();
        if (_equalizer is not null && _equalizerValueHandler is not null) _equalizer.PropertyChanged -= _equalizerValueHandler;
        if (_equalizer is not null && _effectChangedHandler is not null) _equalizer.PropertyChanged -= _effectChangedHandler;
        _equalizerValueHandler = null;
        _effectChangedHandler = null;
        PanelSurface.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        var scale = PanelSurface.RenderTransform as ScaleTransform ?? new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        PanelSurface.RenderTransform = scale;
        var ease = new ExponentialEase { EasingMode = EasingMode.EaseIn };
        var storyboard = new Storyboard();
        DoubleAnimation ScaleAnim(string property) => new() { From = property == "ScaleX" ? scale.ScaleX : scale.ScaleY, To = 0.96, Duration = TimeSpan.FromMilliseconds(120), EnableDependentAnimation = true, EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        var scaleX = ScaleAnim("ScaleX");
        Storyboard.SetTarget(scaleX, scale); Storyboard.SetTargetProperty(scaleX, "ScaleX");
        var scaleY = ScaleAnim("ScaleY");
        Storyboard.SetTarget(scaleY, scale); Storyboard.SetTargetProperty(scaleY, "ScaleY");
        var panelOpacity = new DoubleAnimation { From = PanelSurface.Opacity, To = 0, Duration = TimeSpan.FromMilliseconds(120), EnableDependentAnimation = true, EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(panelOpacity, PanelSurface); Storyboard.SetTargetProperty(panelOpacity, "Opacity");
        var backdropOpacity = new DoubleAnimation { From = Backdrop.Opacity, To = 0, Duration = TimeSpan.FromMilliseconds(120), EnableDependentAnimation = true, EasingFunction = ease, FillBehavior = FillBehavior.HoldEnd };
        Storyboard.SetTarget(backdropOpacity, Backdrop); Storyboard.SetTargetProperty(backdropOpacity, "Opacity");
        storyboard.Children.Add(scaleX); storyboard.Children.Add(scaleY); storyboard.Children.Add(panelOpacity); storyboard.Children.Add(backdropOpacity);
        storyboard.Completed += (_, _) =>
        {
            storyboard.Stop();
            Visibility = Visibility.Collapsed;
            OverlayContent.Content = null;
            PanelSurface.RenderTransform = null;
            PanelSurface.Opacity = 1;
            Backdrop.Opacity = 1;
            _isClosing = false;
            OverlayRoot.Focus(FocusState.Programmatic);
            Closed?.Invoke(this, EventArgs.Empty);
        };
        storyboard.Begin();
    }

    private void ClearSpeedPitchHandlers()
    {
        if (_player is not null)
        {
            if (_speedPitchChangedHandler is not null) _player.PropertyChanged -= _speedPitchChangedHandler;
            foreach (var handler in _speedPitchValueHandlers) _player.PropertyChanged -= handler;
        }
        _speedPitchChangedHandler = null;
        _speedPitchValueHandlers.Clear();
    }

    private void SaveLyrics(string text)
    {
        if (_lyricsFiles is null || string.IsNullOrWhiteSpace(_lyricsEditPath)) return;
        if (_lyricsFiles.IsEmpty(text))
        {
            ErrorRequested?.Invoke("Save lyrics", "Write the lyrics of the song.");
            return;
        }
        try
        {
            _lyricsFiles.Save(_lyricsEditPath, text);
            if (_player is not null)
            {
                var parser = new LyricParser(); parser.LoadFromFile(_lyricsEditPath);
                _player.Lyrics.ReplaceAll(parser.Lines); _player.HasLyrics = parser.Lines.Count > 0; _player.CurrentLyricIndex = -1;
            }
            Close();
        }
        catch (Exception ex) { ErrorRequested?.Invoke("Save lyrics", ex.Message); }
    }

    private void Show(string title, double width, UIElement content, string surface = "#F21A202B", string border = "#40FFFFFF", double padding = 22, bool showHeader = true)
    {
        OverlayHeader.Visibility = showHeader ? Visibility.Visible : Visibility.Collapsed;
        if (PanelSurface.Child is Grid panelGrid) panelGrid.RowSpacing = showHeader ? 12 : 0;
        PanelSurface.HorizontalAlignment = HorizontalAlignment.Left; PanelSurface.VerticalAlignment = VerticalAlignment.Top;
        PanelSurface.Background = BrushFromHex("#E61A1E26");
        PanelSurface.BorderThickness = new Thickness(1);
        PanelSurface.CornerRadius = new CornerRadius(16); PanelSurface.Padding = new Thickness(padding);
        Backdrop.Background = BrushFromHex("#66000000");
        OverlayTitle.Text = title;
        OverlayTitleIcon.Glyph = title.Contains("Equalizer") ? "\uE72C"
            : title.Contains("Sound Effects") ? "\uE8C6"
            : title.Contains("Speed") ? "\uE72C"
            : title.Contains("Lyrics") ? "\uE8C6"
            : "\uE8B5";
        double availableWidth = OverlayRoot.ActualWidth > 0 ? OverlayRoot.ActualWidth : width;
        double availableHeight = OverlayRoot.ActualHeight > 0 ? OverlayRoot.ActualHeight : 828;
        double panelWidth = Math.Min(width, Math.Max(360, availableWidth - 48));
        PanelSurface.Width = panelWidth;
        PanelSurface.MaxWidth = panelWidth;
        PanelSurface.MaxHeight = Math.Max(320, Math.Min(780, availableHeight - 48));
        OverlayContent.Content = content;
        Visibility = Visibility.Visible;
        AnimatePanelEntrance();
        DispatcherQueue.TryEnqueue(UpdatePanelCenter);
        OverlayRoot.Focus(FocusState.Programmatic);
    }

    private void AnimatePanelEntrance()
    {
        PanelSurface.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        var scale = new ScaleTransform { ScaleX = 0.96, ScaleY = 0.96 };
        PanelSurface.RenderTransform = scale;
        PanelSurface.Opacity = 0;
        var ease = new ExponentialEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();
        var scaleX = new DoubleAnimation { From = 0.96, To = 1.0, Duration = TimeSpan.FromMilliseconds(180), EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(scaleX, scale); Storyboard.SetTargetProperty(scaleX, "ScaleX");
        var scaleY = new DoubleAnimation { From = 0.96, To = 1.0, Duration = TimeSpan.FromMilliseconds(180), EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(scaleY, scale); Storyboard.SetTargetProperty(scaleY, "ScaleY");
        var opacity = new DoubleAnimation { From = 0, To = 1, Duration = TimeSpan.FromMilliseconds(180), EnableDependentAnimation = true, EasingFunction = ease };
        Storyboard.SetTarget(opacity, PanelSurface); Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(scaleX); storyboard.Children.Add(scaleY); storyboard.Children.Add(opacity);
        storyboard.Begin();
    }

    private void UpdatePanelCenter()
    {
        if (OverlayRoot.ActualWidth <= 0 || OverlayRoot.ActualHeight <= 0 || PanelSurface.ActualWidth <= 0 || PanelSurface.ActualHeight <= 0) return;
        if (PanelSurface.VerticalAlignment == VerticalAlignment.Bottom) { PanelSurface.Margin = new Thickness(0, 0, 0, 24); return; }
        PanelSurface.Margin = new Thickness(
            Math.Max(0, (OverlayRoot.ActualWidth - PanelSurface.ActualWidth) / 2),
            Math.Max(0, (OverlayRoot.ActualHeight - PanelSurface.ActualHeight) / 2), 0, 0);
    }

    private void RaiseLyricsAppearanceChanged()
    {
        if (_settings is null) return;
        LyricsAppearanceChanged?.Invoke(_settings.LyricsFontSize, _settings.LyricsColor, _settings.LyricsFontStyle);
    }

    private static Border EffectCard(string title, string togglePath, string valuePath, int column, EqualizerViewModel vm, string? tooltipTitle = null)
    {
        var card = Card();
        var toggle = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, MinWidth = 0 };
        Bind(toggle, ToggleSwitch.IsOnProperty, vm, togglePath);
        SyncCardActive(card, toggle);
        var stack = (StackPanel)card.Child;
        stack.Children.Add(CardHeaderRow(title, toggle, tooltipTitle));
        var slider = LabeledSlider("Strength", 0, 1, vm, valuePath);
        SyncChildEnabled(toggle, (FrameworkElement)slider);
        stack.Children.Add(slider);
        Grid.SetColumn(card, column);
        return card;
    }

    private static void SyncCardActive(Border card, ToggleSwitch toggle)
    {
        void Apply()
        {
            bool on = toggle.IsOn;
            card.BorderBrush = BrushFromHex(on ? "#FF29B6F6" : "#1FFFFFFF");
            card.Background = BrushFromHex(on ? "#1829B6F6" : "#14FFFFFF");
        }
        toggle.Toggled += (_, _) => Apply();
        toggle.Loaded += (_, _) => Apply();
    }

    private static void SyncChildEnabled(ToggleSwitch toggle, FrameworkElement child)
    {
        // Element-to-element Binding (Source = toggle) crashed WinUI when the
        // modal opened; plain event sync is crash-proof and loop-free (the
        // toggle's IsOn itself stays TwoWay-bound to the ViewModel/DSP engine).
        // LabeledSlider roots are StackPanels (not Controls), so enable the
        // inner Slider itself in that case.
        void Apply()
        {
            if (child is Control control) control.IsEnabled = toggle.IsOn;
            else if (FindFirstSlider(child) is { } inner) inner.IsEnabled = toggle.IsOn;
        }
        toggle.Toggled += (_, _) => Apply();
        toggle.Loaded += (_, _) => Apply();
    }

    private static Slider? FindFirstSlider(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Slider slider) return slider;
            var match = FindFirstSlider(child);
            if (match != null) return match;
        }
        return null;
    }

    private static FrameworkElement? FindNamedDescendant(DependencyObject parent, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement fe && fe.Name == name) return fe;
            var match = FindNamedDescendant(child, name);
            if (match != null) return match;
        }
        return null;
    }

    private static Grid CardHeaderRow(string title, ToggleSwitch toggle, string? tooltipTitle = null)
    {
        var row = new Grid { ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Center };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleText = new TextBlock
        {
            Text = title,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            MaxLines = 1,
        };
        ToolTipService.SetToolTip(titleText, tooltipTitle ?? title);
        row.Children.Add(titleText);
        toggle.HorizontalAlignment = HorizontalAlignment.Right;
        toggle.Padding = new Thickness(0);
        toggle.Margin = new Thickness(0, -6, 0, -4);
        // ToggleSwitch reserves top height for its (unused) header content;
        // collapse that slot so the switch sits flush in the title row.
        toggle.Loaded += (_, _) =>
        {
            if (FindNamedDescendant(toggle, "HeaderContentPresenter") is FrameworkElement headerPresenter)
                headerPresenter.Visibility = Visibility.Collapsed;
        };
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        return row;
    }

    private static Border Card(string title)
    {
        var card = Card();
        ((StackPanel)card.Child).Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        return card;
    }

    private static Border Card()
    {
        var stack = new StackPanel { Spacing = 12 };
        return new Border { Child = stack, Padding = new Thickness(16, 12, 16, 14), Background = new SolidColorBrush(Windows.UI.Color.FromArgb(20, 255, 255, 255)), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(31, 255, 255, 255)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Margin = new Thickness(2) };
    }

    private static UIElement LabeledSlider(string label, double minimum, double maximum, object source, string path)
    {
        var root = new StackPanel { Spacing = 2 };
        root.Children.Add(new TextBlock { Text = label, FontSize = 12, Opacity = 0.8 });
        var slider = new Slider { Style = SharedHorizontalSliderStyle, Minimum = minimum, Maximum = maximum, StepFrequency = path == "LyricsFontSize" ? 1 : 0.05 };
        Bind(slider, RangeBase.ValueProperty, source, path);
        root.Children.Add(slider);
        return root;
    }

    private static void Bind(FrameworkElement element, DependencyProperty property, object source, string path)
        => element.SetBinding(property, new Binding { Source = source, Path = new PropertyPath(path), Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });

    private static Brush BrushFromHex(string value)
    {
        try
        {
            var color = Color.FromArgb(Convert.ToByte(value.Substring(1, 2), 16), Convert.ToByte(value.Substring(3, 2), 16), Convert.ToByte(value.Substring(5, 2), 16), Convert.ToByte(value.Substring(7, 2), 16));
            return new SolidColorBrush(color);
        }
        catch { return new SolidColorBrush(Windows.UI.Color.FromArgb(255, 240, 192, 64)); }
    }

    private static void AddLinkButton(Grid grid, string label, int column, Action click)
    {
        var button = new Button { Content = label, Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 255, 255, 255)), BorderThickness = new Thickness(0), Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 83, 150, 255)), FontWeight = Microsoft.UI.Text.FontWeights.Bold };
        button.Click += (_, _) => click();
        Grid.SetColumn(button, column); grid.Children.Add(button);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs e) { e.Handled = true; Close(); }
    private void PanelSurface_Tapped(object sender, TappedRoutedEventArgs e) => e.Handled = true;
    private void OverlayRoot_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Escape) { Close(); e.Handled = true; }
    }
}

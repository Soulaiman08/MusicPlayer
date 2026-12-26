using System.Threading;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.Text;

namespace MusicPlayer.WinUI.Controls;

/// <summary>Clips a single-line title and continuously scrolls it when it exceeds its viewport.</summary>
public sealed partial class MarqueeTextControl : UserControl
{
    private const double Gap = 60;
    private const double Speed = 40;
    private const double InitialPauseMilliseconds = 2800;
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(16);

    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(MarqueeTextControl), new PropertyMetadata(string.Empty, OnPresentationChanged));

    public static readonly DependencyProperty MarqueeFontSizeProperty = DependencyProperty.Register(
        nameof(MarqueeFontSize), typeof(double), typeof(MarqueeTextControl), new PropertyMetadata(14d, OnPresentationChanged));

    public static readonly DependencyProperty MarqueeFontWeightProperty = DependencyProperty.Register(
        nameof(MarqueeFontWeight), typeof(FontWeight), typeof(MarqueeTextControl), new PropertyMetadata(Microsoft.UI.Text.FontWeights.Normal, OnPresentationChanged));

    public static readonly DependencyProperty MarqueeForegroundProperty = DependencyProperty.Register(
        nameof(MarqueeForeground), typeof(Brush), typeof(MarqueeTextControl), new PropertyMetadata(null, OnPresentationChanged));

    public static readonly DependencyProperty IsMarqueeActiveProperty = DependencyProperty.Register(
        nameof(IsMarqueeActive), typeof(bool), typeof(MarqueeTextControl), new PropertyMetadata(true, OnActiveChanged));

    private DispatcherQueueTimer? _timer;
    private long _lastTick;
    private double _textWidth;
    private double _offset;
    private double _pauseRemaining;
    private int _animationGeneration;
    private int _timerGeneration;
    private bool _initialized;

    public MarqueeTextControl()
    {
        InitializeComponent();
        _initialized = true;
        ApplyTextStyle();
        UpdateClip();
        IsEnabledChanged += Control_IsEnabledChanged;
        RegisterPropertyChangedCallback(VisibilityProperty, Control_VisibilityChanged);
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public double MarqueeFontSize
    {
        get => (double)GetValue(MarqueeFontSizeProperty);
        set => SetValue(MarqueeFontSizeProperty, value);
    }

    public FontWeight MarqueeFontWeight
    {
        get => (FontWeight)GetValue(MarqueeFontWeightProperty);
        set => SetValue(MarqueeFontWeightProperty, value);
    }

    public Brush? MarqueeForeground
    {
        get => (Brush?)GetValue(MarqueeForegroundProperty);
        set => SetValue(MarqueeForegroundProperty, value);
    }

    public bool IsMarqueeActive
    {
        get => (bool)GetValue(IsMarqueeActiveProperty);
        set => SetValue(IsMarqueeActiveProperty, value);
    }

    private static void OnPresentationChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is MarqueeTextControl control && control._initialized)
            control.RestartMarquee();
    }

    private static void OnActiveChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is not MarqueeTextControl control || !control._initialized) return;
        if (control.IsMarqueeActive) control.RestartMarquee();
        else control.StopMarquee();
    }

    public void RefreshMarquee() => RestartMarquee();

    private void Control_Loaded(object sender, RoutedEventArgs e) => RestartMarquee();

    private void Control_Unloaded(object sender, RoutedEventArgs e) => StopMarquee();

    private void Control_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateClip();
        RestartMarquee();
    }

    private void Control_IsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsEnabled) RestartMarquee();
        else StopMarquee();
    }

    private void Control_VisibilityChanged(DependencyObject sender, DependencyProperty property)
    {
        if (Visibility == Visibility.Visible) RestartMarquee();
        else StopMarquee();
    }

    private void ApplyTextStyle()
    {
        foreach (var textBlock in new[] { PrimaryText, TrailingText })
        {
            textBlock.Text = Text ?? string.Empty;
            textBlock.FontSize = MarqueeFontSize;
            textBlock.FontWeight = MarqueeFontWeight;
            textBlock.Foreground = MarqueeForeground ?? new SolidColorBrush(Windows.UI.Color.FromArgb(255, 255, 255, 255));
            textBlock.TextWrapping = TextWrapping.NoWrap;
            textBlock.TextTrimming = TextTrimming.None;
        }

        MarqueeCanvas.Height = Math.Ceiling(MarqueeFontSize * 1.5);
    }

    private void RestartMarquee()
    {
        int generation = Interlocked.Increment(ref _animationGeneration);
        StopTimerCore();
        ResetPosition();
        ApplyTextStyle();
        UpdateClip();
        EvaluateOverflow(generation, restartCycle: true);

        // Binding and layout updates may arrive in either order. Recheck after the
        // current layout pass, but ignore this work if a newer reset has superseded it.
        DispatcherQueue.GetForCurrentThread()?.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (generation != Volatile.Read(ref _animationGeneration)) return;
            UpdateClip();
            EvaluateOverflow(generation, restartCycle: false);
        });
    }

    private bool CanAnimate => IsLoaded && IsEnabled && Visibility == Visibility.Visible
        && IsMarqueeActive && ActualWidth > 0 && ActualHeight > 0;

    private void EvaluateOverflow(int generation, bool restartCycle)
    {
        if (generation != Volatile.Read(ref _animationGeneration) || !CanAnimate) return;

        PrimaryText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double measuredTextWidth = Math.Max(PrimaryText.DesiredSize.Width, PrimaryText.ActualWidth);
        if (measuredTextWidth <= 0 || measuredTextWidth <= ActualWidth + 2)
        {
            StopTimerCore();
            _textWidth = measuredTextWidth;
            ResetPosition();
            TrailingText.Visibility = Visibility.Collapsed;
            MarqueeCanvas.Width = ActualWidth;
            MarqueeCanvas.Height = ActualHeight;
            return;
        }

        bool widthChanged = Math.Abs(measuredTextWidth - _textWidth) > 0.5;
        _textWidth = measuredTextWidth;
        TrailingText.Visibility = Visibility.Visible;
        Canvas.SetLeft(TrailingText, _textWidth + Gap);
        MarqueeCanvas.Width = _textWidth * 2 + Gap;
        MarqueeCanvas.Height = ActualHeight;

        if (restartCycle || widthChanged || _timer is null)
        {
            StopTimerCore();
            ResetPosition();
            _pauseRemaining = InitialPauseMilliseconds;
            StartTimer(generation);
        }
    }

    private void UpdateClip()
    {
        if (Viewport is null) return;
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight)) };
    }

    private void StartTimer(int generation)
    {
        if (_timer is null)
        {
            _timer = DispatcherQueue.GetForCurrentThread()?.CreateTimer();
            if (_timer is null) return;
            _timer.Interval = FrameInterval;
            _timer.IsRepeating = true;
            _timer.Tick += Timer_Tick;
        }

        _timerGeneration = generation;
        _lastTick = System.Diagnostics.Stopwatch.GetTimestamp();
        _timer.Start();
    }

    private void StopMarquee()
    {
        Interlocked.Increment(ref _animationGeneration);
        StopTimerCore();
        ResetPosition();
        TrailingText.Visibility = Visibility.Collapsed;
    }

    private void StopTimerCore()
    {
        if (_timer is null) return;
        _timer.Stop();
        _timer.Tick -= Timer_Tick;
        _timer = null;
    }

    private void ResetPosition()
    {
        _offset = 0;
        if (MarqueeCanvas is not null)
            MarqueeCanvas.RenderTransform = new TranslateTransform();
    }

    private void Timer_Tick(DispatcherQueueTimer sender, object args)
    {
        if (!ReferenceEquals(sender, _timer)
            || _timerGeneration != Volatile.Read(ref _animationGeneration)
            || !CanAnimate)
            return;

        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        double elapsedMilliseconds = (now - _lastTick) * 1000d / System.Diagnostics.Stopwatch.Frequency;
        _lastTick = now;
        elapsedMilliseconds = Math.Min(elapsedMilliseconds, 100d);

        if (_pauseRemaining > 0)
        {
            _pauseRemaining = Math.Max(0, _pauseRemaining - elapsedMilliseconds);
            return;
        }

        _offset -= Speed * elapsedMilliseconds / 1000d;
        if (_offset <= -(_textWidth + Gap))
        {
            _offset = 0;
            _pauseRemaining = InitialPauseMilliseconds;
        }

        if (MarqueeCanvas.RenderTransform is TranslateTransform transform)
            transform.X = _offset;
    }
}

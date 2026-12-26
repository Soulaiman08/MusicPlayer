using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace MusicPlayer.Utilities;

/// <summary>Animates the WPF speaker's discrete mute, low/medium, and high-volume states.</summary>
internal sealed class SpeakerIconAnimator
{
    private readonly Path _bodyPath;
    private readonly Path _wave1Path;
    private readonly Path _wave2Path;
    private readonly Path _mutePath;
    private readonly LayerTransforms _body;
    private readonly LayerTransforms _wave1;
    private readonly LayerTransforms _wave2;
    private readonly LayerTransforms _mute;
    private int _currentVisualState = -1;
    private int _targetState = -1;
    private bool _visualStateApplied;

    public SpeakerIconAnimator(Path body, Path wave1, Path wave2, Path mute)
    {
        _bodyPath = body;
        _wave1Path = wave1;
        _wave2Path = wave2;
        _mutePath = mute;
        _body = AttachTransforms(body);
        _wave1 = AttachTransforms(wave1);
        _wave2 = AttachTransforms(wave2);
        _mute = AttachTransforms(mute);

        foreach (var path in new[] { body, wave1, wave2, mute })
        {
            path.Loaded += OnPathLoaded;
            path.Unloaded += OnPathUnloaded;
            path.IsVisibleChanged += OnPathVisibilityChanged;
        }
    }

    /// <param name="volume">WPF view-model volume, in the 0..100 range.</param>
    public void Update(double volume, bool animate = true)
    {
        int nextState = volume <= 0 ? 0 : volume >= 67 ? 2 : 1;
        _targetState = nextState;

        if (_currentVisualState == nextState && _visualStateApplied && CanAnimate)
            return;

        if (!animate || !CanAnimate || _currentVisualState < 0 || !_visualStateApplied)
        {
            ApplyImmediately(nextState);
            _visualStateApplied = CanAnimate;
            return;
        }

        if (_currentVisualState == nextState)
            return;

        bool wasMuted = _currentVisualState == 0;
        bool isMuted = nextState == 0;
        if (wasMuted != isMuted)
            AnimateMute(isMuted);
        if ((_currentVisualState >= 1) != (nextState >= 1))
            AnimateWave(_wave1, nextState >= 1, 0.72, -3, -2.5, 180, 150);
        if ((_currentVisualState == 2) != (nextState == 2))
            AnimateWave(_wave2, nextState == 2, 0.68, -4, -3, 200, 150);

        AnimateBodyPulse();
        _currentVisualState = nextState;
        _visualStateApplied = true;
    }

    private bool CanAnimate =>
        _bodyPath.IsLoaded && _wave1Path.IsLoaded && _wave2Path.IsLoaded && _mutePath.IsLoaded &&
        _bodyPath.IsVisible && _wave1Path.IsVisible && _wave2Path.IsVisible && _mutePath.IsVisible;

    private void OnPathLoaded(object sender, RoutedEventArgs e) => ReapplyAfterTreeChange();
    private void OnPathUnloaded(object sender, RoutedEventArgs e) => ReapplyAfterTreeChange();
    private void OnPathVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e) => ReapplyAfterTreeChange();

    private void ReapplyAfterTreeChange()
    {
        if (_targetState < 0)
            return;

        ApplyImmediately(_targetState);
        _visualStateApplied = CanAnimate;
    }

    private void ApplyImmediately(int state)
    {
        SetLayer(_body, 1, 0, 0, 1);
        SetLayer(_wave1, state >= 1 ? 1 : 0, state >= 1 ? 0 : -3, 0, state >= 1 ? 1 : 0.72);
        SetLayer(_wave2, state == 2 ? 1 : 0, state == 2 ? 0 : -4, 0, state == 2 ? 1 : 0.68);
        SetLayer(_mute, state == 0 ? 1 : 0, 0, state == 0 ? 0 : -25, state == 0 ? 1 : 0.55);
        _currentVisualState = state;
    }

    private static LayerTransforms AttachTransforms(Path path)
    {
        path.Visibility = Visibility.Visible;
        path.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = new ScaleTransform(1, 1);
        var translate = new TranslateTransform();
        var rotate = new RotateTransform();
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);
        group.Children.Add(rotate);
        path.RenderTransform = group;
        return new LayerTransforms(path, scale, translate, rotate);
    }

    private static void SetLayer(LayerTransforms layer, double opacity, double x, double angle, double scale)
    {
        ClearAnimations(layer);
        layer.Path.Opacity = opacity;
        layer.Scale.ScaleX = scale;
        layer.Scale.ScaleY = scale;
        layer.Translate.X = x;
        layer.Rotate.Angle = angle;
    }

    private void AnimateWave(LayerTransforms layer, bool entering, double startScale, double startX, double exitX,
        int enterMs, int exitMs)
    {
        ClearAnimations(layer);
        var duration = TimeSpan.FromMilliseconds(entering ? enterMs : exitMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        layer.Path.Opacity = entering ? 1 : 0;
        layer.Scale.ScaleX = layer.Scale.ScaleY = 1;
        layer.Translate.X = entering ? 0 : exitX;

        Animate(layer.Path, UIElement.OpacityProperty, entering ? 0 : 1, entering ? 1 : 0, duration, ease);
        Animate(layer.Scale, ScaleTransform.ScaleXProperty, entering ? startScale : 1, entering ? 1 : startScale, duration, ease);
        Animate(layer.Scale, ScaleTransform.ScaleYProperty, entering ? startScale : 1, entering ? 1 : startScale, duration, ease);
        Animate(layer.Translate, TranslateTransform.XProperty, entering ? startX : 0, entering ? 0 : exitX, duration, ease);
    }

    private void AnimateMute(bool entering)
    {
        ClearAnimations(_mute);
        var duration = TimeSpan.FromMilliseconds(entering ? 210 : 130);
        _mute.Path.Opacity = entering ? 1 : 0;
        _mute.Scale.ScaleX = _mute.Scale.ScaleY = 1;
        _mute.Rotate.Angle = 0;

        if (entering)
        {
            var spring = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.12 };
            Animate(_mute.Path, UIElement.OpacityProperty, 0, 1, duration, new CubicEase { EasingMode = EasingMode.EaseOut });
            Animate(_mute.Scale, ScaleTransform.ScaleXProperty, 0.55, 1, duration, spring);
            Animate(_mute.Scale, ScaleTransform.ScaleYProperty, 0.55, 1, duration, spring);
            Animate(_mute.Rotate, RotateTransform.AngleProperty, -25, 0, duration, new CubicEase { EasingMode = EasingMode.EaseOut });
        }
        else
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            Animate(_mute.Path, UIElement.OpacityProperty, 1, 0, duration, ease);
            Animate(_mute.Scale, ScaleTransform.ScaleXProperty, 1, 0.6, duration, ease);
            Animate(_mute.Scale, ScaleTransform.ScaleYProperty, 1, 0.6, duration, ease);
        }
    }

    private void AnimateBodyPulse()
    {
        ClearAnimations(_body);
        var duration = TimeSpan.FromMilliseconds(220);
        _body.Scale.ScaleX = _body.Scale.ScaleY = 1;
        var animation = new DoubleAnimationUsingKeyFrames { Duration = duration };
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(0)));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(0.9, KeyTime.FromPercent(0.32), new CubicEase { EasingMode = EasingMode.EaseOut }));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1.04, KeyTime.FromPercent(0.68), new CubicEase { EasingMode = EasingMode.EaseOut }));
        animation.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromPercent(1), new CubicEase { EasingMode = EasingMode.EaseOut }));
        _body.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation, HandoffBehavior.SnapshotAndReplace);
        _body.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation.Clone(), HandoffBehavior.SnapshotAndReplace);
    }

    private static DoubleAnimation CreateAnimation(double from, double to, TimeSpan duration, IEasingFunction? easing)
        => new()
        {
            From = from,
            To = to,
            Duration = duration,
            EasingFunction = easing,
            FillBehavior = FillBehavior.Stop
        };

    private static void Animate(UIElement target, DependencyProperty property, double from, double to,
        TimeSpan duration, IEasingFunction? easing)
    {
        target.BeginAnimation(property, CreateAnimation(from, to, duration, easing), HandoffBehavior.SnapshotAndReplace);
    }

    private static void Animate(Animatable target, DependencyProperty property, double from, double to,
        TimeSpan duration, IEasingFunction? easing)
    {
        target.BeginAnimation(property, CreateAnimation(from, to, duration, easing), HandoffBehavior.SnapshotAndReplace);
    }

    private static void ClearAnimations(LayerTransforms layer)
    {
        layer.Path.BeginAnimation(UIElement.OpacityProperty, null);
        layer.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        layer.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        layer.Translate.BeginAnimation(TranslateTransform.XProperty, null);
        layer.Rotate.BeginAnimation(RotateTransform.AngleProperty, null);
    }

    private sealed record LayerTransforms(Path Path, ScaleTransform Scale, TranslateTransform Translate, RotateTransform Rotate);
}

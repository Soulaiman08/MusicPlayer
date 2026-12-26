using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace MusicPlayer.WinUI.Controls;

/// <summary>Animates discrete speaker states on compositor visuals without changing layout.</summary>
internal sealed class SpeakerIconAnimator
{
    private static readonly TimeSpan EnterWave1Duration = TimeSpan.FromMilliseconds(190);
    private static readonly TimeSpan EnterWave2Duration = TimeSpan.FromMilliseconds(220);
    private static readonly TimeSpan WaveExitDuration = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan MuteEnterDuration = TimeSpan.FromMilliseconds(210);
    private static readonly TimeSpan MuteExitDuration = TimeSpan.FromMilliseconds(130);
    private static readonly TimeSpan BodyPulseDuration = TimeSpan.FromMilliseconds(220);

    private readonly Visual _body;
    private readonly Visual _wave1;
    private readonly Visual _wave2;
    private readonly Visual _mute;
    private readonly Path _bodyPath;
    private readonly Path _wave1Path;
    private readonly Path _wave2Path;
    private readonly Path _mutePath;
    private readonly Compositor _compositor;
    private readonly CompositionEasingFunction _ease;
    private bool _initialized;
    private bool _visualStateApplied;
    private int _state = -1;
    private int _targetState = -1;

    public SpeakerIconAnimator(Path body, Path wave1, Path wave2, Path mute)
    {
        _bodyPath = body;
        _wave1Path = wave1;
        _wave2Path = wave2;
        _mutePath = mute;
        _body = GetVisual(body);
        _wave1 = GetVisual(wave1);
        _wave2 = GetVisual(wave2);
        _mute = GetVisual(mute);
        _compositor = _body.Compositor;
        _ease = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0f), new Vector2(0f, 1f));

        foreach (var path in new[] { body, wave1, wave2, mute })
        {
            path.Loaded += OnPathLoaded;
            path.Unloaded += OnPathUnloaded;
        }
    }

    /// <param name="normalizedVolume">Volume in the inclusive 0..1 range.</param>
    public void Update(double normalizedVolume, bool isMuted, bool animate = true)
    {
        double percent = Math.Clamp(normalizedVolume, 0d, 1d) * 100d;
        int nextState = isMuted || percent <= 0 ? 0 : percent >= 67 ? 2 : 1;
        _targetState = nextState;

        if (!animate || !ArePathsLoaded() || !_initialized || !_visualStateApplied)
        {
            ApplyStateImmediately(nextState);
            _visualStateApplied = ArePathsLoaded();
            return;
        }

        if (_state == nextState)
            return;

        bool wasMuted = _state == 0;
        bool isNowMuted = nextState == 0;
        bool showWave1 = nextState >= 1;
        bool showWave2 = nextState == 2;

        if (wasMuted != isNowMuted)
            AnimateMute(_mute, isNowMuted);
        if ((_state >= 1) != showWave1)
            AnimateWave(_wave1, showWave1, 0.72f, -3f, EnterWave1Duration, TimeSpan.Zero);
        if ((_state == 2) != showWave2)
            AnimateWave(_wave2, showWave2, 0.68f, -4f, EnterWave2Duration, showWave2 ? TimeSpan.FromMilliseconds(25) : TimeSpan.Zero);

        AnimateBodyPulse(_body);
        _state = nextState;
        _visualStateApplied = true;
    }

    private void OnPathLoaded(object sender, RoutedEventArgs e)
    {
        if (_targetState < 0 || !ArePathsLoaded())
            return;

        ApplyStateImmediately(_targetState);
        _visualStateApplied = true;
    }

    private void OnPathUnloaded(object sender, RoutedEventArgs e)
    {
        _visualStateApplied = false;
        if (_targetState >= 0)
            ApplyStateImmediately(_targetState);
    }

    private bool ArePathsLoaded()
        => _bodyPath.IsLoaded && _wave1Path.IsLoaded && _wave2Path.IsLoaded && _mutePath.IsLoaded;

    private void ApplyStateImmediately(int state)
    {
        StopAnimations(_body);
        StopAnimations(_wave1);
        StopAnimations(_wave2);
        StopAnimations(_mute);
        SetInitialState(state);
        _state = state;
        _initialized = true;
    }

    private static void StopAnimations(Visual visual)
    {
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Offset.X");
        visual.StopAnimation("RotationAngleInDegrees");
    }

    private void SetInitialState(int state)
    {
        SetVisual(_body, 1f, Vector3.One, 0f);
        SetVisual(_wave1, state >= 1 ? 1f : 0f, state >= 1 ? Vector3.One : Scale(0.72f), state >= 1 ? 0f : -3f);
        SetVisual(_wave2, state == 2 ? 1f : 0f, state == 2 ? Vector3.One : Scale(0.68f), state == 2 ? 0f : -4f);
        SetVisual(_mute, state == 0 ? 1f : 0f, state == 0 ? Vector3.One : Scale(0.6f), 0f, state == 0 ? 0f : -25f);
    }

    private static Visual GetVisual(Path element)
    {
        element.Visibility = Visibility.Visible;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        float width = (float)(element.ActualWidth > 0 ? element.ActualWidth : element.Width);
        float height = (float)(element.ActualHeight > 0 ? element.ActualHeight : element.Height);
        visual.CenterPoint = new Vector3(width / 2f, height / 2f, 0f);
        return visual;
    }
    private static Vector3 Scale(float value) => new(value, value, 1f);

    private static void SetVisual(Visual visual, float opacity, Vector3 scale, float offsetX, float rotation = 0f)
    {
        visual.Opacity = opacity;
        visual.Scale = scale;
        visual.Offset = new Vector3(offsetX, visual.Offset.Y, visual.Offset.Z);
        visual.RotationAngleInDegrees = rotation;
    }

    private void AnimateWave(Visual visual, bool entering, float startScale, float startOffset, TimeSpan duration, TimeSpan delay)
    {
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Offset.X");
        if (entering)
        {
            visual.Opacity = 0f;
            visual.Scale = Scale(startScale);
            visual.Offset = new Vector3(startOffset, visual.Offset.Y, visual.Offset.Z);
            StartScalar(visual, "Opacity", 0f, 1f, duration, delay);
            StartVector3(visual, "Scale", Scale(startScale), Vector3.One, duration, delay);
            StartScalar(visual, "Offset.X", startOffset, 0f, duration, delay);
        }
        else
        {
            float endOffset = startOffset + 0.5f;
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            visual.Offset = new Vector3(0f, visual.Offset.Y, visual.Offset.Z);
            StartScalar(visual, "Opacity", 1f, 0f, WaveExitDuration, TimeSpan.Zero);
            StartVector3(visual, "Scale", Vector3.One, Scale(startScale), WaveExitDuration, TimeSpan.Zero);
            StartScalar(visual, "Offset.X", 0f, endOffset, WaveExitDuration, TimeSpan.Zero);
        }
    }

    private void AnimateMute(Visual visual, bool entering)
    {
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Scale");
        visual.StopAnimation("RotationAngleInDegrees");
        if (entering)
        {
            visual.Opacity = 0f;
            visual.Scale = Scale(0.55f);
            visual.RotationAngleInDegrees = -25f;
            StartScalar(visual, "Opacity", 0f, 1f, MuteEnterDuration, TimeSpan.Zero);
            var scale = _compositor.CreateVector3KeyFrameAnimation();
            scale.Duration = MuteEnterDuration;
            scale.InsertKeyFrame(0f, Scale(0.55f));
            scale.InsertKeyFrame(0.78f, Scale(1.06f), _ease);
            scale.InsertKeyFrame(1f, Vector3.One, _ease);
            visual.StartAnimation("Scale", scale);
            StartScalar(visual, "RotationAngleInDegrees", -25f, 0f, MuteEnterDuration, TimeSpan.Zero);
        }
        else
        {
            visual.Opacity = 1f;
            visual.Scale = Vector3.One;
            StartScalar(visual, "Opacity", 1f, 0f, MuteExitDuration, TimeSpan.Zero);
            StartVector3(visual, "Scale", Vector3.One, Scale(0.6f), MuteExitDuration, TimeSpan.Zero);
        }
    }

    private void AnimateBodyPulse(Visual visual)
    {
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;
        var pulse = _compositor.CreateVector3KeyFrameAnimation();
        pulse.Duration = BodyPulseDuration;
        pulse.InsertKeyFrame(0f, Vector3.One);
        pulse.InsertKeyFrame(0.32f, Scale(0.9f), _ease);
        pulse.InsertKeyFrame(0.68f, Scale(1.04f), _ease);
        pulse.InsertKeyFrame(1f, Vector3.One, _ease);
        visual.StartAnimation("Scale", pulse);
    }

    private void StartScalar(Visual visual, string property, float from, float to, TimeSpan duration, TimeSpan delay)
    {
        var animation = _compositor.CreateScalarKeyFrameAnimation();
        animation.Duration = duration;
        animation.DelayTime = delay;
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to, _ease);
        visual.StartAnimation(property, animation);
    }

    private void StartVector3(Visual visual, string property, Vector3 from, Vector3 to, TimeSpan duration, TimeSpan delay)
    {
        var animation = _compositor.CreateVector3KeyFrameAnimation();
        animation.Duration = duration;
        animation.DelayTime = delay;
        animation.InsertKeyFrame(0f, from);
        animation.InsertKeyFrame(1f, to, _ease);
        visual.StartAnimation(property, animation);
    }
}

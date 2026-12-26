using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MusicPlayer.Audio;
using Windows.UI;

namespace MusicPlayer.WinUI.Controls;

/// <summary>GPU drawn, live FFT visualizer backed by Core's audio pipeline analyzer.</summary>
public sealed partial class AudioVisualizerControl : UserControl
{
    private const int BarCount = 64;
    private const int FirstBin = 10;
    private const int LastBinExclusive = 74;
    private readonly AudioAnalyzer _analyzer = AudioAnalyzer.Instance;
    private readonly float[] _magnitudes = new float[AudioAnalyzer.MagnitudeCount];
    private readonly float[] _heights = new float[BarCount];
    private readonly float[] _raw = new float[BarCount];
    private readonly int[] _binStart = new int[BarCount];
    private readonly int[] _binEnd = new int[BarCount];
    private DispatcherQueueTimer? _frameTimer;
    private float _sharedPeak = 0.02f;
    private bool _active;

    public AudioVisualizerControl()
    {
        InitializeComponent();
        for (int i = 0; i < BarCount; i++)
        {
            _binStart[i] = Math.Clamp(FirstBin + (LastBinExclusive - FirstBin) * i / BarCount, 0, AudioAnalyzer.MagnitudeCount - 1);
            _binEnd[i] = Math.Clamp(FirstBin + (LastBinExclusive - FirstBin) * (i + 1) / BarCount, _binStart[i] + 1, AudioAnalyzer.MagnitudeCount);
            _heights[i] = 3;
        }
        Loaded += (_, _) => { if (_active && Visibility == Visibility.Visible) StartFrames(); };
        Unloaded += (_, _) => StopFrames();
    }

    public void SetActive(bool active)
    {
        _active = active;
        if (active && IsLoaded && Visibility == Visibility.Visible) StartFrames();
        else StopFrames();
    }

    private void StartFrames()
    {
        if (!_active || _frameTimer is not null) return;
        var dispatcher = DispatcherQueue.GetForCurrentThread();
        if (dispatcher is null) return;
        _frameTimer = dispatcher.CreateTimer();
        _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
        _frameTimer.Tick += FrameTimer_Tick;
        _frameTimer.Start();
    }

    private void StopFrames()
    {
        if (_frameTimer is null) return;
        _frameTimer.Stop();
        _frameTimer.Tick -= FrameTimer_Tick;
        _frameTimer = null;
    }

    private void FrameTimer_Tick(DispatcherQueueTimer sender, object args)
    {
        _analyzer.MagnitudesCopyInto(_magnitudes);
        UpdateBarHeights((float)Math.Max(1, SpectrumCanvas.ActualHeight), _analyzer.HasData);
        SpectrumCanvas.Invalidate();
    }

    private void UpdateBarHeights(float height, bool hasAudio)
    {
        if (!hasAudio)
        {
            for (int i = 0; i < BarCount; i++) _heights[i] += (3 - _heights[i]) * 0.75f;
            return;
        }

        float peak = 0;
        for (int i = 0; i < BarCount; i++)
        {
            float value = 0;
            for (int bin = _binStart[i]; bin < _binEnd[i]; bin++) value = Math.Max(value, _magnitudes[bin]);
            _raw[i] = value;
            peak = Math.Max(peak, value);
        }
        _sharedPeak = peak > _sharedPeak ? peak : Math.Max(0.006f, _sharedPeak - _sharedPeak * 0.012f);

        for (int i = 0; i < BarCount; i++)
        {
            float position = (float)i / BarCount;
            float normalized = Math.Min(_raw[i] / _sharedPeak, 1f);
            float neighbor = i == 0 ? (_raw[0] + _raw[1]) * 0.5f
                : i == BarCount - 1 ? (_raw[i] + _raw[i - 1]) * 0.5f
                : (_raw[i - 1] * 0.1f + _raw[i] * 0.8f + _raw[i + 1] * 0.1f);
            normalized = Math.Min((normalized * 0.85f + neighbor / _sharedPeak * 0.15f) * (1 - 0.25f * position) + 0.04f * (1 - 0.5f * position), 1f);
            float desired = normalized * height * 0.52f;
            float rate = _heights[i] < desired ? 0.70f : 0.50f;
            _heights[i] = Math.Clamp(_heights[i] + (desired - _heights[i]) * rate, 3, height * 0.68f);
        }
    }

    private void SpectrumCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        float width = (float)sender.ActualWidth;
        float height = (float)sender.ActualHeight;
        if (width <= 4 || height <= 4) return;

        var drawing = args.DrawingSession;
        const float gap = 1f;
        float step = (width - gap * 2) / BarCount;
        float barWidth = Math.Max(1.5f, step - gap);
        float baseline = height * 0.75f;
        drawing.DrawLine(0, baseline, width, baseline, Color.FromArgb(48, 255, 255, 255), 1f);

        for (int i = 0; i < BarCount; i++)
        {
            float barHeight = Math.Max(3, Math.Min(_heights[i], baseline));
            float x = gap + i * step;
            Color color = SpectrumColor(i / (float)(BarCount - 1), 255);
            drawing.FillRectangle(x, baseline - barHeight, barWidth, barHeight, color);
            float reflectionHeight = Math.Max(1.5f, Math.Min(barHeight * 0.15f, height * 0.12f));
            drawing.FillRectangle(x, baseline + 1, barWidth, reflectionHeight, SpectrumColor(i / (float)(BarCount - 1), 76));
        }
    }

    private static Color SpectrumColor(float position, byte alpha)
    {
        float r, g, b;
        if (position < 0.25f) { float t = position / 0.25f; r = 0.9f + 0.1f * t; g = 0.16f + 0.12f * t; b = 0.12f; }
        else if (position < 0.5f) { float t = (position - 0.25f) / 0.25f; r = 1; g = 0.28f + 0.50f * t; b = 0.12f + 0.08f * t; }
        else if (position < 0.75f) { float t = (position - 0.5f) / 0.25f; r = 1 - 0.14f * t; g = 0.78f + 0.16f * t; b = 0.20f + 0.12f * t; }
        else { float t = (position - 0.75f) / 0.25f; r = 0.86f - 0.38f * t; g = 0.94f - 0.18f * t; b = 0.32f + 0.16f * t; }
        return Color.FromArgb(alpha, (byte)(r * 255), (byte)(g * 255), (byte)(b * 255));
    }
}

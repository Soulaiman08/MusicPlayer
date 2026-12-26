using System.Diagnostics;
using System.IO;
using System.Numerics;
using CommunityToolkit.WinUI.Lottie;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace MusicPlayer.WinUI.Views;

// NOVA loading screen code-behind - 3-part logo intro + Hero-Morph flight + Ring Draw-In + Lottie orbit.
public sealed partial class NovaLoadingScreen : UserControl
{
    private const double FadeOutDurationSeconds = 0.4;
    private const double RingDrawInSeconds = 0.55;
    private const double HeroFlyDurationSeconds = 0.55;
    private const long MinSplashDisplayMs = 2000;

    private readonly List<Image> _eqColumns = new();
    private bool _eqBuilt;
    private bool _shadowsAttached;
    private CompositionScopedBatch? _stopBatch;
    private long _splashShownAtMs;
    private bool _introPlayed;
    private bool _ringStarted;
    private bool _frontLoaded;
    private bool _orbitRequested;
    private bool _finishing;
    private bool _deferredFinishPending;
    private bool _stopped;

    public event EventHandler? LoadingAnimationStopped;

    public NovaLoadingScreen()
    {
        InitializeComponent();
        _ = LoadAndPlayLottieAsync();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        EnsureEqColumnsBuilt();
        EnsureShadowsAttached();
        SeedPlayPartHidden();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopOrbit();
    }

    private void EnsureEqColumnsBuilt()
    {
        if (_eqBuilt) return;
        _eqBuilt = true;

        const int columnCount = 18;
        const double totalWidth = 210.0;
        double colWidth = totalWidth / columnCount;
        var eqUri = new Uri("ms-appx:///Assets/nova_part_eq.png");

        for (int i = 0; i < columnCount; i++)
        {
            double x = i * colWidth;
            var img = new Image
            {
                Source = new BitmapImage(eqUri),
                Width = totalWidth,
                Height = totalWidth,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false,
                Clip = new RectangleGeometry
                {
                    Rect = new Rect(x, 0.0, colWidth + 0.5, totalWidth)
                }
            };
            PartEqHost.Children.Add(img);
            _eqColumns.Add(img);
        }
    }

    private void EnsureShadowsAttached()
    {
        if (_shadowsAttached) return;
        _shadowsAttached = true;

        AttachDropShadow(PartNoteImage, NoteShadowHost, blurRadius: 26.0f, new Vector3(0.0f, 2.0f, 0.0f), ColorHelper.FromArgb(0x6B, 0xB5, 0x4C, 0xFF));
        AttachDropShadow(PartPlayImage, PlayShadowHost, blurRadius: 18.0f, new Vector3(0.0f, 1.0f, 0.0f), ColorHelper.FromArgb(0x7A, 0xC0, 0x6B, 0xFF));
        AttachDropShadow(PartEqReferenceImage, EqShadowHost, blurRadius: 20.0f, Vector3.Zero, ColorHelper.FromArgb(0x4D, 0x7B, 0x4D, 0xFF));
    }

    private static void AttachDropShadow(Image sourceImage, Canvas shadowHost, float blurRadius, Vector3 offset, Windows.UI.Color color)
    {
        try
        {
            var hostVisual = ElementCompositionPreview.GetElementVisual(shadowHost);
            var compositor = hostVisual.Compositor;

            var shadow = compositor.CreateDropShadow();
            shadow.Mask = sourceImage.GetAlphaMask();
            shadow.BlurRadius = blurRadius;
            shadow.Offset = offset;
            shadow.Color = color;

            var sprite = compositor.CreateSpriteVisual();
            sprite.Size = new Vector2(210.0f, 210.0f);
            sprite.Shadow = shadow;

            ElementCompositionPreview.SetElementChildVisual(shadowHost, sprite);
        }
        catch { }
    }

    private void SeedPlayPartHidden()
    {
        ElementCompositionPreview.SetIsTranslationEnabled(PartPlayContainer, true);

        var noteVisual = ElementCompositionPreview.GetElementVisual(PartNoteContainer);
        noteVisual.CenterPoint = new Vector3(105.0f, 105.0f, 0.0f);
        noteVisual.Scale = new Vector3(0.94f, 0.94f, 1.0f);

        ElementCompositionPreview.GetElementVisual(LogoGlowBackdrop).Opacity = 0.30f;

        var playVisual = ElementCompositionPreview.GetElementVisual(PartPlayContainer);
        playVisual.CenterPoint = new Vector3(128.0f, 112.0f, 0.0f);
        playVisual.Scale = new Vector3(0.85f, 0.85f, 1.0f);
        playVisual.Opacity = 0.0f;
        playVisual.Properties.InsertVector3("Translation", new Vector3(-14.0f, 0.0f, 0.0f));

        if (!_ringStarted)
        {
            ElementCompositionPreview.GetElementVisual(BackOrbitPlayer).Opacity = 0.0f;
            ElementCompositionPreview.GetElementVisual(BehindLogoFadeEllipse).Opacity = 0.0f;
            ElementCompositionPreview.GetElementVisual(StatusText).Opacity = 0.0f;
        }
    }

    public void SetStatus(string message)
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            StatusText.Text = message;
            return;
        }
        DispatcherQueue.TryEnqueue(() => StatusText.Text = message);
    }

    /// <summary>
    /// Runs the clean ~1.5s Apple-grade Pulse &amp; Slide Reveal logo intro:
    ///   - 0.0s->1.5s: 18 sliced PartEqHost columns breathe gently and settle to 1.0.
    ///   - 0.0s->0.65s: PartNoteContainer calm pulse (Scale 0.94 -> 1.03 -> 1.0) synced
    ///     with LogoGlowBackdrop blooming from 0.30 -> 1.0 opacity.
    ///   - 0.65s->1.15s: PartPlayContainer slides cleanly out from behind the Note stem
    ///     (Translation.X -14 -> 0, Opacity 0 -> 1, Scale 0.85 -> 1.02 -> 1.0).
    /// </summary>
    public async Task PlayIntroAsync(CancellationToken token)
    {
        if (_introPlayed) return;
        _introPlayed = true;

        EnsureEqColumnsBuilt();
        EnsureShadowsAttached();
        SeedPlayPartHidden();

        var noteVisual = ElementCompositionPreview.GetElementVisual(PartNoteContainer);
        var glowVisual = ElementCompositionPreview.GetElementVisual(LogoGlowBackdrop);
        var playVisual = ElementCompositionPreview.GetElementVisual(PartPlayContainer);
        var compositor = noteVisual.Compositor;

        noteVisual.CenterPoint = new Vector3(105.0f, 105.0f, 0.0f);
        playVisual.CenterPoint = new Vector3(128.0f, 112.0f, 0.0f);

        var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));
        var easeInOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.42f, 0.0f), new Vector2(0.58f, 1.0f));

        // 1. Gentle wave pulse across the 18 sliced EQ columns settling by 1.5s
        const double colWidth = 210.0 / 18.0;
        for (int i = 0; i < _eqColumns.Count; i++)
        {
            var colVisual = ElementCompositionPreview.GetElementVisual(_eqColumns[i]);
            colVisual.CenterPoint = new Vector3((float)((i + 0.5) * colWidth), 105.0f, 0.0f);

            var colAnim = compositor.CreateVector3KeyFrameAnimation();
            colAnim.Duration = TimeSpan.FromSeconds(1.15);
            colAnim.DelayTime = TimeSpan.FromMilliseconds(i * 20);
            colAnim.InsertKeyFrame(0.00f, Vector3.One);
            colAnim.InsertKeyFrame(0.35f, new Vector3(1.0f, 0.88f, 1.0f), easeInOut);
            colAnim.InsertKeyFrame(0.70f, new Vector3(1.0f, 1.10f, 1.0f), easeInOut);
            colAnim.InsertKeyFrame(1.00f, Vector3.One, easeOut);
            colVisual.StartAnimation("Scale", colAnim);
        }

        // 2. 0.0s -> 0.65s: Calm Note pulse (0.94 -> 1.03 -> 1.0) + synchronized purple glow bloom
        var noteScale = compositor.CreateVector3KeyFrameAnimation();
        noteScale.Duration = TimeSpan.FromSeconds(0.65);
        noteScale.InsertKeyFrame(0.00f, new Vector3(0.94f, 0.94f, 1.0f));
        noteScale.InsertKeyFrame(0.55f, new Vector3(1.03f, 1.03f, 1.0f), easeOut);
        noteScale.InsertKeyFrame(1.00f, Vector3.One, easeOut);

        var glowOpacity = compositor.CreateScalarKeyFrameAnimation();
        glowOpacity.Duration = TimeSpan.FromSeconds(0.65);
        glowOpacity.InsertKeyFrame(0.00f, 0.30f);
        glowOpacity.InsertKeyFrame(1.00f, 1.00f, easeOut);

        noteVisual.StartAnimation("Scale", noteScale);
        glowVisual.StartAnimation("Opacity", glowOpacity);

        await Task.Delay(650, token);
        token.ThrowIfCancellationRequested();

        // 3. 0.65s -> 1.15s: Silky slide reveal on PartPlayContainer
        var playOpacity = compositor.CreateScalarKeyFrameAnimation();
        playOpacity.Duration = TimeSpan.FromSeconds(0.32);
        playOpacity.InsertKeyFrame(0.00f, 0.0f);
        playOpacity.InsertKeyFrame(1.00f, 1.0f, easeOut);

        var playTranslation = compositor.CreateVector3KeyFrameAnimation();
        playTranslation.Duration = TimeSpan.FromSeconds(0.50);
        playTranslation.InsertKeyFrame(0.00f, new Vector3(-14.0f, 0.0f, 0.0f));
        playTranslation.InsertKeyFrame(1.00f, Vector3.Zero, easeOut);

        var playScale = compositor.CreateVector3KeyFrameAnimation();
        playScale.Duration = TimeSpan.FromSeconds(0.50);
        playScale.InsertKeyFrame(0.00f, new Vector3(0.85f, 0.85f, 1.0f));
        playScale.InsertKeyFrame(0.68f, new Vector3(1.02f, 1.02f, 1.0f), easeOut);
        playScale.InsertKeyFrame(1.00f, Vector3.One, easeOut);

        playVisual.StartAnimation("Opacity", playOpacity);
        playVisual.StartAnimation("Translation", playTranslation);
        playVisual.StartAnimation("Scale", playScale);

        // Finish remaining 0.85s so total intro is 1.5s and all EQ columns settle cleanly
        await Task.Delay(850, token);
    }

    /// <summary>
    /// Hero-morphs the assembled 210x210 logo smoothly to the onboarding header slot
    /// using Composition Translation (never overwritten by XAML layout).
    /// </summary>
    public async Task FlyLogoToTargetAsync(FrameworkElement targetSlot, CancellationToken token)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(LogoAssemblyGrid, true);
        var logoVisual = ElementCompositionPreview.GetElementVisual(LogoAssemblyGrid);
        var compositor = logoVisual.Compositor;

        double logoW = LogoAssemblyGrid.ActualWidth > 0 ? LogoAssemblyGrid.ActualWidth : 210.0;
        double logoH = LogoAssemblyGrid.ActualHeight > 0 ? LogoAssemblyGrid.ActualHeight : 210.0;
        logoVisual.CenterPoint = new Vector3((float)(logoW / 2.0), (float)(logoH / 2.0), 0.0f);

        var logoOrigin = LogoAssemblyGrid.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(logoW / 2.0, logoH / 2.0));
        double targetW = targetSlot.ActualWidth > 0 ? targetSlot.ActualWidth : 96.0;
        double targetH = targetSlot.ActualHeight > 0 ? targetSlot.ActualHeight : 96.0;
        var targetCenter = targetSlot.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(targetW / 2.0, targetH / 2.0));

        float targetScale = (float)(targetW / logoW);
        float dx = (float)(targetCenter.X - logoOrigin.X);
        float dy = (float)(targetCenter.Y - logoOrigin.Y);

        App.WriteStartupTrace(
            $"NovaLoadingScreen.FlyLogoToTarget: LogoOrigin=({logoOrigin.X:F1},{logoOrigin.Y:F1}), TargetPlaceholder=({targetCenter.X:F1},{targetCenter.Y:F1}, {targetW:F0}x{targetH:F0}), DeltaOffset=({dx:F1},{dy:F1})");

        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0.0f), new Vector2(0.2f, 1.0f));
        var duration = TimeSpan.FromSeconds(HeroFlyDurationSeconds);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.Duration = duration;
        translationAnim.InsertKeyFrame(0.0f, Vector3.Zero);
        translationAnim.InsertKeyFrame(1.0f, new Vector3(dx, dy, 0.0f), ease);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = duration;
        scaleAnim.InsertKeyFrame(0.0f, Vector3.One);
        scaleAnim.InsertKeyFrame(1.0f, new Vector3(targetScale, targetScale, 1.0f), ease);

        logoVisual.StartAnimation("Translation", translationAnim);
        logoVisual.StartAnimation("Scale", scaleAnim);
        batch.End();
        batch.Completed += (_, _) => tcs.TrySetResult(true);

        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(700, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch { }
    }

    /// <summary>
    /// Hero-morphs the assembled logo smoothly back to the Loading Screen center.
    /// </summary>
    public async Task FlyLogoBackAsync(CancellationToken token)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(LogoAssemblyGrid, true);
        var logoVisual = ElementCompositionPreview.GetElementVisual(LogoAssemblyGrid);
        var compositor = logoVisual.Compositor;

        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0.0f), new Vector2(0.2f, 1.0f));
        var duration = TimeSpan.FromSeconds(HeroFlyDurationSeconds);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.Duration = duration;
        translationAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = duration;
        scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);

        logoVisual.StartAnimation("Translation", translationAnim);
        logoVisual.StartAnimation("Scale", scaleAnim);
        batch.End();
        batch.Completed += (_, _) => tcs.TrySetResult(true);

        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(700, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch { }
    }

    /// <summary>
    /// Reveals StatusText + draws in BaseRing from right to left over 0.55s,
    /// then starts the FrontOrbitPlayer wave object immediately as the ring settles.
    /// </summary>
    public void EnsureOrbitStarted()
    {
        if (DispatcherQueue.HasThreadAccess)
        {
            StartRingDrawInAndOrbit();
            return;
        }
        DispatcherQueue.TryEnqueue(StartRingDrawInAndOrbit);
    }

    private void StartRingDrawInAndOrbit()
    {
        if (_ringStarted || _stopped) return;
        _ringStarted = true;
        _orbitRequested = true;

        var backVisual = ElementCompositionPreview.GetElementVisual(BackOrbitPlayer);
        var fadeEllipseVisual = ElementCompositionPreview.GetElementVisual(BehindLogoFadeEllipse);
        var statusVisual = ElementCompositionPreview.GetElementVisual(StatusText);
        var compositor = backVisual.Compositor;

        var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));

        // Ensure BaseRing + behind-logo fade + StatusText fade in smoothly
        var fadeIn = compositor.CreateScalarKeyFrameAnimation();
        fadeIn.Duration = TimeSpan.FromSeconds(0.35);
        fadeIn.InsertKeyFrame(0.0f, 0.0f);
        fadeIn.InsertKeyFrame(1.0f, 1.0f, easeOut);
        backVisual.StartAnimation("Opacity", fadeIn);
        fadeEllipseVisual.StartAnimation("Opacity", fadeIn);
        statusVisual.StartAnimation("Opacity", fadeIn);

        // Draw BaseRing from right side around to left side via InsetClip.LeftInset: 260 -> 0
        var drawClip = compositor.CreateInsetClip(260.0f, 0.0f, 0.0f, 0.0f);
        backVisual.Clip = drawClip;

        var drawAnim = compositor.CreateScalarKeyFrameAnimation();
        drawAnim.Duration = TimeSpan.FromSeconds(RingDrawInSeconds);
        drawAnim.InsertKeyFrame(0.0f, 260.0f);
        drawAnim.InsertKeyFrame(1.0f, 0.0f, easeOut);

        var drawBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        drawClip.StartAnimation("LeftInset", drawAnim);
        drawBatch.End();
        drawBatch.Completed += (_, _) =>
        {
            backVisual.Clip = null;
            StartFrontWaveAfterDrawIn();
        };
    }

    private void StartFrontWaveAfterDrawIn()
    {
        if (_stopped) return;

        if (_frontLoaded && FrontOrbitPlayer.IsAnimatedVisualLoaded)
        {
            FrontOrbitPlayer.Opacity = 1.0;
            if (!FrontOrbitPlayer.IsPlaying)
            {
                _ = FrontOrbitPlayer.PlayAsync(0.0, 1.0, looped: true);
            }
            _splashShownAtMs = Environment.TickCount64;

            if (_deferredFinishPending)
            {
                _deferredFinishPending = false;
                ScheduleFadeOutAfterMinDisplay();
            }
        }
    }

    public void FinishLoading()
    {
        if (_finishing || _stopped) return;
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(FinishLoading);
            return;
        }
        _finishing = true;

        if (!_ringStarted)
        {
            OnFadeCompleted();
            return;
        }

        if (!_frontLoaded || _splashShownAtMs == 0)
        {
            _deferredFinishPending = true;
            return;
        }

        ScheduleFadeOutAfterMinDisplay();
    }

    private void ScheduleFadeOutAfterMinDisplay()
    {
        if (_stopped) return;

        long elapsedMs = Environment.TickCount64 - _splashShownAtMs;
        long remainingMs = MinSplashDisplayMs - elapsedMs;
        if (remainingMs > 0)
        {
            var delayTimer = DispatcherQueue.CreateTimer();
            delayTimer.Interval = TimeSpan.FromMilliseconds(remainingMs);
            delayTimer.Tick += (_, _) =>
            {
                delayTimer.Stop();
                StartFadeOut();
            };
            delayTimer.Start();
            return;
        }

        StartFadeOut();
    }

    private void StartFadeOut()
    {
        if (_stopped) return;

        var backVisual = ElementCompositionPreview.GetElementVisual(BackOrbitPlayer);
        var frontVisual = ElementCompositionPreview.GetElementVisual(FrontOrbitPlayer);
        var compositor = backVisual.Compositor;

        var fadeAnim = compositor.CreateScalarKeyFrameAnimation();
        fadeAnim.Duration = TimeSpan.FromSeconds(FadeOutDurationSeconds);
        fadeAnim.InsertKeyFrame(0.0f, 1.0f);
        fadeAnim.InsertKeyFrame(1.0f, 0.0f, compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.4f, 0.0f), new Vector2(0.2f, 1.0f)));

        _stopBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        backVisual.StartAnimation("Opacity", fadeAnim);
        frontVisual.StartAnimation("Opacity", fadeAnim);
        _stopBatch.End();
        _stopBatch.Completed += Batch_Completed;

        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(FadeOutDurationSeconds);
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            OnFadeCompleted();
        };
        timer.Start();
    }

    private void Batch_Completed(object sender, object args)
        => OnFadeCompleted();

    private void OnFadeCompleted()
    {
        if (_stopped) return;
        _stopped = true;
        _finishing = false;
        BackOrbitPlayer.Pause();
        FrontOrbitPlayer.Pause();
        LoadingAnimationStopped?.Invoke(this, EventArgs.Empty);
    }

    private async Task LoadAndPlayLottieAsync()
    {
        try
        {
            await Task.WhenAll(
                LoadPlayerAsync(FrontOrbitPlayer, FrontLottieSource, "nova_orbit_front.json"),
                LoadPlayerAsync(BackOrbitPlayer, BackLottieSource, "nova_orbit_back.json"));
        }
        catch (Exception ex)
        {
            App.WriteStartupTrace($"NovaLoadingScreen.LoadAndPlayLottieAsync failed: {ex}");
        }
    }

    private async Task LoadPlayerAsync(AnimatedVisualPlayer player, LottieVisualSource source, string fileName)
    {
        var totalSw = Stopwatch.StartNew();
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", fileName);
        if (!File.Exists(path))
        {
            App.WriteStartupTrace($"NovaLoadingScreen: missing Lottie asset at {path}");
            return;
        }

        using var fileStream = File.OpenRead(path);
        using var randomAccessStream = fileStream.AsRandomAccessStream();

        App.WriteStartupTrace($"NovaLoadingScreen[{fileName}]: SetSourceAsync start (bytes={fileStream.Length})");
        var setSourceSw = Stopwatch.StartNew();
        await source.SetSourceAsync(randomAccessStream);
        setSourceSw.Stop();
        App.WriteStartupTrace(
            $"NovaLoadingScreen[{fileName}]: SetSourceAsync end ({setSourceSw.ElapsedMilliseconds}ms, Loaded={player.IsAnimatedVisualLoaded})");

        if (ReferenceEquals(player, BackOrbitPlayer) && !_stopped && player.IsAnimatedVisualLoaded && !player.IsPlaying)
        {
            _ = player.PlayAsync(0.0, 1.0, looped: true);
        }

        if (ReferenceEquals(player, FrontOrbitPlayer) && !_stopped && player.IsAnimatedVisualLoaded)
        {
            _frontLoaded = true;
            App.WriteStartupTrace(
                $"NovaLoadingScreen[{fileName}]: preloaded in {totalSw.ElapsedMilliseconds}ms");
            if (_orbitRequested && ElementCompositionPreview.GetElementVisual(BackOrbitPlayer).Clip is null)
            {
                StartFrontWaveAfterDrawIn();
            }
        }
    }

    private void StopOrbit()
    {
        BackOrbitPlayer.Stop();
        FrontOrbitPlayer.Stop();

        if (_stopBatch is not null)
        {
            _stopBatch.Completed -= Batch_Completed;
            _stopBatch = null;
        }
    }
}

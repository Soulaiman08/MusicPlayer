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
    private const double FadeOutDurationSeconds = 0.45;
    private const double RingDrawInSeconds = 0.80;
    private const double HeroFlyOutDurationSeconds = 0.62;
    private const double HeroFlyBackDurationSeconds = 0.52;
    private const long MinSplashDisplayMs = 2000;

    private readonly List<UIElement> _eqColumns = new();
    private readonly TaskCompletionSource<bool> _noteImageOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _eqImageOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _playImageOpened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BitmapImage? _sharedEqBitmap;
    private bool _eqBuilt;
    private bool _eqWaveActive;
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
        PartNoteImage.ImageOpened += (_, _) => _noteImageOpened.TrySetResult(true);
        PartNoteImage.ImageFailed += (_, _) => _noteImageOpened.TrySetResult(false);
        PartPlayImage.ImageOpened += (_, _) => _playImageOpened.TrySetResult(true);
        PartPlayImage.ImageFailed += (_, _) => _playImageOpened.TrySetResult(false);
        PartEqReferenceImage.ImageOpened += (_, _) => _eqImageOpened.TrySetResult(true);
        PartEqReferenceImage.ImageFailed += (_, _) => _eqImageOpened.TrySetResult(false);
        // Keep LogoAssemblyGrid visible from frame 0 so the splash is never blank
        // while waiting on ImageOpened or Lottie JSON parsing.
        ElementCompositionPreview.GetElementVisual(LogoAssemblyGrid).Opacity = 1.0f;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = LoadAndPlayLottieAsync());
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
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
        _sharedEqBitmap ??= new BitmapImage(new Uri("ms-appx:///Assets/nova_part_eq.png"));

        // Reuse a single alpha mask from PartEqReferenceImage instead of calling
        // GetAlphaMask() 18 times, preventing UI/composition stalls.
        CompositionMaskBrush? sharedMaskBrush = null;
        try
        {
            var refVisual = ElementCompositionPreview.GetElementVisual(PartEqHost);
            var compositor = refVisual.Compositor;
            sharedMaskBrush = compositor.CreateMaskBrush();
            sharedMaskBrush.Source = compositor.CreateColorBrush(ColorHelper.FromArgb(0xF0, 0x14, 0x0D, 0x22));
            sharedMaskBrush.Mask = PartEqReferenceImage.GetAlphaMask();
        }
        catch { }

        for (int i = 0; i < columnCount; i++)
        {
            double x = i * colWidth;
            var img = new Image
            {
                Source = _sharedEqBitmap,
                Width = totalWidth,
                Height = totalWidth,
                Opacity = 1.0,
                Stretch = Stretch.Uniform,
                IsHitTestVisible = false
            };
            Canvas.SetZIndex(img, 1);

            var backingHost = new Canvas
            {
                Width = totalWidth,
                Height = totalWidth,
                IsHitTestVisible = false
            };
            Canvas.SetZIndex(backingHost, 0);
            if (sharedMaskBrush is not null)
            {
                try
                {
                    var hostVisual = ElementCompositionPreview.GetElementVisual(backingHost);
                    var backingSprite = hostVisual.Compositor.CreateSpriteVisual();
                    backingSprite.Size = new Vector2((float)totalWidth, (float)totalWidth);
                    backingSprite.Brush = sharedMaskBrush;
                    ElementCompositionPreview.SetElementChildVisual(backingHost, backingSprite);
                }
                catch { }
            }

            var colContainer = new Grid
            {
                Width = totalWidth,
                Height = totalWidth,
                IsHitTestVisible = false,
                Clip = new RectangleGeometry
                {
                    Rect = new Rect(x, 0.0, colWidth + 0.5, totalWidth)
                }
            };
            colContainer.Children.Add(backingHost);
            colContainer.Children.Add(img);

            PartEqHost.Children.Add(colContainer);
            _eqColumns.Add(colContainer);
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
    public async Task PlayIntroAsync(CancellationToken token, bool playEqIntro = false)
    {
        if (_introPlayed) return;
        _introPlayed = true;

        EnsureShadowsAttached();
        SeedPlayPartHidden();

        // Keep LogoAssemblyGrid visible from frame 0; do not block splash visibility
        // on ImageOpened. Run all logo parts together with smooth, unhurried easing.
        ElementCompositionPreview.GetElementVisual(LogoAssemblyGrid).Opacity = 1.0f;

        var noteVisual = ElementCompositionPreview.GetElementVisual(PartNoteContainer);
        var glowVisual = ElementCompositionPreview.GetElementVisual(LogoGlowBackdrop);
        var playVisual = ElementCompositionPreview.GetElementVisual(PartPlayContainer);
        var compositor = noteVisual.Compositor;

        noteVisual.CenterPoint = new Vector3(105.0f, 105.0f, 0.0f);
        playVisual.CenterPoint = new Vector3(128.0f, 112.0f, 0.0f);

        var calmEaseOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));

        // 1. Only run the 18-column EQ wave on explicit first-run/scan intro;
        // routine launches keep PartEqReferenceImage static and crisp.
        if (playEqIntro)
            SetEqWaveActive(true);

        // 2. Synchronized Note pulse (0.95 -> 1.02 -> 1.0) + glow bloom (0.30 -> 1.0)
        var noteScale = compositor.CreateVector3KeyFrameAnimation();
        noteScale.Duration = TimeSpan.FromSeconds(0.85);
        noteScale.InsertKeyFrame(0.00f, new Vector3(0.95f, 0.95f, 1.0f));
        noteScale.InsertKeyFrame(0.50f, new Vector3(1.02f, 1.02f, 1.0f), calmEaseOut);
        noteScale.InsertKeyFrame(1.00f, Vector3.One, calmEaseOut);

        var glowOpacity = compositor.CreateScalarKeyFrameAnimation();
        glowOpacity.Duration = TimeSpan.FromSeconds(0.85);
        glowOpacity.InsertKeyFrame(0.00f, 0.30f);
        glowOpacity.InsertKeyFrame(1.00f, 1.00f, calmEaseOut);

        // 3. Play triangle emerges smoothly in overlap (0.20s delay, 0.75s duration)
        // so all logo parts reveal together without waiting on EQ or a 650ms stall.
        var playDelay = TimeSpan.FromSeconds(0.20);
        var playOpacity = compositor.CreateScalarKeyFrameAnimation();
        playOpacity.DelayTime = playDelay;
        playOpacity.Duration = TimeSpan.FromSeconds(0.55);
        playOpacity.InsertKeyFrame(0.00f, 0.0f);
        playOpacity.InsertKeyFrame(1.00f, 1.0f, calmEaseOut);

        var playTranslation = compositor.CreateVector3KeyFrameAnimation();
        playTranslation.DelayTime = playDelay;
        playTranslation.Duration = TimeSpan.FromSeconds(0.75);
        playTranslation.InsertKeyFrame(0.00f, new Vector3(-14.0f, 0.0f, 0.0f));
        playTranslation.InsertKeyFrame(1.00f, Vector3.Zero, calmEaseOut);

        var playScale = compositor.CreateVector3KeyFrameAnimation();
        playScale.DelayTime = playDelay;
        playScale.Duration = TimeSpan.FromSeconds(0.75);
        playScale.InsertKeyFrame(0.00f, new Vector3(0.88f, 0.88f, 1.0f));
        playScale.InsertKeyFrame(0.65f, new Vector3(1.015f, 1.015f, 1.0f), calmEaseOut);
        playScale.InsertKeyFrame(1.00f, Vector3.One, calmEaseOut);

        noteVisual.StartAnimation("Scale", noteScale);
        glowVisual.StartAnimation("Opacity", glowOpacity);
        playVisual.StartAnimation("Opacity", playOpacity);
        playVisual.StartAnimation("Translation", playTranslation);
        playVisual.StartAnimation("Scale", playScale);

        await Task.Delay(1050, token);
    }

    /// <summary>
    /// Starts or gracefully settles the staggered 18-column EQ wave.
    /// Active during Intro &amp; folder scanning; calm (Scale.Y = 1.0) during routine startup.
    /// </summary>
    public void SetEqWaveActive(bool active)
    {
        if (!DispatcherQueue.HasThreadAccess)
        {
            DispatcherQueue.TryEnqueue(() => SetEqWaveActive(active));
            return;
        }

        if (active == _eqWaveActive) return;
        _eqWaveActive = active;

        if (active)
        {
            EnsureEqColumnsBuilt();
            PartEqReferenceImage.Visibility = Visibility.Collapsed;
            PartEqHost.Visibility = Visibility.Visible;
        }
        else if (!_eqBuilt)
        {
            PartEqHost.Visibility = Visibility.Collapsed;
            PartEqReferenceImage.Visibility = Visibility.Visible;
            PartEqReferenceImage.Opacity = 1.0;
            return;
        }
        else
        {
            PartEqHost.Visibility = Visibility.Collapsed;
            PartEqReferenceImage.Visibility = Visibility.Visible;
            PartEqReferenceImage.Opacity = 1.0;
        }

        const double colWidth = 210.0 / 18.0;
        var compositor = ElementCompositionPreview.GetElementVisual(PartEqHost).Compositor;
        var easeInOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.42f, 0.0f), new Vector2(0.58f, 1.0f));
        var easeOut = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f));

        for (int i = 0; i < _eqColumns.Count; i++)
        {
            var colVisual = ElementCompositionPreview.GetElementVisual(_eqColumns[i]);
            colVisual.CenterPoint = new Vector3((float)((i + 0.5) * colWidth), 105.0f, 0.0f);

            if (active)
            {
                var waveAnim = compositor.CreateVector3KeyFrameAnimation();
                waveAnim.Duration = TimeSpan.FromSeconds(1.20);
                waveAnim.DelayTime = TimeSpan.FromMilliseconds(i * 28);
                waveAnim.IterationBehavior = AnimationIterationBehavior.Forever;
                waveAnim.InsertKeyFrame(0.00f, Vector3.One);
                waveAnim.InsertKeyFrame(0.25f, new Vector3(1.0f, 0.88f, 1.0f), easeInOut);
                waveAnim.InsertKeyFrame(0.75f, new Vector3(1.0f, 1.12f, 1.0f), easeInOut);
                waveAnim.InsertKeyFrame(1.00f, Vector3.One, easeInOut);
                colVisual.StartAnimation("Scale", waveAnim);
            }
            else
            {
                var settleAnim = compositor.CreateVector3KeyFrameAnimation();
                settleAnim.Duration = TimeSpan.FromSeconds(0.45);
                settleAnim.InsertKeyFrame(1.00f, Vector3.One, easeOut);
                colVisual.StartAnimation("Scale", settleAnim);
            }
        }
    }

    /// <summary>
    /// Hero-morphs the assembled 210x210 logo smoothly to the onboarding header slot
    /// using Composition Translation (never overwritten by XAML layout).
    /// </summary>
    public async Task FlyLogoToTargetAsync(FrameworkElement targetSlot, CancellationToken token)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(LogoAssemblyGrid, true);
        var logoVisual = ElementCompositionPreview.GetElementVisual(LogoAssemblyGrid);
        var glowVisual = ElementCompositionPreview.GetElementVisual(LogoGlowBackdrop);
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
            new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
        var duration = TimeSpan.FromSeconds(HeroFlyOutDurationSeconds);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.Duration = duration;
        translationAnim.InsertKeyFrame(0.0f, Vector3.Zero);
        translationAnim.InsertKeyFrame(1.0f, new Vector3(dx, dy, 0.0f), ease);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = duration;
        scaleAnim.InsertKeyFrame(0.00f, Vector3.One);
        scaleAnim.InsertKeyFrame(0.14f, new Vector3(0.96f, 0.96f, 1.0f), ease);
        scaleAnim.InsertKeyFrame(1.00f, new Vector3(targetScale, targetScale, 1.0f), ease);

        var glowAnim = compositor.CreateScalarKeyFrameAnimation();
        glowAnim.Duration = duration;
        glowAnim.InsertKeyFrame(0.0f, 1.0f);
        glowAnim.InsertKeyFrame(1.0f, 0.65f, ease);

        logoVisual.StartAnimation("Translation", translationAnim);
        logoVisual.StartAnimation("Scale", scaleAnim);
        glowVisual.StartAnimation("Opacity", glowAnim);
        batch.End();
        batch.Completed += (_, _) => tcs.TrySetResult(true);

        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(750, token));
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
        var glowVisual = ElementCompositionPreview.GetElementVisual(LogoGlowBackdrop);
        var compositor = logoVisual.Compositor;

        var ease = compositor.CreateCubicBezierEasingFunction(
            new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
        var duration = TimeSpan.FromSeconds(HeroFlyBackDurationSeconds);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var translationAnim = compositor.CreateVector3KeyFrameAnimation();
        translationAnim.Duration = duration;
        translationAnim.InsertKeyFrame(1.0f, Vector3.Zero, ease);

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = duration;
        scaleAnim.InsertKeyFrame(1.0f, Vector3.One, ease);

        var glowAnim = compositor.CreateScalarKeyFrameAnimation();
        glowAnim.Duration = duration;
        glowAnim.InsertKeyFrame(1.0f, 1.0f, ease);

        logoVisual.StartAnimation("Translation", translationAnim);
        logoVisual.StartAnimation("Scale", scaleAnim);
        glowVisual.StartAnimation("Opacity", glowAnim);
        batch.End();
        batch.Completed += (_, _) => tcs.TrySetResult(true);

        try
        {
            await Task.WhenAny(tcs.Task, Task.Delay(650, token));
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
        if (_splashShownAtMs == 0)
            _splashShownAtMs = Environment.TickCount64;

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

        if (_splashShownAtMs == 0)
            _splashShownAtMs = Environment.TickCount64;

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

using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using MusicPlayer.WinUI.Appearance;

namespace MusicPlayer.WinUI.Controls;

public sealed partial class NavigationSidebar : UserControl
{
    private const double CollapsedWidth = 52d;
    private const double ExpandedWidth = 216d;
    private const float CollapsedWidthF = 52f;
    private const float ExpandedWidthF = 216f;
    // Uniform soft-squircle outer corners (16) collapsed AND expanded: the
    // composition capsule clip and outer border geometry derive from this
    // single radius, so the selection pill (12) nests cleanly inside it.
    private const float CollapsedRadiusF = 16f;
    private const float ExpandedRadiusF = 16f;
    private const int PaneAnimationDurationMs = 200;
    private const double LabelCollapsedOffsetX = -12d;
    private const float SelectionPillHeight = 36f;
    private const float SelectionPillCornerRadius = 12f;
    private static readonly SolidColorBrush HoverBrush = new(ColorHelper.FromArgb(0x1A, 255, 255, 255));
    private static readonly SolidColorBrush PressedBrush = new(ColorHelper.FromArgb(0x26, 255, 255, 255));
    private static readonly SolidColorBrush ExitHoverBrush = new(ColorHelper.FromArgb(0x22, 0xF8, 0x71, 0x71));
    private static readonly SolidColorBrush TransparentBrush = new(Colors.Transparent);
    private Storyboard? _labelStoryboard;
    private readonly List<TextBlock> _itemLabels = new();
    private readonly RectangleGeometry _hitTestClip = new();
    private CompositionPropertySet? _animProps;
    private CompositionRoundedRectangleGeometry? _capsuleClipGeometry;
    private CompositionGeometricClip? _capsuleClip;
    private ShapeVisual? _outerBorderVisual;
    private CompositionRoundedRectangleGeometry? _outerBorderGeometry;
    private CompositionSpriteShape? _outerBorderShape;
    private CompositionLinearGradientBrush? _outerBorderBrush;
    private CompositionRoundedRectangleGeometry? _pillClipGeometry;
    private CompositionGeometricClip? _pillClip;
    private ShapeVisual? _pillBorderVisual;
    private CompositionRoundedRectangleGeometry? _pillBorderGeometry;
    private CompositionSpriteShape? _pillBorderShape;
    private CompositionColorBrush? _pillBorderBrush;
    private ExpressionAnimation? _capsuleSizeExpr;
    private ExpressionAnimation? _capsuleRadiusExpr;
    private ExpressionAnimation? _borderVisualSizeExpr;
    private ExpressionAnimation? _borderGeomSizeExpr;
    private ExpressionAnimation? _borderGeomRadiusExpr;
    private ExpressionAnimation? _pillClipSizeExpr;
    private ExpressionAnimation? _pillBorderGeomSizeExpr;
    private CompositionScopedBatch? _activePaneBatch;
    private int _paneAnimGeneration;
    private string? _selectedTarget = "home";
    private ThemeService? _themeService;
    private SideNavFrostedGlass? _frostedGlass;
    private bool _themeSubscriptionActive;
    private Storyboard? _selectionStoryboard;
    private double _lastScrollOffset;
    private int _selectionGeneration;
    private bool _selectionInitialized;
    private bool _selectionRefreshQueued;
    private double _currentCapsuleWidth = CollapsedWidth;
    private double _currentCapsuleRadius = CollapsedRadiusF;

    public bool IsExpanded { get; private set; }
    public bool UseHostSynchronizedTransition { get; set; }
    public double CurrentCapsuleWidth => _currentCapsuleWidth;
    public double CurrentCapsuleRadius => _currentCapsuleRadius;
    public event Action<string>? NavigationRequested;
    public event Action<bool, bool>? PaneStateChanged;
    public event Action? PaneAnimationCompleted;

    public NavigationSidebar()
    {
        InitializeComponent();
        // The slide animates RenderTransform.Y; guarantee the transform exists
        // (XAML declares one, this guards any template/state reset).
        if (SelectionIndicatorHost.RenderTransform is not TranslateTransform)
            SelectionIndicatorHost.RenderTransform = new TranslateTransform();
        Clip = _hitTestClip;
        SizeChanged += NavigationSidebar_SizeChanged;
        SidebarCapsule.SizeChanged += SidebarCapsule_SizeChanged;
        FrostedBackdropHost.SizeChanged += FrostedBackdropHost_SizeChanged;
        ItemsScrollViewer.ViewChanged += ItemsScrollViewer_ViewChanged;
        _lastScrollOffset = ItemsScrollViewer.VerticalOffset;
        ItemsScrollViewer.SizeChanged += (_, _) => UpdateSelectionIndicator(animate: false);
        Loaded += Sidebar_Loaded;
        Unloaded += Sidebar_Unloaded;
        LayoutUpdated += Sidebar_LayoutUpdated;
        foreach (var button in NavigationButtons)
        {
            bool isExit = Equals(button.Tag, "exit");
            button.Height = 40;
            button.MinHeight = button.Height;
            button.Padding = new Thickness(0);
            button.Margin = new Thickness(0, 1, 0, 1);
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.VerticalContentAlignment = VerticalAlignment.Center;
            button.Background = TransparentBrush;
            button.BorderThickness = new Thickness(0);
            button.CornerRadius = new CornerRadius(SelectionPillCornerRadius);
            if (isExit)
            {
                button.Opacity = 0.75;
                button.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
            }
            string target = (string)button.Tag;
            button.Content = CreateItemContent(target, (string)button.Content);
            button.SizeChanged += SidebarItem_SizeChanged;
            button.PointerEntered += NavigationButton_PointerEntered;
            button.PointerPressed += NavigationButton_PointerPressed;
            button.PointerReleased += NavigationButton_PointerReleased;
            button.PointerExited += NavigationButton_PointerExited;
        }
        SetSelectedTarget(_selectedTarget, animate: false);
    }

    private Button[] NavigationButtons =>
    [NavHome, NavSongs, NavFolders, NavPlaylists, NavFavorites, NavRecent,
     NavEqualizer, NavSoundEffects, NavThemes, NavSleepTimer, NavSettings];

    private void EnsureCapsuleClip()
    {
        if (_animProps is not null) return;
        var capsuleVisual = ElementCompositionPreview.GetElementVisual(SidebarCapsule);
        var compositor = capsuleVisual.Compositor;

        _animProps = compositor.CreatePropertySet();
        _animProps.InsertScalar("Width", IsExpanded ? ExpandedWidthF : CollapsedWidthF);
        _animProps.InsertScalar("Height", (float)Math.Max(0, SidebarCapsule.ActualHeight));
        _animProps.InsertScalar("Radius", IsExpanded ? ExpandedRadiusF : CollapsedRadiusF);
        _frostedGlass?.BindSizeProperties(_animProps);

        _capsuleSizeExpr = compositor.CreateExpressionAnimation("Vector2(props.Width, props.Height)");
        _capsuleSizeExpr.SetReferenceParameter("props", _animProps);

        _capsuleRadiusExpr = compositor.CreateExpressionAnimation(
            "Vector2(Max(0.0f, Min(props.Radius, Min(props.Width, props.Height) * 0.5f)), Max(0.0f, Min(props.Radius, Min(props.Width, props.Height) * 0.5f)))");
        _capsuleRadiusExpr.SetReferenceParameter("props", _animProps);

        _capsuleClipGeometry = compositor.CreateRoundedRectangleGeometry();
        _capsuleClip = compositor.CreateGeometricClip(_capsuleClipGeometry);
        capsuleVisual.Clip = _capsuleClip;
        _capsuleClipGeometry.StartAnimation("Size", _capsuleSizeExpr);
        _capsuleClipGeometry.StartAnimation("CornerRadius", _capsuleRadiusExpr);

        _outerBorderVisual = compositor.CreateShapeVisual();
        _outerBorderGeometry = compositor.CreateRoundedRectangleGeometry();
        _outerBorderGeometry.Offset = new Vector2(0.5f, 0.5f);
        _outerBorderShape = compositor.CreateSpriteShape(_outerBorderGeometry);
        _outerBorderBrush = compositor.CreateLinearGradientBrush();
        _outerBorderBrush.StartPoint = new Vector2(0f, 0f);
        _outerBorderBrush.EndPoint = new Vector2(1f, 1f);
        _outerBorderBrush.MappingMode = CompositionMappingMode.Relative;
        _outerBorderBrush.ColorStops.Add(compositor.CreateColorGradientStop(0f, ColorHelper.FromArgb(0x38, 255, 255, 255)));
        _outerBorderBrush.ColorStops.Add(compositor.CreateColorGradientStop(1f, ColorHelper.FromArgb(0x10, 255, 255, 255)));
        _outerBorderShape.StrokeBrush = _outerBorderBrush;
        _outerBorderShape.StrokeThickness = 1f;
        _outerBorderVisual.Shapes.Add(_outerBorderShape);
        ElementCompositionPreview.SetElementChildVisual(SidebarOuterBorderHost, _outerBorderVisual);

        _borderVisualSizeExpr = compositor.CreateExpressionAnimation("Vector2(props.Width, props.Height)");
        _borderVisualSizeExpr.SetReferenceParameter("props", _animProps);
        _borderGeomSizeExpr = compositor.CreateExpressionAnimation("Vector2(Max(0.0f, props.Width - 1.0f), Max(0.0f, props.Height - 1.0f))");
        _borderGeomSizeExpr.SetReferenceParameter("props", _animProps);
        _borderGeomRadiusExpr = compositor.CreateExpressionAnimation(
            "Vector2(Max(0.0f, Min(props.Radius, Min(props.Width, props.Height) * 0.5f) - 0.5f), Max(0.0f, Min(props.Radius, Min(props.Width, props.Height) * 0.5f) - 0.5f))");
        _borderGeomRadiusExpr.SetReferenceParameter("props", _animProps);

        _outerBorderVisual.StartAnimation("Size", _borderVisualSizeExpr);
        _outerBorderGeometry.StartAnimation("Size", _borderGeomSizeExpr);
        _outerBorderGeometry.StartAnimation("CornerRadius", _borderGeomRadiusExpr);

        var pillVisual = ElementCompositionPreview.GetElementVisual(SelectionPillClipHost);
        _pillClipGeometry = compositor.CreateRoundedRectangleGeometry();
        _pillClipGeometry.CornerRadius = new Vector2(SelectionPillCornerRadius);
        _pillClip = compositor.CreateGeometricClip(_pillClipGeometry);
        pillVisual.Clip = _pillClip;

        _pillClipSizeExpr = compositor.CreateExpressionAnimation($"Vector2(Max(0.0f, props.Width - 14.0f), {SelectionPillHeight:F1}f)");
        _pillClipSizeExpr.SetReferenceParameter("props", _animProps);
        _pillClipGeometry.StartAnimation("Size", _pillClipSizeExpr);

        _pillBorderVisual = compositor.CreateShapeVisual();
        _pillBorderVisual.Size = new Vector2(ExpandedWidthF - 14f, SelectionPillHeight);
        _pillBorderGeometry = compositor.CreateRoundedRectangleGeometry();
        _pillBorderGeometry.Offset = new Vector2(0.5f, 0.5f);
        _pillBorderGeometry.CornerRadius = new Vector2(SelectionPillCornerRadius - 0.5f);
        _pillBorderShape = compositor.CreateSpriteShape(_pillBorderGeometry);
        _pillBorderBrush = compositor.CreateColorBrush(ColorHelper.FromArgb(0x30, 255, 255, 255));
        _pillBorderShape.StrokeBrush = _pillBorderBrush;
        _pillBorderShape.StrokeThickness = 1f;
        _pillBorderVisual.Shapes.Add(_pillBorderShape);
        ElementCompositionPreview.SetElementChildVisual(SelectionPillBorderHost, _pillBorderVisual);

        _pillBorderGeomSizeExpr = compositor.CreateExpressionAnimation($"Vector2(Max(0.0f, props.Width - 15.0f), {SelectionPillHeight - 1f:F1}f)");
        _pillBorderGeomSizeExpr.SetReferenceParameter("props", _animProps);
        _pillBorderGeometry.StartAnimation("Size", _pillBorderGeomSizeExpr);
    }

    private void UpdateHitTestClip(bool allowExpanded)
    {
        double w = allowExpanded ? ExpandedWidth : CollapsedWidth;
        double h = ActualHeight > 0 ? ActualHeight : SidebarCapsule.ActualHeight;
        _hitTestClip.Rect = new Windows.Foundation.Rect(0, 0, w, Math.Max(0, h));
    }

    private void NavigationSidebar_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateHitTestClip(IsExpanded || _activePaneBatch is not null);

    private double _lastFrostedWidth = -1;
    private double _lastFrostedHeight = -1;
    private bool _isInteractiveResize;

    public void SetInteractiveResize(bool active)
    {
        if (_isInteractiveResize == active) return;
        _isInteractiveResize = active;
        if (!active && _animProps is null && FrostedBackdropHost.ActualWidth > 0 && FrostedBackdropHost.ActualHeight > 0)
        {
            double w = FrostedBackdropHost.ActualWidth;
            double h = FrostedBackdropHost.ActualHeight;
            if (Math.Abs(w - _lastFrostedWidth) >= 1.0 || Math.Abs(h - _lastFrostedHeight) >= 1.0)
            {
                _lastFrostedWidth = w;
                _lastFrostedHeight = h;
                _frostedGlass?.UpdateSize(w, h);
            }
        }
    }

    private void FrostedBackdropHost_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_isInteractiveResize || _animProps is not null) return;
        if (Math.Abs(e.NewSize.Width - _lastFrostedWidth) < 1.0 && Math.Abs(e.NewSize.Height - _lastFrostedHeight) < 1.0)
            return;
        _lastFrostedWidth = e.NewSize.Width;
        _lastFrostedHeight = e.NewSize.Height;
        _frostedGlass?.UpdateSize(e.NewSize.Width, e.NewSize.Height);
    }

    private void SidebarCapsule_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _animProps?.InsertScalar("Height", (float)Math.Max(0, e.NewSize.Height));
        UpdateHitTestClip(IsExpanded || _activePaneBatch is not null);
        UpdateSelectionIndicator(animate: false);
    }

    private void SidebarItem_SizeChanged(object sender, SizeChangedEventArgs e) => UpdateSelectionIndicator(animate: false);

    private void ItemsScrollViewer_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        bool targetIsFooter = string.Equals(_selectedTarget, "settings", StringComparison.OrdinalIgnoreCase);
        double currentOffset = ItemsScrollViewer.VerticalOffset;
        if (Math.Abs(currentOffset - _lastScrollOffset) <= 0.5)
        {
            // No actual scroll occurred: a visible click can still raise
            // ViewChanged (focus bring-into-view) with an unchanged offset.
            // Never stop/snap here - a running click-slide owns
            // TranslateTransform.Y until it completes. (_lastScrollOffset is
            // intentionally not updated, so cumulative micro-scrolls during
            // a real animated scroll still cross the threshold and track.)
            UpdateSelectionClip(targetIsFooter);
            return;
        }
        _lastScrollOffset = currentOffset;
        if (!e.IsIntermediate)
        {
            // Scroll finished: no slide storyboard may own the pill now;
            // the live track below settles it dead-center on its button.
            _selectionStoryboard?.Stop();
            _selectionStoryboard = null;
        }
        // Every frame (intermediate and final) tracks the button's exact
        // live position. Clipped auto-scrolls deliberately run NO competing
        // pill storyboard (ChangeView's easing would drift against a
        // separate CubicEase), so the pill stays locked to its button.
        UpdateSelectionIndicator(animate: false);
        UpdateSelectionClip(targetIsFooter);
    }

    public void TogglePane() => SetPaneOpen(!IsExpanded);

    public void SetThemeService(ThemeService service)
    {
        if (ReferenceEquals(_themeService, service)) return;
        if (_frostedGlass is not null) _frostedGlass.SetThemeService(null);
        if (_themeSubscriptionActive && _themeService is not null)
            _themeService.Changed -= ThemeService_Changed;
        _themeSubscriptionActive = false;
        _themeService = service;
        _frostedGlass?.SetThemeService(service);
        if (IsLoaded) SubscribeThemeService();
    }

    private FrameworkElement? _externalBackdropHost;

    public void SetFrostedBackdropHost(FrameworkElement host)
    {
        if (ReferenceEquals(_externalBackdropHost, host)) return;
        _externalBackdropHost = host;
        if (IsLoaded)
        {
            _frostedGlass?.Dispose();
            _frostedGlass = null;
            InitializeFrostedGlass();
        }
    }

    private void InitializeFrostedGlass()
    {
        FrameworkElement host = _externalBackdropHost ?? FrostedBackdropHost;
        try
        {
            SidebarCapsule.Background = TransparentBrush;
            _frostedGlass ??= new SideNavFrostedGlass(host);
            _frostedGlass.SetThemeService(_themeService);
            if (_animProps is not null) _frostedGlass.BindSizeProperties(_animProps);
            else _frostedGlass.UpdateSize(host.ActualWidth, host.ActualHeight);
        }
        catch (Exception ex)
        {
            // Keep a modest translucent surface if backdrop composition effects are unavailable.
            System.Diagnostics.Debug.WriteLine($"[NavigationSidebar] Frosted glass fallback: {ex.Message}");
            _frostedGlass?.Dispose();
            _frostedGlass = null;
            SidebarCapsule.Background = new SolidColorBrush(ColorHelper.FromArgb(0x38, 22, 27, 36));
        }
    }

    private void Sidebar_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureCapsuleClip();
        _animProps?.InsertScalar("Height", (float)Math.Max(0, SidebarCapsule.ActualHeight));
        UpdateSidebarDividerMargins(_currentCapsuleWidth);
        UpdateHitTestClip(IsExpanded);
        SubscribeThemeService();
        InitializeFrostedGlass();

        UpdateSelectionIndicator(animate: false);
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsLoaded && _selectedTarget is not null)
                UpdateSelectionIndicator(animate: false);
        });
    }

    private void Sidebar_LayoutUpdated(object? sender, object e)
    {
        if (_selectionInitialized || _selectedTarget is null || _selectionRefreshQueued || !IsLoaded) return;
        _selectionRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            _selectionRefreshQueued = false;
            if (IsLoaded && !_selectionInitialized && _selectedTarget is not null)
                UpdateSelectionIndicator(animate: false);
        });
    }

    private void Sidebar_Unloaded(object sender, RoutedEventArgs e)
    {
        if (_themeSubscriptionActive && _themeService is not null)
            _themeService.Changed -= ThemeService_Changed;
        _themeSubscriptionActive = false;
        _activePaneBatch = null;
        _frostedGlass?.Dispose();
        _frostedGlass = null;
        if (_animProps is not null)
        {
            _capsuleClipGeometry?.StopAnimation("Size");
            _capsuleClipGeometry?.StopAnimation("CornerRadius");
            _outerBorderVisual?.StopAnimation("Size");
            _outerBorderGeometry?.StopAnimation("Size");
            _outerBorderGeometry?.StopAnimation("CornerRadius");
            _pillClipGeometry?.StopAnimation("Size");
            _pillBorderGeometry?.StopAnimation("Size");
            _animProps.Dispose();
            _animProps = null;
        }
        ElementCompositionPreview.GetElementVisual(SidebarCapsule).Clip = null;
        ElementCompositionPreview.SetElementChildVisual(SidebarOuterBorderHost, null);
        ElementCompositionPreview.GetElementVisual(SelectionPillClipHost).Clip = null;
        ElementCompositionPreview.SetElementChildVisual(SelectionPillBorderHost, null);
        _capsuleSizeExpr?.Dispose();
        _capsuleRadiusExpr?.Dispose();
        _borderVisualSizeExpr?.Dispose();
        _borderGeomSizeExpr?.Dispose();
        _borderGeomRadiusExpr?.Dispose();
        _pillClipSizeExpr?.Dispose();
        _pillBorderGeomSizeExpr?.Dispose();
        _capsuleClip?.Dispose();
        _capsuleClip = null;
        _capsuleClipGeometry?.Dispose();
        _capsuleClipGeometry = null;
        _outerBorderVisual?.Dispose();
        _outerBorderShape?.Dispose();
        _outerBorderGeometry?.Dispose();
        _outerBorderBrush?.Dispose();
        _pillClip?.Dispose();
        _pillClip = null;
        _pillClipGeometry?.Dispose();
        _pillClipGeometry = null;
        _pillBorderVisual?.Dispose();
        _pillBorderShape?.Dispose();
        _pillBorderGeometry?.Dispose();
        _pillBorderBrush?.Dispose();
    }

    private void SubscribeThemeService()
    {
        if (_themeService is null || _themeSubscriptionActive) return;
        _themeService.Changed += ThemeService_Changed;
        _themeSubscriptionActive = true;
        ApplyThemeAccent();
    }

    private void ThemeService_Changed(object? sender, EventArgs e)
    {
        if (DispatcherQueue.HasThreadAccess) ApplyThemeAccent();
        else DispatcherQueue.TryEnqueue(ApplyThemeAccent);
    }

    private void ApplyThemeAccent()
    {
        if (_themeService is null) return;
        var palette = ThemePalette.All.FirstOrDefault(item => item.Name == _themeService.Settings.Theme) ?? ThemePalette.All[0];
        string hex = palette.Accent;
        if (hex.Length == 7) hex = "#FF" + hex[1..];
        var color = ColorHelper.FromArgb(
            Convert.ToByte(hex.Substring(1, 2), 16),
            Convert.ToByte(hex.Substring(3, 2), 16),
            Convert.ToByte(hex.Substring(5, 2), 16),
            Convert.ToByte(hex.Substring(7, 2), 16));
        SelectionAccent.Background = new SolidColorBrush(color);
    }

    public void SetSidebarExpanded(bool expanded, bool animate = true) => SetPaneOpen(expanded, animate);

    public void SetPaneOpen(bool isOpen, bool animate = true)
    {
        if (IsExpanded == isOpen) return;
        IsExpanded = isOpen;
        int generation = ++_paneAnimGeneration;
        ItemsScrollViewer.VerticalScrollBarVisibility = isOpen ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;

        float targetWidth = isOpen ? ExpandedWidthF : CollapsedWidthF;
        float targetRadius = isOpen ? ExpandedRadiusF : CollapsedRadiusF;

        if (isOpen) UpdateHitTestClip(true);
        PaneStateChanged?.Invoke(isOpen, animate);

        AnimateLabels(isOpen);
        if (!animate || !IsLoaded || _animProps is null)
        {
            _activePaneBatch = null;
            _animProps?.StopAnimation("Width");
            _animProps?.StopAnimation("Radius");
            _animProps?.InsertScalar("Width", targetWidth);
            _animProps?.InsertScalar("Radius", targetRadius);
            UpdateSidebarDividerMargins(targetWidth);
            _currentCapsuleWidth = targetWidth;
            _currentCapsuleRadius = targetRadius;
            UpdateHitTestClip(isOpen);
            PaneAnimationCompleted?.Invoke();
            return;
        }

        EnsureCapsuleClip();
        if (UseHostSynchronizedTransition)
        {
            _activePaneBatch = null;
            _animProps!.StopAnimation("Width");
            _animProps.StopAnimation("Radius");
            return;
        }
        var compositor = _animProps!.Compositor;
        var easeOut = compositor.CreateCubicBezierEasingFunction(new Vector2(0.333f, 1.0f), new Vector2(0.667f, 1.0f));
        var duration = TimeSpan.FromMilliseconds(PaneAnimationDurationMs);

        var widthAnim = compositor.CreateScalarKeyFrameAnimation();
        widthAnim.Duration = duration;
        widthAnim.InsertKeyFrame(1.0f, targetWidth, easeOut);

        var radiusAnim = compositor.CreateScalarKeyFrameAnimation();
        radiusAnim.Duration = duration;
        radiusAnim.InsertKeyFrame(1.0f, targetRadius, easeOut);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _activePaneBatch = batch;
        _animProps.StartAnimation("Width", widthAnim);
        _animProps.StartAnimation("Radius", radiusAnim);
        batch.End();
        batch.Completed += (_, _) =>
        {
            if (generation != _paneAnimGeneration) return;
            _activePaneBatch = null;
            UpdateSidebarDividerMargins(targetWidth);
            _currentCapsuleWidth = targetWidth;
            _currentCapsuleRadius = targetRadius;
            UpdateHitTestClip(IsExpanded);
            PaneAnimationCompleted?.Invoke();
        };
    }

    public void ApplyTransitionDimensions(double width, double radius)
    {
        UpdateSidebarDividerMargins(width);
        _currentCapsuleWidth = width;
        _currentCapsuleRadius = radius;
        if (_animProps is null) return;
        _animProps.InsertScalar("Width", (float)width);
        _animProps.InsertScalar("Radius", (float)radius);
    }

    // The sidebar content is laid out at the full 216 width and revealed by
    // the composition clip (52 collapsed <-> 216 expanded), so a plain
    // stretched divider would always run into the clip's right edge when
    // collapsed. Compensate the right margin against the current capsule
    // width so the line keeps a constant 10px visual inset from both edges
    // at any width (10..206 expanded, 10..42 collapsed - dead-center).
    private void UpdateSidebarDividerMargins(double capsuleWidth)
    {
        if (!double.IsFinite(capsuleWidth)) return;
        double right = Math.Clamp(226d - capsuleWidth, 10d, 174d);
        var margin = new Thickness(10, 6, right, 6);
        if (SidebarNavSeparator.Margin.Left != margin.Left
            || SidebarNavSeparator.Margin.Top != margin.Top
            || SidebarNavSeparator.Margin.Right != margin.Right
            || SidebarNavSeparator.Margin.Bottom != margin.Bottom)
            SidebarNavSeparator.Margin = margin;
        // Footer divider meets the ScrollViewer row pixel-to-pixel.
        var footerMargin = new Thickness(10, 0, right, 6);
        if (SidebarFooterSeparator.Margin != footerMargin)
            SidebarFooterSeparator.Margin = footerMargin;
    }

    public void CompleteHostTransition(bool isOpen)
    {
        float targetWidth = isOpen ? ExpandedWidthF : CollapsedWidthF;
        float targetRadius = isOpen ? ExpandedRadiusF : CollapsedRadiusF;
        _activePaneBatch = null;
        _currentCapsuleWidth = targetWidth;
        _currentCapsuleRadius = targetRadius;
        UpdateSidebarDividerMargins(targetWidth);
        if (_animProps is not null)
        {
            _animProps.StopAnimation("Width");
            _animProps.StopAnimation("Radius");
            _animProps.InsertScalar("Width", targetWidth);
            _animProps.InsertScalar("Radius", targetRadius);
        }
        UpdateHitTestClip(isOpen);
        PaneAnimationCompleted?.Invoke();
    }

    /// <summary>Bounds of the button inside the nav viewport, or null.</summary>
    private Windows.Foundation.Rect? NavButtonBounds(Button button)
    {
        if (!button.IsLoaded || ItemsScrollViewer.ViewportHeight <= 0) return null;
        try
        {
            return button.TransformToVisual(ItemsScrollViewer)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, button.ActualWidth, button.ActualHeight));
        }
        catch (Exception) { return null; }
    }

    /// <summary>Smoothly scrolls a clipped button into view. Returns true
    /// only when it actually scrolled. Already-visible buttons never scroll,
    /// so their normal click-slide runs untouched. Settings lives in the
    /// fixed footer, never in the scroll list.</summary>
    private bool EnsureNavButtonVisible(Button button)
    {
        if (ReferenceEquals(button, NavSettings)) return false;
        if (NavButtonBounds(button) is not { } bounds) return false;
        double viewport = ItemsScrollViewer.ViewportHeight;
        if (bounds.Top >= 0 && bounds.Bottom <= viewport) return false; // fully visible: no scroll

        double current = ItemsScrollViewer.VerticalOffset;
        double target = bounds.Top < 0
            ? current + bounds.Top
            : current + (bounds.Bottom - viewport);
        target = Math.Clamp(target, 0, Math.Max(0, ItemsScrollViewer.ScrollableHeight));
        // Only the actually achievable scroll counts (target was clamped).
        double actualDelta = target - current;
        if (Math.Abs(actualDelta) < 0.5) return false;

        // No competing pill storyboard here: ChangeView's internal easing
        // would drift against a separate 220ms pill animation mid-scroll.
        // ItemsScrollViewer_ViewChanged live-tracks the button instead.
        ItemsScrollViewer.ChangeView(null, target, null, disableAnimation: false);
        UpdateSelectionClip(targetIsFooter: false);
        return true;
    }

    public void SetSelectedTarget(string? target, bool animate = true)
    {
        string? normalizedTarget = NormalizeTarget(target);
        bool selectionChanged = !string.Equals(_selectedTarget, normalizedTarget, StringComparison.OrdinalIgnoreCase);
        _selectedTarget = normalizedTarget;
        foreach (var button in NavigationButtons)
            button.Background = TransparentBrush;
        Button? selected = null;
        bool scrolled = false;
        if (selectionChanged && normalizedTarget is not null)
        {
            // Programmatic selection also reveals partially clipped items.
            selected = NavigationButtons
                .FirstOrDefault(button => string.Equals(button.Tag as string, normalizedTarget, StringComparison.OrdinalIgnoreCase));
            if (selected is not null)
                scrolled = EnsureNavButtonVisible(selected);
        }
        if (scrolled)
        {
            // EnsureNavButtonVisible started the smooth scroll only (no pill
            // storyboard). ViewChanged live-tracks the pill onto its button
            // on every frame; snapping here would use the pre-scroll Y.
            UpdateSelectionClip(ReferenceEquals(selected, NavSettings));
        }
        else if (!selectionChanged && _selectionStoryboard is not null)
        {
            // Same-target re-selection while a slide is running: the shell
            // re-syncs the route right after a nav click (SynchronizeShell-
            // Chrome -> SetSelectedTarget(sameTarget, animate: true)). The
            // selection did not change, so UpdateSelectionIndicator(false)
            // would stop the just-started slide and snap instantly - this
            // was why scrollable->scrollable clicks never animated (the
            // Settings overlay path never re-syncs, so it worked). Leave
            // TranslateTransform.Y and the storyboard completely untouched
            // until the 220ms slide completes and locks Y itself.
        }
        else
        {
            // Normal visible click (or non-scrolling selection): plain slide.
            UpdateSelectionIndicator(animate && selectionChanged);
        }
    }

    public void RefreshSelectionIndicator(bool animate = false) => UpdateSelectionIndicator(animate);

    private static string? NormalizeTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        return target.Trim().ToLowerInvariant() switch
        {
            "home" => "home",
            "songs" or "library" or "hidden_files" or "artist_detail" or "album_detail" or "genre_detail" => "songs",
            "folders" or "folder_detail" => "folders",
            "playlists" or "playlist_detail" => "playlists",
            "favorites" => "favorites",
            "recent" or "recent_add" or "most_played" => "recent",
            "equalizer" => "equalizer",
            "sound_effects" => "sound_effects",
            "themes" => "themes",
            "sleep_timer" => "sleep_timer",
            "settings" => "settings",
            "exit" => "exit",
            _ => null
        };
    }

    private void UpdateSelectionIndicator(bool animate)
    {
        int generation = _selectionGeneration;
        if (animate)
        {
            generation = ++_selectionGeneration;
            _selectionStoryboard?.Stop();
            _selectionStoryboard = null;
        }
        Button? selectedButton = _selectedTarget is null
            ? null
            : NavigationButtons.FirstOrDefault(button => string.Equals(button.Tag as string, _selectedTarget, StringComparison.OrdinalIgnoreCase));

        if (selectedButton is null)
        {
            UpdateSelectionClip(targetIsFooter: false);
            if (!animate)
            {
                if (_selectionStoryboard is null)
                {
                    SelectionIndicatorHost.Visibility = Visibility.Collapsed;
                    SelectionIndicatorHost.Opacity = 0;
                    _selectionInitialized = false;
                }
                return;
            }
            if (SelectionIndicatorHost.Visibility != Visibility.Visible) return;
            AnimateSelectionOpacity(0, generation, collapseOnComplete: true);
            return;
        }

        UpdateSelectionClip(ReferenceEquals(selectedButton, NavSettings));

        if (!IsLoaded || !selectedButton.IsLoaded || SidebarCapsule.ActualWidth <= 0 || selectedButton.ActualHeight <= 0)
        {
            SelectionIndicatorHost.Visibility = Visibility.Collapsed;
            SelectionIndicatorHost.Opacity = 0;
            _selectionInitialized = false;
            return;
        }

        Windows.Foundation.Rect bounds;
        try
        {
            // One shared pill over the whole sidebar: coordinates relative to
            // the sidebar container so it slides between the nav list and the
            // fixed Settings footer.
            bounds = selectedButton.TransformToVisual(SidebarCapsule)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, selectedButton.ActualWidth, selectedButton.ActualHeight));
        }
        catch (InvalidOperationException)
        {
            return;
        }
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        // Items inside the scroll viewport must not paint over the footer:
        // hide the pill when its button scrolled out (Settings is exempt).
        if (!ReferenceEquals(selectedButton, NavSettings))
        {
            try
            {
                var inViewport = selectedButton.TransformToVisual(ItemsScrollViewer)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, selectedButton.ActualWidth, selectedButton.ActualHeight));
                if (inViewport.Bottom <= 0 || inViewport.Top >= ItemsScrollViewer.ViewportHeight)
                {
                    SelectionIndicatorHost.Visibility = Visibility.Collapsed;
                    SelectionIndicatorHost.Opacity = 0;
                    _selectionInitialized = false;
                    return;
                }
            }
            catch (Exception) { }
        }

        var transform = (TranslateTransform)SelectionIndicatorHost.RenderTransform;
        // Vertical position is controlled EXCLUSIVELY by TranslateTransform.Y
        // (never Canvas.Top, which would double-offset against the transform).
        double currentY = transform.Y;
        double targetY = bounds.Y;
        bool shouldAnimate = animate && _selectionInitialized && SelectionIndicatorHost.Visibility == Visibility.Visible;
        SelectionIndicatorHost.Width = ExpandedWidth;
        SelectionIndicatorHost.Height = bounds.Height;
        SelectionIndicatorHost.Visibility = Visibility.Visible;
        if (animate || _selectionStoryboard is null) SelectionIndicatorHost.Opacity = 1;
        SelectionAccent.HorizontalAlignment = FlowDirection == FlowDirection.RightToLeft
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Left;

        if (!animate)
        {
            // Exact live track: every ViewChanged frame (manual scroll and
            // clipped auto-scroll, intermediate and final) goes through here.
            _selectionStoryboard?.Stop();
            _selectionStoryboard = null;
            transform.Y = targetY;
            _selectionInitialized = true;
            return;
        }

        if (!shouldAnimate || Math.Abs(currentY - targetY) < 0.5)
        {
            transform.Y = targetY;
            _selectionInitialized = true;
            return;
        }

        // Stop the previous slide before creating/beginning the new one, so
        // From/To are set on a quiescent storyboard (exactly once per click).
        _selectionStoryboard?.Stop();
        _selectionStoryboard = null;
        var animation = new DoubleAnimation
        {
            From = currentY,
            To = targetY,
            Duration = TimeSpan.FromMilliseconds(220),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            // (RenderTransform).(TranslateTransform.Y) is a dependent
            // property: without this the slide does not run on visible clicks.
            EnableDependentAnimation = true
        };
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        Storyboard.SetTarget(animation, transform);
        Storyboard.SetTargetProperty(animation, "Y");
        storyboard.Completed += (_, _) =>
        {
            if (generation != _selectionGeneration) return;
            storyboard.Stop();
            transform.Y = targetY;
            _selectionStoryboard = null;
        };
        _selectionStoryboard = storyboard;
        _selectionInitialized = true;
        storyboard.Begin();
    }

    /// <summary>Clips the shared selection canvas to the nav viewport while the
    /// active item is inside the scroll list, so the pill stops at the exact
    /// same pixel line as the icon. Cleared for Settings (or during the slide),
    /// letting the pill cross the divider smoothly.</summary>
    private void UpdateSelectionClip(bool targetIsFooter)
    {
        if (targetIsFooter || ItemsScrollViewer.ActualHeight <= 0)
        {
            SelectionIndicatorCanvas.Clip = null;
            return;
        }
        try
        {
            var viewport = ItemsScrollViewer.TransformToVisual(SelectionIndicatorCanvas)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, ItemsScrollViewer.ActualWidth, ItemsScrollViewer.ActualHeight));
            SelectionIndicatorCanvas.Clip = new Microsoft.UI.Xaml.Media.RectangleGeometry { Rect = viewport };
        }
        catch (Exception) { }
    }

    private void AnimateSelectionOpacity(double opacity, int generation, bool collapseOnComplete)
    {
        var animation = new DoubleAnimation
        {
            From = SelectionIndicatorHost.Opacity,
            To = opacity,
            Duration = TimeSpan.FromMilliseconds(180),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        Storyboard.SetTarget(animation, SelectionIndicatorHost);
        Storyboard.SetTargetProperty(animation, "Opacity");
        storyboard.Completed += (_, _) =>
        {
            if (generation != _selectionGeneration) return;
            if (collapseOnComplete) SelectionIndicatorHost.Visibility = Visibility.Collapsed;
            _selectionStoryboard = null;
        };
        _selectionStoryboard = storyboard;
        storyboard.Begin();
    }

    private UIElement CreateItemContent(string target, string label)
    {
        var layout = new Grid { Height = 40, HorizontalAlignment = HorizontalAlignment.Stretch, ColumnSpacing = 0 };
        // Match the exact 52-DIP collapsed capsule width with zero horizontal margin
        // so every icon stays mathematically dead-center when collapsed or expanded.
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(CollapsedWidth) });
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        // Every icon uses the identical 17x17 centered box. The sleep-timer
        // geometry (18x21) previously got a special 20x20 Path box, whose
        // non-square aspect left the glyph sitting left of pill center vs
        // siblings. Give it the same 17 box via a centering Viewbox (the
        // 18x21 Path fills its own bounds exactly inside it).
        double iconSize = target == "exit" ? 12 : 17;
        var glyph = target == "sound_effects"
            ? CreateSoundEffectsIcon(iconSize, GetIconBrush(target))
            : (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load($"<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"{GetIconData(target)}\" Fill=\"#FFFFFFFF\" Stretch=\"Uniform\" Width=\"{iconSize}\" Height=\"{iconSize}\" HorizontalAlignment=\"Center\" VerticalAlignment=\"Center\" />");
        if (target != "sound_effects") glyph.Fill = GetIconBrush(target);
        FrameworkElement iconElement = glyph;
        if (target == "sleep_timer")
        {
            glyph.Width = 18;
            glyph.Height = 21;
            glyph.Stretch = Microsoft.UI.Xaml.Media.Stretch.Fill;
            iconElement = new Viewbox
            {
                Width = 17,
                Height = 17,
                Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = glyph
            };
        }
        Grid.SetColumn(iconElement, 0);
        layout.Children.Add(iconElement);
        var text = new TextBlock
        {
            Text = label,
            Margin = new Thickness(0, 0, 14, 0),
            FontSize = 13,
            FontWeight = Microsoft.UI.Text.FontWeights.Medium,
            Foreground = target == "exit" ? new SolidColorBrush(ColorHelper.FromArgb(255, 255, 122, 122)) : new SolidColorBrush(ColorHelper.FromArgb(208, 255, 255, 255)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Opacity = 0,
            RenderTransform = new TranslateTransform { X = LabelCollapsedOffsetX },
            IsTextSelectionEnabled = false
        };
        _itemLabels.Add(text);
        Grid.SetColumn(text, 1);
        layout.Children.Add(text);
        return layout;
    }

    private void AnimateLabels(bool expand)
    {
        _labelStoryboard?.Stop();
        _labelStoryboard = null;

        // Same 200ms CubicEase clock as the host width transition, with the
        // fade retimed against it: expand fades in over the last 85% (30ms
        // delay), collapse fades out within the first 65% (130ms) while the
        // X slide runs the full duration - in both directions labels glide
        // (-12 <-> 0) instead of being sliced by the capsule edge.
        var storyboard = new Storyboard();
        foreach (var label in _itemLabels)
        {
            var fade = new DoubleAnimation
            {
                From = label.Opacity,
                To = expand ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(expand ? PaneAnimationDurationMs * 0.85 : PaneAnimationDurationMs * 0.65),
                BeginTime = expand ? TimeSpan.FromMilliseconds(PaneAnimationDurationMs * 0.15) : TimeSpan.Zero,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(fade, label);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);

            if (label.RenderTransform is TranslateTransform transform)
            {
                var slide = new DoubleAnimation
                {
                    From = transform.X,
                    To = expand ? 0 : LabelCollapsedOffsetX,
                    Duration = TimeSpan.FromMilliseconds(PaneAnimationDurationMs),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(slide, transform);
                Storyboard.SetTargetProperty(slide, "X");
                storyboard.Children.Add(slide);
            }
        }
        _labelStoryboard = storyboard;
        storyboard.Begin();
    }

    private static Brush GetIconBrush(string target) => target switch
    {
        "favorites" => new SolidColorBrush(ColorHelper.FromArgb(255, 255, 90, 90)),
        "exit" => new SolidColorBrush(ColorHelper.FromArgb(255, 255, 90, 90)),
        _ => new SolidColorBrush(ColorHelper.FromArgb(208, 255, 255, 255))
    };

    internal static string GetIconData(string target) => target switch
    {
        "home" => "M12,3 L2,12 H5 V20 C5,20.55 5.45,21 6,21 H10 V14 H14 V21 H18 C18.55,21 19,20.55 19,20 V12 H22 Z",
        "songs" => "M18.85,2.00 L9.54,3.74 L8.76,4.34 L8.64,17.20 L7.44,16.83 L6.35,16.83 L5.39,17.08 L4.13,17.98 L3.65,18.94 L3.65,19.84 L4.13,20.86 L4.91,21.52 L6.41,22.00 L7.32,22.00 L8.64,21.64 L9.72,20.74 L10.08,19.96 L10.14,9.09 L10.62,8.43 L18.07,6.80 L18.79,7.05 L18.85,15.03 L17.83,14.67 L16.38,14.67 L15.00,15.21 L14.04,16.29 L13.86,17.62 L14.16,18.40 L14.82,19.12 L16.38,19.78 L17.29,19.84 L18.67,19.54 L19.33,19.18 L20.05,18.40 L20.35,17.62 L20.35,2.96 L19.93,2.24 L19.45,2.00 L18.91,2.00 Z",
        "folders" => "M3,5 C3,3.9 3.9,3 5,3 L9.6,3 C10.4,3 11.1,3.4 11.6,4.1 L12.9,5.9 C13.2,6.3 13.6,6.5 14,6.5 L19,6.5 C20.1,6.5 21,7.4 21,8.5 L21,18 C21,19.1 20.1,20 19,20 L5,20 C3.9,20 3,19.1 3,18 Z M5,8.5 L19,8.5 L19,18 L5,18 Z",
        "playlists" => "M3,4 C3,3.45 3.45,3 4,3 L15,3 C15.55,3 16,3.45 16,4 C16,4.55 15.55,5 15,5 L4,5 C3.45,5 3,4.55 3,4 Z M3,9 C3,8.45 3.45,8 4,8 L13,8 C13.55,8 14,8.45 14,9 C14,9.55 13.55,10 13,10 L4,10 C3.45,10 3,9.55 3,9 Z M3,14 C3,13.45 3.45,13 4,13 L11,13 C11.55,13 12,13.45 12,14 C12,14.55 11.55,15 11,15 L4,15 C3.45,15 3,14.55 3,14 Z M16,11.5 C15.45,11.15 14.75,11.55 14.75,12.2 L14.75,19.8 C14.75,20.45 15.45,20.85 16,20.5 L21.8,16.7 C22.3,16.35 22.3,15.65 21.8,15.3 Z",
        "favorites" => "M12,21.35 L10.55,20.03 C5.4,15.36 2,12.27 2,8.5 C2,5.41 4.42,3 7.5,3 C9.24,3 10.91,3.81 12,5.08 C13.09,3.81 14.76,3 16.5,3 C19.58,3 22,5.41 22,8.5 C22,12.27 18.6,15.36 13.45,20.03 Z",
        "recent" => "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C17.52,22 22,17.52 22,12 C22,6.48 17.52,2 12,2 Z M12,4 C16.42,4 20,7.58 20,12 C20,16.42 16.42,20 12,20 C7.58,20 4,16.42 4,12 C4,7.58 7.58,4 12,4 Z M11.5,6 C11.5,5.45 11.95,5 12.5,5 C13.05,5 13.5,5.45 13.5,6 L13.5,11.8 L16.85,13.8 C17.32,14.08 17.47,14.7 17.18,15.16 C16.9,15.63 16.29,15.78 15.82,15.5 L12,13.2 C11.69,13.01 11.5,12.68 11.5,12.32 Z",
        "equalizer" => "M4,3 C4.55,3 5,3.45 5,4 L5,6 C6.16,6.42 7,7.51 7,8.8 C7,10.09 6.16,11.18 5,11.6 L5,20 C5,20.55 4.55,21 4,21 C3.45,21 3,20.55 3,20 L3,11.6 C1.84,11.18 1,10.09 1,8.8 C1,7.51 1.84,6.42 3,6 L3,4 C3,3.45 3.45,3 4,3 Z M12,3 C12.55,3 13,3.45 13,4 L13,13 C14.16,13.42 15,14.51 15,15.8 C15,17.09 14.16,18.18 13,18.6 L13,20 C13,20.55 12.55,21 12,21 C11.45,21 11,20.55 11,20 L11,18.6 C9.84,18.18 9,17.09 9,15.8 C9,14.51 9.84,13.42 11,13 L11,4 C11,3.45 11.45,3 12,3 Z M20,3 C20.55,3 21,3.45 21,4 L21,9 C22.16,9.42 23,10.51 23,11.8 C23,13.09 22.16,14.18 21,14.6 L21,20 C21,20.55 20.55,21 20,21 C19.45,21 19,20.55 19,20 L19,14.6 C17.84,14.18 17,13.09 17,11.8 C17,10.51 17.84,9.42 19,9 L19,4 C19,3.45 19.45,3 20,3 Z",
        "sound_effects" => "M3,11 C3,6.03 7.03,2 12,2 C16.97,2 21,6.03 21,11 M3,11 L3,16 C3,17.1 3.9,18 5,18 L6.5,18 L6.5,10 L5,10 C3.9,10 3,10.9 3,12 M21,11 L21,16 C21,17.1 20.1,18 19,18 L17.5,18 L17.5,10 L19,10 C20.1,10 21,10.9 21,12 M9.5,12 L9.5,15 M12,9.5 L12,16.5 M14.5,12 L14.5,15",
        "themes" => "M12,2 C6.48,2 2,6.48 2,12 C2,17.52 6.48,22 12,22 C13.38,22 14.5,20.88 14.5,19.5 C14.5,18.86 14.24,18.27 13.82,17.84 C13.4,17.41 13.14,16.83 13.14,16.18 C13.14,14.8 14.26,13.68 15.64,13.68 L17.5,13.68 C19.98,13.68 22,11.66 22,9.18 C22,5.21 17.52,2 12,2 Z M6.5,11.5 C5.67,11.5 5,10.83 5,10 C5,9.17 5.67,8.5 6.5,8.5 C7.33,8.5 8,9.17 8,10 C8,10.83 7.33,11.5 6.5,11.5 Z M9.5,7.5 C8.67,7.5 8,6.83 8,6 C8,5.17 8.67,4.5 9.5,4.5 C10.33,4.5 11,5.17 11,6 C11,6.83 10.33,7.5 9.5,7.5 Z M14.5,7.5 C13.67,7.5 13,6.83 13,6 C13,5.17 13.67,4.5 14.5,4.5 C15.33,4.5 16,5.17 16,6 C16,6.83 15.33,7.5 14.5,7.5 Z M17.5,11.5 C16.67,11.5 16,10.83 16,10 C16,9.17 16.67,8.5 17.5,8.5 C18.33,8.5 19,9.17 19,10 C19,10.83 18.33,11.5 17.5,11.5 Z",
        "sleep_timer" => "M10,2 L14,2 C14.55,2 15,2.45 15,3 C15,3.55 14.55,4 14,4 L13,4 L13,5.08 C17.56,5.56 21,9.39 21,14 C21,18.97 16.97,23 12,23 C7.03,23 3,18.97 3,14 C3,9.39 6.44,5.56 11,5.08 L11,4 L10,4 C9.45,4 9,3.55 9,3 C9,2.45 9.45,2 10,2 Z M12,7 C8.13,7 5,10.13 5,14 C5,17.87 8.13,21 12,21 C15.87,21 19,17.87 19,14 C19,10.13 15.87,7 12,7 Z M12,9 C12.55,9 13,9.45 13,10 L13,13.59 L15.71,16.29 C16.1,16.68 16.1,17.32 15.71,17.71 C15.32,18.1 14.68,18.1 14.29,17.71 L11.29,14.71 C11.1,14.52 11,14.27 11,14 L11,10 C11,9.45 11.45,9 12,9 Z",
        "settings" => "M12,15.5 C10.07,15.5 8.5,13.93 8.5,12 C8.5,10.07 10.07,8.5 12,8.5 C13.93,8.5 15.5,10.07 15.5,12 C15.5,13.93 13.93,15.5 12,15.5 Z M19.43,12.98 C19.47,12.66 19.5,12.33 19.5,12 C19.5,11.67 19.47,11.34 19.43,11.02 L21.54,9.37 L19.66,5.27 L16.56,6.05 C16.04,5.65 15.48,5.32 14.87,5.07 L14.49,2.42 L10,2.42 L9.13,5.07 L4.95,5.05 L2.34,8.73 L4.57,11.02 C4.53,11.34 4.5,11.67 4.5,12 L2.46,14.63 L4.34,18.73 L7.44,17.95 C7.96,18.35 8.52,18.68 9.13,18.93 L9.51,21.58 L14.49,21.58 L14.87,18.93 L19.05,18.95 L21.66,15.27 Z",
        "exit" => "M5.3,5.3 C5.9,4.7 6.8,4.7 7.4,5.3 L12,9.9 L16.6,5.3 C17.2,4.7 18.1,4.7 18.7,5.3 C19.3,5.9 19.3,6.8 18.7,7.4 L14.1,12 L18.7,16.6 C19.3,17.2 19.3,18.1 18.7,18.7 C18.1,19.3 17.2,19.3 16.6,18.7 L12,14.1 L7.4,18.7 C6.8,19.3 5.9,19.3 5.3,18.7 C4.7,18.1 4.7,17.2 5.3,16.6 L9.9,12 L5.3,7.4 C4.7,6.8 4.7,5.9 5.3,5.3 Z",
        _ => "M12,3 L2,12 H5 V20 H10 V14 H14 V20 H19 V12 H22 Z"
    };

    internal static Microsoft.UI.Xaml.Shapes.Path CreateSoundEffectsIcon(double size, Brush stroke)
    {
        const string geometry = "M3,11 C3,6.03 7.03,2 12,2 C16.97,2 21,6.03 21,11 M3,11 L3,16 C3,17.1 3.9,18 5,18 L6.5,18 L6.5,10 L5,10 C3.9,10 3,10.9 3,12 M21,11 L21,16 C21,17.1 20.1,18 19,18 L17.5,18 L17.5,10 L19,10 C20.1,10 21,10.9 21,12 M9.5,12 L9.5,15 M12,9.5 L12,16.5 M14.5,12 L14.5,15";
        var icon = (Microsoft.UI.Xaml.Shapes.Path)XamlReader.Load($"<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Data=\"{geometry}\" Stretch=\"Uniform\" Width=\"{size + 3}\" Height=\"{size}\" />");
        icon.Fill = new SolidColorBrush(Colors.Transparent);
        icon.Stroke = stroke;
        icon.StrokeThickness = 1.6;
        icon.StrokeStartLineCap = PenLineCap.Round;
        icon.StrokeEndLineCap = PenLineCap.Round;
        icon.StrokeLineJoin = PenLineJoin.Round;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        return icon;
    }

    private void ToggleButton_Click(object sender, RoutedEventArgs e) => TogglePane();

    private void NavigationButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string target }) return;
        // Always request the animated selection (exactly one slide per
        // click). SetSelectedTarget runs the plain TranslateTransform.Y
        // slide for visible buttons; clipped buttons smooth-scroll with
        // ViewChanged live-tracking instead of a competing storyboard.
        SetSelectedTarget(target, animate: true);
        NavigationRequested?.Invoke(target);
    }

    private void NavigationButton_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button && !string.Equals(button.Tag as string, _selectedTarget, StringComparison.OrdinalIgnoreCase))
        {
            UpdateHoverPlateWidth(button);
            button.Background = Equals(button.Tag, "exit") ? ExitHoverBrush : HoverBrush;
        }
    }

    private void NavigationButton_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button)
        {
            UpdateHoverPlateWidth(button);
            button.Background = Equals(button.Tag, "exit") ? ExitHoverBrush : PressedBrush;
        }
    }

    private void UpdateHoverPlateWidth(Button button)
    {
        if (VisualTreeHelper.GetChildrenCount(button) > 0
            && VisualTreeHelper.GetChild(button, 0) is Grid root
            && VisualTreeHelper.GetChildrenCount(root) > 0
            && VisualTreeHelper.GetChild(root, 0) is Border plate)
        {
            plate.HorizontalAlignment = HorizontalAlignment.Left;
            plate.Margin = new Thickness(7, 0, 0, 0);
            plate.Width = (IsExpanded ? ExpandedWidth : CollapsedWidth) - 14d;
        }
    }

    private void NavigationButton_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button)
            button.Background = string.Equals(button.Tag as string, _selectedTarget, StringComparison.OrdinalIgnoreCase)
                ? TransparentBrush
                : Equals(button.Tag, "exit") ? ExitHoverBrush : HoverBrush;
    }

    private void NavigationButton_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button) button.Background = TransparentBrush;
    }
}

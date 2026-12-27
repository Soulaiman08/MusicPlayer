using System;
using System.Runtime.CompilerServices;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Input;
using MusicPlayer.WinUI.Controls;

namespace MusicPlayer.WinUI.Pages;

public sealed partial class HomePage : UserControl
{
    private readonly ConditionalWeakTable<Button, HomeCardAnimationState> _homeCardAnimationStates = new();

    public Grid LayoutRoot => HomeRoot;
    public Border Panel => HomePanel;
    public TextBlock StatusText => WindowStatusText;
    public Grid ShortcutsHost => HomeShortcutsHost;
    public ItemsControl PlaylistsHost => HomePlaylistsHost;
    public Border EmptyLibraryState => HomeEmptyLibrary;
    public Border EmptyPlaylistsState => HomeEmptyPlaylists;
    public ScrollViewer PlaylistsScrollSurface => HomePlaylistsScrollViewer;
    public FrameworkElement EmptyStatesScrollSurface => HomeEmptyStatesHost;
    public void UpdateShortcutLayout() => ConfigureShortcutGrid(attachHover: true);
    public event RoutedEventHandler? NewPlaylistRequested;

    public void ResetLayout()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        Width = double.NaN;
        Margin = new Thickness(0);
        HomeRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
        HomeRoot.VerticalAlignment = VerticalAlignment.Stretch;
        HomeRoot.Width = double.NaN;
        HomeRoot.Margin = new Thickness(0);
        HomePanel.HorizontalAlignment = HorizontalAlignment.Stretch;
        HomePanel.VerticalAlignment = VerticalAlignment.Stretch;
        HomePanel.Width = double.NaN;
        HomePanel.Margin = new Thickness(20, 24, 28, 0);

        InvalidateMeasure();
        HomeRoot.InvalidateMeasure();
        UpdatePanelWidth(HomeRoot.ActualWidth);
        DispatcherQueue.TryEnqueue(() => UpdatePanelWidth(HomeRoot.ActualWidth));
    }

    public HomePage()
    {
        InitializeComponent();
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Stretch;
        HomeRoot.SizeChanged += (_, args) => UpdatePanelWidth(args.NewSize.Width);
        HomePanel.SizeChanged += (_, _) => ConfigureShortcutGrid(attachHover: false);
        HomePlaylistsScrollViewer.SizeChanged += (_, _) => UpdatePlaylistCardLayout();
        HomePlaylistsHost.SizeChanged += (_, _) => UpdatePlaylistCardLayout();
        // Same hover/press animation as the toolbar pills.
        AddActionPillButtonBehavior.Attach(CreateFirstPlaylistButton);
        Loaded += (_, _) =>
        {
            UpdatePanelWidth(HomeRoot.ActualWidth);
            UpdatePlaylistCardLayout();
        };
        AddActionPillButtonBehavior.Attach(NewPlaylistButton);
        AddActionPillButtonBehavior.Attach(CreateFirstPlaylistButton);
    }

    private void UpdatePanelWidth(double viewportWidth)
    {
        if (!double.IsFinite(viewportWidth) || viewportWidth <= 0) return;
        // Let the panel stretch to the available viewport, capped by MaxWidth
        // in XAML. Assigning Width here constrained wide windows to a stale or
        // incorrectly measured ScrollViewer viewport.
        HomePanel.Width = double.NaN;
        HomePanel.HorizontalAlignment = HorizontalAlignment.Stretch;
        ConfigureShortcutGrid(attachHover: false);
    }

    private void ConfigureShortcutGrid(bool attachHover = false)
    {
        HomeShortcutsHost.Width = double.NaN;
        HomeShortcutsHost.HorizontalAlignment = HorizontalAlignment.Stretch;
        HomeShortcutsHost.Clip = null;
        if (!attachHover) return;
        for (int index = 0; index < HomeShortcutsHost.Children.Count; index++)
        {
            if (HomeShortcutsHost.Children[index] is not Button card) continue;
            card.Width = double.NaN;
            card.HorizontalAlignment = HorizontalAlignment.Stretch;
            AttachCardHoverAnimation(card);
        }
    }

    public void UpdatePlaylistCardLayout()
    {
        HomePlaylistsHost.Clip = null;
        var wrapGrid = FindDescendant<ItemsWrapGrid>(HomePlaylistsHost);
        if (wrapGrid is not null)
            wrapGrid.Clip = null;
        if (!IsLoaded) return;

        // Compact left-aligned cards: preferred width 215 with a fixed 14px right/
        // bottom gap (never space-between/justified). The wrap cell is card + gap,
        // so toggling the navigation pane only re-wraps rows — the 14px spacing
        // itself never changes. Width clamps via
        // Math.Min(215, (containerWidth - totalGaps) / visibleCount) only when the
        // container is narrower than one compact card, mirroring WPF's
        // CompactCardWidthConverter.
        const double preferredWidth = 215;
        const double gap = 14;
        double width = HomePlaylistsScrollViewer.ViewportWidth;
        if (!double.IsFinite(width) || width <= 0) width = HomePlaylistsScrollViewer.ActualWidth;
        if (!double.IsFinite(width) || width <= 0) return;

        int visibleCount = Math.Max(1, (int)((width + gap) / (preferredWidth + gap)));
        double fittedWidth = (width - (visibleCount - 1) * gap) / visibleCount;
        double cardWidth = Math.Min(preferredWidth, Math.Max(1, fittedWidth));

        if (wrapGrid is not null)
        {
            wrapGrid.ItemWidth = cardWidth + gap;
            wrapGrid.ItemHeight = 88;
        }
        foreach (var button in HomePlaylistsHost.Items.OfType<Button>())
        {
            button.Width = cardWidth;
            button.HorizontalAlignment = HorizontalAlignment.Left;
            button.Height = 74;
            button.Margin = new Thickness(0, 0, gap, gap);
            AttachCardHoverAnimation(button);
        }
    }

    private void AttachCardHoverAnimation(Button card)
    {
        if (_homeCardAnimationStates.TryGetValue(card, out _)) return;

        var visual = ElementCompositionPreview.GetElementVisual(card);
        var surface = FindRoundedCardSurface(card);
        var state = new HomeCardAnimationState(surface, surface?.Background, surface?.BorderBrush, visual, FindCardZIndexTarget(card));
        _homeCardAnimationStates.Add(card, state);

        // Vector XAML scale on the card root (EnableDependentAnimation):
        // the element and its text are scaled directly instead of stretching
        // a rasterized composition snapshot.
        card.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        var scaleTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        card.RenderTransform = scaleTransform;
        var scaleEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleDuration = new Duration(TimeSpan.FromMilliseconds(200));
        var scaleX = new DoubleAnimation { Duration = scaleDuration, EasingFunction = scaleEase, EnableDependentAnimation = true };
        var scaleY = new DoubleAnimation { Duration = scaleDuration, EasingFunction = scaleEase, EnableDependentAnimation = true };
        var scaleStoryboard = new Storyboard();
        scaleStoryboard.Children.Add(scaleX);
        scaleStoryboard.Children.Add(scaleY);
        Storyboard.SetTarget(scaleX, scaleTransform);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        Storyboard.SetTarget(scaleY, scaleTransform);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        scaleStoryboard.Completed += (_, _) =>
        {
            if (Math.Abs(state.LastScaleTarget - 1f) >= 0.001f) return;
            // Exact snap: residual fractional scale keeps text soft.
            scaleTransform.ScaleX = 1;
            scaleTransform.ScaleY = 1;
            scaleStoryboard.Stop();
        };
        state.Transform = scaleTransform;
        state.ScaleStoryboard = scaleStoryboard;
        state.ScaleX = scaleX;
        state.ScaleY = scaleY;
        card.Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        card.BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        card.BorderThickness = new Thickness(0);
        card.Padding = new Thickness(0);
        card.CornerRadius = new CornerRadius(16);
        var transparentBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0));
        card.Resources["ButtonBackgroundPointerOver"] = transparentBrush;
        card.Resources["ButtonBackgroundPressed"] = transparentBrush;
        card.Resources["ButtonBorderBrushPointerOver"] = transparentBrush;
        card.Resources["ButtonBorderBrushPressed"] = transparentBrush;
        if (surface is not null)
            surface.CornerRadius = new CornerRadius(16);
        card.Clip = null;
        UpdateCardCenterPoint(card, state, card.ActualWidth, card.ActualHeight);
        card.SizeChanged += (_, args) => UpdateCardCenterPoint(card, state, args.NewSize.Width, args.NewSize.Height);
        card.PointerEntered += (_, _) =>
        {
            state.IsHovered = true;
            Canvas.SetZIndex(card, 10);
            Canvas.SetZIndex(state.ZIndexTarget, 10);
            // Exact center at hover time so the scale expands symmetrically within
            // the 8px buffer (215 * 0.03 / 2 ~ 3.2px overflow) and never touches a clip edge.
            UpdateCardCenterPoint(card, state, card.ActualWidth, card.ActualHeight);
            AnimateCardScale(state, 1.03f);
            AnimateCardGlow(state, hovered: true);
        };
        card.PointerExited += (_, _) =>
        {
            state.IsHovered = false;
            Canvas.SetZIndex(card, 0);
            Canvas.SetZIndex(state.ZIndexTarget, 0);
            AnimateCardScale(state, 1f);
            AnimateCardGlow(state, hovered: false);
        };
        card.PointerPressed += (_, _) =>
        {
            Canvas.SetZIndex(card, 10);
            Canvas.SetZIndex(state.ZIndexTarget, 10);
            AnimateCardScale(state, 0.985f);
        };
        card.PointerReleased += (_, _) => AnimateCardScale(state, state.IsHovered ? 1.03f : 1f);
        card.PointerCanceled += (_, _) => AnimateCardScale(state, state.IsHovered ? 1.03f : 1f);
    }

    private static UIElement FindCardZIndexTarget(Button card)
    {
        DependencyObject current = card;
        while (VisualTreeHelper.GetParent(current) is DependencyObject parent)
        {
            if (parent is Panel && current is UIElement zIndexTarget)
                return zIndexTarget;
            current = parent;
        }
        return card;
    }

    private static Border? FindRoundedCardSurface(Button card)
    {
        if (card.Content is not DependencyObject content)
            return null;
        return FindRoundedCardSurface(content, null);
    }

    private static Border? FindRoundedCardSurface(DependencyObject parent, Border? best)
    {
        if (parent is Border border
            && border.CornerRadius.TopLeft > (best?.CornerRadius.TopLeft ?? 0))
            best = border;

        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int index = 0; index < count; index++)
            best = FindRoundedCardSurface(VisualTreeHelper.GetChild(parent, index), best);
        return best;
    }

    private static void UpdateCardCenterPoint(Button card, HomeCardAnimationState state, double width, double height)
    {
        // Whole-pixel center: fractional values smear text and edges.
        state.Visual.CenterPoint = new Vector3(MathF.Round((float)width / 2f), MathF.Round((float)height / 2f), 0f);
    }

    private static void AnimateCardScale(HomeCardAnimationState state, float scale)
    {
        if (state.Transform is not { } transform || state.ScaleStoryboard is not { } storyboard
            || state.ScaleX is not { } x || state.ScaleY is not { } y)
            return;
        var visual = state.Visual;
        visual.StopAnimation("Scale");
        visual.Scale = Vector3.One;
        storyboard.Stop();
        transform.ScaleX = state.LastScaleTarget;
        transform.ScaleY = state.LastScaleTarget;
        x.From = state.LastScaleTarget;
        x.To = scale;
        y.From = state.LastScaleTarget;
        y.To = scale;
        state.LastScaleTarget = scale;
        storyboard.Begin();
    }

    private static void AnimateCardGlow(HomeCardAnimationState state, bool hovered)
    {
        if (state.Surface is null) return;
        AnimateCardBrush(state.Surface, state, isBackground: true, hovered);
        AnimateCardBrush(state.Surface, state, isBackground: false, hovered);
    }

    private static void AnimateCardBrush(Border surface, HomeCardAnimationState state, bool isBackground, bool hovered)
    {
        var originalBrush = isBackground ? state.OriginalBackground : state.OriginalBorderBrush;
        var brush = isBackground ? state.BackgroundBrush : state.BorderBrush;
        var previousAnimation = isBackground ? state.BackgroundAnimation : state.BorderAnimation;
        previousAnimation?.Stop();

        if (brush is null)
        {
            var fallback = isBackground
                ? Windows.UI.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF);
            var startColor = originalBrush is SolidColorBrush originalSolid ? originalSolid.Color : fallback;
            brush = new SolidColorBrush(startColor);
            if (isBackground)
            {
                state.BackgroundBrush = brush;
                surface.Background = brush;
            }
            else
            {
                state.BorderBrush = brush;
                surface.BorderBrush = brush;
            }
        }

        var target = hovered
            ? Windows.UI.Color.FromArgb(isBackground ? (byte)0x2A : (byte)0x66, 0xFF, 0xFF, 0xFF)
            : originalBrush is SolidColorBrush solid
                ? solid.Color
                : Windows.UI.Color.FromArgb(0, 0xFF, 0xFF, 0xFF);
        var storyboard = new Storyboard();
        var animation = new ColorAnimation
        {
            From = brush.Color,
            To = target,
            Duration = new Duration(TimeSpan.FromMilliseconds(160)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, brush);
        Storyboard.SetTargetProperty(animation, "Color");
        storyboard.Children.Add(animation);

        if (isBackground)
            state.BackgroundAnimation = storyboard;
        else
            state.BorderAnimation = storyboard;

        storyboard.Completed += (_, _) =>
        {
            if (hovered || state.IsHovered) return;
            if (isBackground && ReferenceEquals(state.BackgroundAnimation, storyboard))
            {
                surface.Background = state.OriginalBackground;
                state.BackgroundBrush = null;
                state.BackgroundAnimation = null;
            }
            else if (!isBackground && ReferenceEquals(state.BorderAnimation, storyboard))
            {
                surface.BorderBrush = state.OriginalBorderBrush;
                state.BorderBrush = null;
                state.BorderAnimation = null;
            }
        };
        storyboard.Begin();
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void NewPlaylist_Click(object sender, RoutedEventArgs e) => NewPlaylistRequested?.Invoke(sender, e);

    private sealed class HomeCardAnimationState(Border? surface, Brush? originalBackground, Brush? originalBorderBrush, Visual visual, UIElement zIndexTarget)
    {
        public Border? Surface { get; } = surface;
        public Brush? OriginalBackground { get; } = originalBackground;
        public Brush? OriginalBorderBrush { get; } = originalBorderBrush;
        public Visual Visual { get; } = visual;
        public UIElement ZIndexTarget { get; } = zIndexTarget;
        public bool IsHovered { get; set; }
        public SolidColorBrush? BackgroundBrush { get; set; }
        public SolidColorBrush? BorderBrush { get; set; }
        public Storyboard? BackgroundAnimation { get; set; }
        public Storyboard? BorderAnimation { get; set; }
        // Vector XAML scale (EnableDependentAnimation) - not a composition
        // bitmap stretch, so text and corners stay crisp during hover.
        public ScaleTransform? Transform { get; set; }
        public Storyboard? ScaleStoryboard { get; set; }
        public DoubleAnimation? ScaleX { get; set; }
        public DoubleAnimation? ScaleY { get; set; }
        public float LastScaleTarget { get; set; } = 1f;
    }
}

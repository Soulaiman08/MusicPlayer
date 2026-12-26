using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using MusicPlayer.ViewModels;

namespace MusicPlayer.Views;

public partial class HomeContent : UserControl
{
    private static readonly Color CardBackground = Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Color CardBorderTop = Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF);
    private static readonly Color CardBorderBottom = Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF);
    private static readonly Color CardHoverBackground = Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF);
    private static readonly Color CardHoverBorderTop = Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF);
    private static readonly Color CardHoverBorderBottom = Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF);
    private readonly ConditionalWeakTable<Border, CardAnimationState> _cardAnimationStates = new();

    public HomeContent()
    {
        InitializeComponent();
    }

    private MainWindow? OwnerWindow => Window.GetWindow(this) as MainWindow;

    private void AllSongsCard_Click(object sender, MouseButtonEventArgs e) => NavigateTo("songs");
    private void FoldersCard_Click(object sender, MouseButtonEventArgs e) => NavigateTo("folders");
    private void FavoritesCard_Click(object sender, MouseButtonEventArgs e) => NavigateTo("favorites");
    private void RecentPlayCard_Click(object sender, MouseButtonEventArgs e) => NavigateTo("recent");
    private void RecentAddCard_Click(object sender, MouseButtonEventArgs e) => NavigateTo("recent_add");
    private void MostPlayCard_Click(object sender, MouseButtonEventArgs e) => NavigateTo("most_played");

    private void HomeCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not Border card) return;
        SetCardZIndex(card, 10);
        AnimateCard(card, 1.03, CardHoverBackground, CardHoverBorderTop, CardHoverBorderBottom);
    }

    private void HomeCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not Border card) return;
        SetCardZIndex(card, 0);
        AnimateCard(card, 1, CardBackground, CardBorderTop, CardBorderBottom);
    }

    private void HomeCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border card)
        {
            SetCardZIndex(card, 10);
            AnimateCard(card, 0.985, CardHoverBackground, CardHoverBorderTop, CardHoverBorderBottom);
        }
    }

    private void HomeCard_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border card) return;
        bool isHovered = card.IsMouseOver;
        SetCardZIndex(card, isHovered ? 10 : 0);
        AnimateCard(card, isHovered ? 1.03 : 1, isHovered ? CardHoverBackground : CardBackground,
            isHovered ? CardHoverBorderTop : CardBorderTop,
            isHovered ? CardHoverBorderBottom : CardBorderBottom);
    }

    private void HomeCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border card)
        {
            SetCardZIndex(card, 0);
            GetCardAnimationState(card);
        }
    }

    private void SetCardZIndex(Border card, int zIndex)
    {
        Panel.SetZIndex(card, zIndex);
        if (ItemsControl.ContainerFromElement(PlaylistsItemsControl, card) is UIElement container)
            Panel.SetZIndex(container, zIndex);
    }

    private void AnimateCard(Border card, double scaleValue, Color background, Color borderTop, Color borderBottom)
    {
        var state = GetCardAnimationState(card);

        var duration = new Duration(TimeSpan.FromMilliseconds(160));
        // Unified root scale (1.03 hover / 0.985 press / 1.0 leave), 200ms
        // ease-out, snapping to exact 1.0 on leave completion.
        var splineDuration = TimeSpan.FromMilliseconds(200);
        var scaleX = MotionTokens.SplineAnimation(state.Scale.ScaleX, scaleValue, splineDuration, 0.22, 1.0, 0.36, 1.0);
        var scaleY = MotionTokens.SplineAnimation(state.Scale.ScaleY, scaleValue, splineDuration, 0.22, 1.0, 0.36, 1.0);
        if (Math.Abs(scaleValue - 1.0) < 0.001)
        {
            scaleX.Completed += (_, _) => SnapScaleToIdentity(state.Scale);
            scaleY.Completed += (_, _) => SnapScaleToIdentity(state.Scale);
        }
        state.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleX);
        state.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleY);
        AnimateBrush(state.Background, background, duration);
        AnimateBrush(state.BorderTop, borderTop, duration);
        AnimateBrush(state.BorderBottom, borderBottom, duration);
    }

    private CardAnimationState GetCardAnimationState(Border card)
    {
        if (_cardAnimationStates.TryGetValue(card, out var state))
            return state;

        var scale = new ScaleTransform(1, 1);
        var background = new SolidColorBrush(CardBackground);
        var borderTop = new GradientStop(CardBorderTop, 0);
        var borderBottom = new GradientStop(CardBorderBottom, 1);
        var border = new LinearGradientBrush(new GradientStopCollection { borderTop, borderBottom }, new Point(0.5, 0), new Point(0.5, 1));
        state = new CardAnimationState(scale, background, border, borderTop, borderBottom);
        _cardAnimationStates.Add(card, state);

        // The glass background stays its own Border behind the content, but
        // the scale animates the WHOLE CARD ROOT (see below): background,
        // border, icon and text scale as one unit, so corners never distort.
        var backgroundLayer = new Border
        {
            Name = "CardBackground",
            Background = background,
            BorderBrush = border,
            BorderThickness = new Thickness(1),
            CornerRadius = card.CornerRadius
        };
        // Detach the existing content FIRST: while it is still card.Child it
        // is the logical child of the Border, and adding it to the wrapper
        // throws "Specified element is already the logical child of another
        // element". Guard against double-wrapping if the wrapper is already
        // installed (e.g. state re-created after a template refresh).
        var existingChild = card.Child;
        card.Child = null;
        if (existingChild is Grid existingWrapper
            && existingWrapper.Children.Count > 0
            && existingWrapper.Children[0] is Border { Name: "CardBackground" })
        {
            // Already wrapped: keep the real content (second child), drop
            // the stale wrapper/background rather than losing the card body.
            existingChild = existingWrapper.Children.Count > 1 ? existingWrapper.Children[1] : null;
            existingWrapper.Children.Clear();
        }

        var wrapper = new Grid();
        // Force ClearType for the text/icon layer even while the sibling
        // background animates (WPF otherwise falls back to grayscale AA).
        RenderOptions.SetClearTypeHint(wrapper, ClearTypeHint.Enabled);
        wrapper.Children.Add(backgroundLayer);
        if (existingChild is not null)
        {
            if (existingChild is FrameworkElement content)
            {
                var padding = card.Padding;
                content.Margin = new Thickness(
                    content.Margin.Left + padding.Left,
                    content.Margin.Top + padding.Top,
                    content.Margin.Right + padding.Right,
                    content.Margin.Bottom + padding.Bottom);
            }
            wrapper.Children.Add(existingChild);
        }
        card.Padding = new Thickness(0);
        card.Background = Brushes.Transparent;
        card.BorderBrush = Brushes.Transparent;
        card.BorderThickness = new Thickness(0);
        // Unified hover scale on the card root (centered): border, badge,
        // icon and text scale as one unit with no corner distortion.
        card.RenderTransformOrigin = new Point(0.5, 0.5);
        card.RenderTransform = scale;
        card.Child = wrapper;
        return state;
    }

    private static void SnapScaleToIdentity(ScaleTransform scale)
    {
        try
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            scale.ScaleX = 1;
            scale.ScaleY = 1;
        }
        catch (InvalidOperationException) { }
    }

    private static void AnimateBrush(SolidColorBrush brush, Color color, Duration duration)
    {
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(brush.Color, color, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private static void AnimateBrush(GradientStop stop, Color color, Duration duration)
    {
        stop.BeginAnimation(GradientStop.ColorProperty, new ColorAnimation(stop.Color, color, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    private void NavigateTo(string view)
    {
        MusicPlayer.Diagnostics.NavigationProbe.BeginNavigation("home", view, "Enter");
        OwnerWindow?.ViewModel?.NavigateCommand.Execute(view);
    }

    private void NewPlaylist_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.ShowNewPlaylistOverlay();

    private void PlaylistItem_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement card && card.DataContext is PlaylistViewModel playlist)
            OwnerWindow?.BeginPlaylistHeroFromCard(card, playlist, fromPopup: false);
    }

    private void PlaylistRename_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.PlaylistRename_Click(sender, e);

    private void PlaylistContextPlay_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.PlaylistContextPlay_Click(sender, e);

    private void PlaylistContextDelete_Click(object sender, RoutedEventArgs e)
        => OwnerWindow?.PlaylistContextDelete_Click(sender, e);

    private sealed class CardAnimationState
    {
        public CardAnimationState(ScaleTransform scale, SolidColorBrush background, LinearGradientBrush border, GradientStop borderTop, GradientStop borderBottom)
        {
            Scale = scale;
            Background = background;
            Border = border;
            BorderTop = borderTop;
            BorderBottom = borderBottom;
        }

        public ScaleTransform Scale { get; }
        public SolidColorBrush Background { get; }
        public LinearGradientBrush Border { get; }
        public GradientStop BorderTop { get; }
        public GradientStop BorderBottom { get; }
    }
}

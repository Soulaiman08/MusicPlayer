using System.Collections.Specialized;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MusicPlayer.Views.Controls;

public partial class AnimatedTabStrip : UserControl
{
    private static readonly Duration PillDuration = new(TimeSpan.FromMilliseconds(220));
    private readonly List<Button> _buttons = new();
    private INotifyCollectionChanged? _observedTabs;
    private long _contentAnimationId;
    private double _currentPillX;
    private int _lastSelectedIndex = -1;
    private string[] _lastTabLabels = Array.Empty<string>();

    public static readonly DependencyProperty TabsProperty = DependencyProperty.Register(
        nameof(Tabs),
        typeof(IEnumerable<string>),
        typeof(AnimatedTabStrip),
        new FrameworkPropertyMetadata(Array.Empty<string>(), OnTabsChanged));

    public static readonly DependencyProperty SelectedIndexProperty = DependencyProperty.Register(
        nameof(SelectedIndex),
        typeof(int),
        typeof(AnimatedTabStrip),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedIndexChanged));

    public static readonly DependencyProperty TargetContentProperty = DependencyProperty.Register(
        nameof(TargetContent),
        typeof(FrameworkElement),
        typeof(AnimatedTabStrip),
        new FrameworkPropertyMetadata(null));

    public AnimatedTabStrip()
    {
        InitializeComponent();
    }

    public IEnumerable<string> Tabs
    {
        get => (IEnumerable<string>)GetValue(TabsProperty);
        set => SetValue(TabsProperty, value);
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public FrameworkElement? TargetContent
    {
        get => (FrameworkElement?)GetValue(TargetContentProperty);
        set => SetValue(TargetContentProperty, value);
    }

    public event EventHandler? SelectionChanged;

    private static void OnTabsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (AnimatedTabStrip)d;
        if (control._observedTabs != null)
            control._observedTabs.CollectionChanged -= control.OnTabsCollectionChanged;

        control._observedTabs = e.NewValue as INotifyCollectionChanged;
        if (control._observedTabs != null)
            control._observedTabs.CollectionChanged += control.OnTabsCollectionChanged;

        control.RebuildButtons();
    }

    private static void OnSelectedIndexChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (AnimatedTabStrip)d;
        int oldIndex = control._lastSelectedIndex >= 0 ? control._lastSelectedIndex : (int)e.OldValue;
        int newIndex = (int)e.NewValue;
        control._lastSelectedIndex = newIndex;
        control.UpdateSelection(animate: true);
        if (oldIndex != newIndex)
            control.AnimateTargetContent(oldIndex, newIndex);
    }

    private void AnimateTargetContent(int oldIndex, int newIndex)
    {
        var target = TargetContent;
        if (target == null || oldIndex < 0 || newIndex < 0)
            return;

        var translation = GetOrCreateTranslation(target);
        long animationId = ++_contentAnimationId;
        translation.BeginAnimation(TranslateTransform.XProperty, null);
        target.BeginAnimation(UIElement.OpacityProperty, null);

        double fromX = newIndex > oldIndex ? 24 : -24;
        translation.X = fromX;
        target.Opacity = 0.25;

        var duration = TimeSpan.FromMilliseconds(170);
        var slide = MotionTokens.SplineAnimation(fromX, 0, duration, 0.16, 1.0, 0.3, 1.0);
        var fade = MotionTokens.SplineAnimation(0.25, 1.0, duration, 0.16, 1.0, 0.3, 1.0);
        slide.Completed += (_, _) =>
        {
            if (animationId != _contentAnimationId)
                return;

            translation.BeginAnimation(TranslateTransform.XProperty, null);
            translation.X = 0;
            target.BeginAnimation(UIElement.OpacityProperty, null);
            target.Opacity = 1;
        };

        translation.BeginAnimation(TranslateTransform.XProperty, slide, HandoffBehavior.SnapshotAndReplace);
        target.BeginAnimation(UIElement.OpacityProperty, fade, HandoffBehavior.SnapshotAndReplace);
    }

    private static TranslateTransform GetOrCreateTranslation(FrameworkElement target)
    {
        if (target.RenderTransform is TranslateTransform translation)
            return translation;

        if (target.RenderTransform is TransformGroup existingGroup)
        {
            translation = existingGroup.Children.OfType<TranslateTransform>().FirstOrDefault();
            if (translation != null)
                return translation;

            translation = new TranslateTransform();
            existingGroup.Children.Add(translation);
            return translation;
        }

        var group = new TransformGroup();
        if (target.RenderTransform != null && !ReferenceEquals(target.RenderTransform, Transform.Identity))
            group.Children.Add(target.RenderTransform);
        translation = new TranslateTransform();
        group.Children.Add(translation);
        target.RenderTransform = group;
        return translation;
    }

    private void OnTabsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(RebuildButtons);
            return;
        }

        RebuildButtons();
    }

    private void RebuildButtons()
    {
        foreach (var button in _buttons)
            button.Click -= TabButton_Click;
        _buttons.Clear();
        TabCanvas.Children.Clear();
        TabCanvas.Children.Add(ActivePill);

        var labels = Tabs?.ToArray() ?? Array.Empty<string>();
        if (!_lastTabLabels.SequenceEqual(labels, StringComparer.Ordinal))
        {
            _lastSelectedIndex = -1;
            _lastTabLabels = labels;
        }

        if (labels.Length == 0)
        {
            ActivePill.Visibility = Visibility.Collapsed;
            TabCanvas.Width = 0;
            return;
        }

        var tabFontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        var typeface = new Typeface(tabFontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double maxLabelWidth = labels
            .Select(label => new FormattedText(
                label ?? string.Empty,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                14.5,
                Brushes.White,
                pixelsPerDip).WidthIncludingTrailingWhitespace)
            .DefaultIfEmpty(0)
            .Max();
        double buttonWidth = Math.Ceiling(maxLabelWidth + 36);
        const double buttonHeight = 38;
        const double gap = 8;

        if (SelectedIndex < 0)
            SetCurrentValue(SelectedIndexProperty, 0);
        for (int index = 0; index < labels.Length; index++)
        {
            int capturedIndex = index;
            var label = labels[index] ?? string.Empty;
            var button = new Button
            {
                Width = buttonWidth,
                Height = buttonHeight,
                Padding = new Thickness(18, 0, 18, 0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = System.Windows.Input.Cursors.Hand,
                FocusVisualStyle = null,
                Tag = false,
                CommandParameter = capturedIndex,
                VerticalAlignment = VerticalAlignment.Center,
                Content = new TextBlock
                {
                    Text = label,
                    FontFamily = tabFontFamily,
                    FontSize = 14.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xEA, 0xFF, 0xFF, 0xFF)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    LineHeight = 15,
                    Margin = new Thickness(0),
                    RenderTransform = new TranslateTransform { Y = 0 }
                },
                Template = CreateButtonTemplate()
            };

            TextOptions.SetTextFormattingMode(button, TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(button, TextRenderingMode.ClearType);
            Canvas.SetLeft(button, index * (buttonWidth + gap));
            Canvas.SetTop(button, 0);
            button.Click += TabButton_Click;
            _buttons.Add(button);
            TabCanvas.Children.Add(button);
        }

        TabCanvas.Width = labels.Length * buttonWidth + (labels.Length - 1) * gap;
        if (SelectedIndex >= labels.Length)
            SetCurrentValue(SelectedIndexProperty, labels.Length - 1);
        UpdateSelection(animate: false);
    }

    private static ControlTemplate CreateButtonTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var surface = new FrameworkElementFactory(typeof(Border));
        surface.Name = "Surface";
        surface.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
        surface.SetValue(UIElement.SnapsToDevicePixelsProperty, true);

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(presenter);
        template.VisualTree = surface;

        var hover = new MultiTrigger();
        hover.Conditions.Add(new Condition(UIElement.IsMouseOverProperty, true));
        hover.Conditions.Add(new Condition(FrameworkElement.TagProperty, false));
        hover.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x12, 0xFF, 0xFF, 0xFF)), "Surface"));
        template.Triggers.Add(hover);

        var pressed = new MultiTrigger();
        pressed.Conditions.Add(new Condition(UIElement.IsMouseOverProperty, true));
        pressed.Conditions.Add(new Condition(Button.IsPressedProperty, true));
        pressed.Conditions.Add(new Condition(FrameworkElement.TagProperty, false));
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, new SolidColorBrush(Color.FromArgb(0x20, 0xFF, 0xFF, 0xFF)), "Surface"));
        template.Triggers.Add(pressed);

        return template;
    }

    private void TabButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        int index = (int)button.CommandParameter;
        if (index == SelectedIndex)
            return;

        SetCurrentValue(SelectedIndexProperty, index);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateSelection(bool animate)
    {
        if (_buttons.Count == 0 || SelectedIndex < 0 || SelectedIndex >= _buttons.Count)
        {
            ActivePill.Visibility = Visibility.Collapsed;
            foreach (var button in _buttons)
                UpdateButtonState(button, selected: false, animate: false);
            return;
        }

        var targetButton = _buttons[SelectedIndex];
        double targetX = Canvas.GetLeft(targetButton);
        ActivePill.Width = targetButton.ActualWidth > 0 ? targetButton.ActualWidth : targetButton.Width;
        ActivePill.Height = targetButton.ActualHeight > 0 ? targetButton.ActualHeight : targetButton.Height;
        ActivePill.Visibility = Visibility.Visible;

        bool labelAnimate = animate && IsLoaded;
        for (int index = 0; index < _buttons.Count; index++)
            UpdateButtonState(_buttons[index], selected: index == SelectedIndex, animate: labelAnimate);

        if (!animate || !IsLoaded)
        {
            PillTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            PillTranslate.X = targetX;
            _currentPillX = targetX;
            return;
        }

        double startX = PillTranslate.X;
        PillTranslate.BeginAnimation(TranslateTransform.XProperty, null);
        PillTranslate.X = startX;
        _currentPillX = startX;

        var animation = MotionTokens.SplineAnimation(
            _currentPillX,
            targetX,
            PillDuration.TimeSpan,
            0.22, 1.0, 0.36, 1.0);
        animation.Completed += (_, _) =>
        {
            PillTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            PillTranslate.X = targetX;
            _currentPillX = targetX;
        };
        PillTranslate.BeginAnimation(TranslateTransform.XProperty, animation, HandoffBehavior.SnapshotAndReplace);
        _currentPillX = targetX;
    }

    private static void UpdateButtonState(Button button, bool selected, bool animate)
    {
        button.Tag = selected;
        if (button.Content is TextBlock label)
        {
            label.Foreground = selected
                ? new SolidColorBrush(Color.FromRgb(0x3B, 0x82, 0xF6))
                : new SolidColorBrush(Color.FromArgb(0xEA, 0xFF, 0xFF, 0xFF));
            label.FontWeight = selected ? FontWeights.Bold : FontWeights.SemiBold;
            AnimateLabelOpticalCenter(label, selected, animate);
        }
    }

    // The indicator bar under the active tab shifts its optical center up by
    // half the bar height: the active label rests at Y = -1.5 and inactive
    // labels at Y = 0 (centered in the full tab height). Switching animates
    // both labels over 140ms with an ease-out cubic. Mirrors the WinUI strip.
    private static void AnimateLabelOpticalCenter(TextBlock label, bool selected, bool animate)
    {
        if (label.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            label.RenderTransform = transform;
        }

        double target = selected ? -1.5 : 0;
        if (!animate)
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = target;
            return;
        }

        var animation = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(animation, 120);
        transform.BeginAnimation(TranslateTransform.YProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

}

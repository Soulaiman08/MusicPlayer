using System.Collections;
using System.Collections.Specialized;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace MusicPlayer.WinUI.Controls;

public sealed partial class AnimatedTabStrip : UserControl
{
    public static readonly DependencyProperty TabsProperty =
        DependencyProperty.Register(nameof(Tabs), typeof(IList), typeof(AnimatedTabStrip),
            new PropertyMetadata(null, OnTabsChanged));

    public static readonly DependencyProperty SelectedIndexProperty =
        DependencyProperty.Register(nameof(SelectedIndex), typeof(int), typeof(AnimatedTabStrip),
            new PropertyMetadata(-1, OnSelectedIndexChanged));

    private readonly List<Button> _buttons = new();
    private readonly Dictionary<TextBlock, Storyboard> _labelAnimations = new();
    private INotifyCollectionChanged? _observableTabs;
    private CompositionScopedBatch? _indicatorAnimationBatch;
    private bool _indicatorSnapPending = true;
    private bool _hasInitializedSelection;
    private bool _isAnimating;
    private bool _selectionUpdatePending;
    private int _indicatorAnimationGeneration;
    private double _currentPillX;

    public AnimatedTabStrip()
    {
        InitializeComponent();
        TabContainer.SizeChanged += (_, _) => RequestIndicatorSnap();
        ButtonsHost.LayoutUpdated += (_, _) =>
        {
            if (_indicatorSnapPending && !_hasInitializedSelection && !_isAnimating)
                UpdateIndicator(animate: false);
        };
        Loaded += (_, _) => RequestIndicatorSnap();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Visible)
                RequestIndicatorSnap();
        });
    }

    public IList Tabs
    {
        get => (IList?)GetValue(TabsProperty) ?? Array.Empty<string>();
        set => SetValue(TabsProperty, value);
    }

    public int SelectedIndex
    {
        get => (int)GetValue(SelectedIndexProperty);
        set => SetValue(SelectedIndexProperty, value);
    }

    public event EventHandler<AnimatedTabSelectionChangedEventArgs>? SelectionChanged;

    public void SetTabs(IEnumerable<string> tabs)
    {
        ArgumentNullException.ThrowIfNull(tabs);
        var next = tabs.ToList();
        if (Tabs.Count == next.Count && Tabs.Cast<string>().SequenceEqual(next, StringComparer.Ordinal))
            return;
        Tabs = next;
    }

    private static void OnTabsChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var control = (AnimatedTabStrip)sender;
        if (control._observableTabs is not null)
            control._observableTabs.CollectionChanged -= control.Tabs_CollectionChanged;
        control._observableTabs = args.NewValue as INotifyCollectionChanged;
        if (control._observableTabs is not null)
            control._observableTabs.CollectionChanged += control.Tabs_CollectionChanged;
        control.RebuildTabs();
    }

    private static void OnSelectedIndexChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
        => ((AnimatedTabStrip)sender).UpdateSelection(animate: true);

    private void Tabs_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
        => RebuildTabs();

    private void RebuildTabs()
    {
        if (TabsMatchButtons())
            return;

        _indicatorSnapPending = true;
        _hasInitializedSelection = false;
        StopIndicatorAnimations();
        foreach (var storyboard in _labelAnimations.Values)
            storyboard.Stop();
        _labelAnimations.Clear();
        ActivePill.Visibility = Visibility.Collapsed;
        ButtonsHost.Children.Clear();
        _buttons.Clear();
        string[] labels = Enumerable.Range(0, Tabs.Count)
            .Select(index => Convert.ToString(Tabs[index]) ?? string.Empty)
            .ToArray();
        double labelWidth = labels.SelectMany(text => new[]
            {
                MeasureLabel(text, Microsoft.UI.Text.FontWeights.SemiBold),
                MeasureLabel(text, Microsoft.UI.Text.FontWeights.Bold)
            })
            .DefaultIfEmpty(0)
            .Max();
        labelWidth = Math.Ceiling(labelWidth);

        for (int index = 0; index < Tabs.Count; index++)
        {
            int tabIndex = index;
            var label = new TextBlock
            {
                Text = labels[index],
                FontSize = 13.5,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                Foreground = Brush("#FFEAFFFF"),
                Width = labelWidth,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0),
                RenderTransform = new TranslateTransform { Y = 0 }
            };
            var pill = new Border
            {
                Child = label,
                Padding = new Thickness(0),
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Background = Brush("#00000000"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center
            };
            var button = new Button
            {
                Content = pill,
                Tag = tabIndex,
                Width = labelWidth + 32,
                Height = 40,
                MinWidth = 0,
                Padding = new Thickness(16, 0, 16, 0),
                Margin = new Thickness(0, 0, 8, 0),
                Background = Brush("#00000000"),
                BorderThickness = new Thickness(0),
                UseSystemFocusVisuals = false,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch,
                Style = (Style)Resources["TabButtonStyle"]
            };
            button.Click += TabButton_Click;
            button.PointerEntered += (_, _) => SetButtonVisual(button, isPointerOver: true);
            button.PointerExited += (_, _) => SetButtonVisual(button, isPointerOver: false);
            _buttons.Add(button);
            ButtonsHost.Children.Add(button);
        }

        if (SelectedIndex >= Tabs.Count)
            SelectedIndex = Tabs.Count - 1;
        else
            UpdateSelection(animate: false);
    }

    private void TabButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: int nextIndex } || nextIndex == SelectedIndex)
            return;

        int previousIndex = SelectedIndex;
        SelectedIndex = nextIndex;
        int selectedIndex = SelectedIndex;
        if (selectedIndex == previousIndex)
            return;

        SelectionChanged?.Invoke(this, new AnimatedTabSelectionChangedEventArgs(previousIndex, selectedIndex));
    }

    private void UpdateSelection(bool animate)
    {
        _selectionUpdatePending = animate && _hasInitializedSelection;
        for (int index = 0; index < _buttons.Count; index++)
        {
            bool selected = index == SelectedIndex;
            SetButtonVisual(_buttons[index], isPointerOver: false, selected);
            if (_buttons[index].Content is Border pill && pill.Child is TextBlock label)
                AnimateLabelOpticalCenter(label, selected, _selectionUpdatePending);
        }

        if (IsLoaded)
            ButtonsHost.UpdateLayout();
        UpdateIndicator(animate);
        _selectionUpdatePending = false;
    }

    // The 3.5px indicator bar under the active tab shifts its optical center
    // up by half the bar height: the active label rests at Y = -1.5 and
    // inactive labels at Y = 0 (centered in the full tab height). Switching
    // animates both labels over 140ms with an ease-out cubic.
    private void AnimateLabelOpticalCenter(TextBlock label, bool selected, bool animate)
    {
        if (label.RenderTransform is not TranslateTransform transform)
        {
            transform = new TranslateTransform();
            label.RenderTransform = transform;
        }

        double target = selected ? -1.5 : 0;
        if (_labelAnimations.TryGetValue(label, out var previous))
        {
            previous.Stop();
            _labelAnimations.Remove(label);
        }

        if (!animate)
        {
            transform.Y = target;
            return;
        }

        var animation = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(animation, label);
        Storyboard.SetTargetProperty(animation, "(UIElement.RenderTransform).(TranslateTransform.Y)");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (_labelAnimations.TryGetValue(label, out var current) && ReferenceEquals(current, storyboard))
                _labelAnimations.Remove(label);
        };
        _labelAnimations[label] = storyboard;
        storyboard.Begin();
    }

    private void SetButtonVisual(Button button, bool isPointerOver, bool? isSelected = null)
    {
        int index = (int)button.Tag;
        bool selected = isSelected ?? index == SelectedIndex;
        if (button.Content is Border pill && pill.Child is TextBlock label)
        {
            label.Foreground = Brush(selected ? "#FF3B82F6" : isPointerOver ? "#FFFFFFFF" : "#FFEAFFFF");
            label.FontWeight = selected ? Microsoft.UI.Text.FontWeights.Bold : Microsoft.UI.Text.FontWeights.SemiBold;
            pill.Background = Brush(!selected && isPointerOver ? "#12FFFFFF" : "#00000000");
            pill.BorderBrush = Brush("#00000000");
            pill.BorderThickness = new Thickness(0);
        }
    }

    private void UpdateIndicator(bool animate)
    {
        if (_isAnimating && !animate)
            return;

        if (!IsLoaded || SelectedIndex < 0 || SelectedIndex >= _buttons.Count)
        {
            StopIndicatorAnimations();
            ActivePill.Visibility = Visibility.Collapsed;
            _indicatorSnapPending = true;
            return;
        }

        var button = _buttons[SelectedIndex];
        if (!TryGetTarget(button, out float targetX, out float targetWidth, out float targetHeight))
            return;

        ActivePill.Width = targetWidth;
        ActivePill.Height = targetHeight;
        ActivePill.Visibility = Visibility.Visible;
        var visual = ElementCompositionPreview.GetElementVisual(ActivePill);

        if (!animate || !_hasInitializedSelection)
        {
            StopIndicatorAnimations();
            visual.Offset = new Vector3(targetX, 0, 0);
            _currentPillX = targetX;
            _hasInitializedSelection = true;
            _indicatorSnapPending = false;
            return;
        }

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
        var offsetAnimation = compositor.CreateScalarKeyFrameAnimation();
        offsetAnimation.Duration = TimeSpan.FromMilliseconds(220);
        offsetAnimation.InsertKeyFrame(0, (float)_currentPillX);
        offsetAnimation.InsertKeyFrame(1, targetX, easing);

        int generation = ++_indicatorAnimationGeneration;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        _indicatorAnimationBatch = batch;
        _isAnimating = true;
        _currentPillX = targetX;
        batch.Completed += (_, _) =>
        {
            if (generation != _indicatorAnimationGeneration)
                return;

            _isAnimating = false;
            _indicatorAnimationBatch = null;
            visual.Offset = new Vector3(targetX, 0, 0);
            _currentPillX = targetX;
            _hasInitializedSelection = true;
            if (_indicatorSnapPending)
                UpdateIndicator(animate: false);
        };
        visual.StartAnimation("Offset.X", offsetAnimation);
        batch.End();
    }

    private void RequestIndicatorSnap()
    {
        if (_selectionUpdatePending)
            return;

        if (_isAnimating)
        {
            _indicatorSnapPending = true;
            return;
        }

        if (_hasInitializedSelection && SelectedIndex >= 0 && SelectedIndex < _buttons.Count &&
            TryGetTarget(_buttons[SelectedIndex], out float targetX, out _, out _) &&
            Math.Abs(targetX - _currentPillX) < 0.5)
        {
            return;
        }

        _indicatorSnapPending = true;
        UpdateIndicator(animate: false);
    }

    private bool TryGetTarget(Button button, out float x, out float width, out float height)
    {
        x = width = height = 0;
        if (button.ActualWidth <= 0 || button.ActualHeight <= 0 ||
            button.Content is not Border { Child: TextBlock { ActualWidth: > 0 } })
            return false;

        Point target = button.TransformToVisual(TabContainer).TransformPoint(new Point(0, 0));
        x = (float)target.X;
        width = (float)button.ActualWidth;
        height = (float)button.ActualHeight;
        return true;
    }

    private bool TabsMatchButtons()
        => Tabs.Count == _buttons.Count &&
           Enumerable.Range(0, Tabs.Count).All(index =>
               string.Equals(Convert.ToString(Tabs[index]), (_buttons[index].Content as Border)?.Child is TextBlock label ? label.Text : null, StringComparison.Ordinal));

    private static double MeasureLabel(string text, FontWeight fontWeight)
    {
        var measure = new TextBlock { Text = text, FontSize = 13.5, FontWeight = fontWeight };
        measure.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        return measure.DesiredSize.Width;
    }

    private void StopIndicatorAnimations()
    {
        _indicatorAnimationGeneration++;
        var visual = ElementCompositionPreview.GetElementVisual(ActivePill);
        visual.StopAnimation("Offset.X");
        _indicatorAnimationBatch = null;
        _isAnimating = false;
    }

    private static SolidColorBrush Brush(string color) => new(Color.FromArgb(
        Convert.ToByte(color.Substring(1, 2), 16),
        Convert.ToByte(color.Substring(3, 2), 16),
        Convert.ToByte(color.Substring(5, 2), 16),
        Convert.ToByte(color.Substring(7, 2), 16)));
}

public sealed class AnimatedTabSelectionChangedEventArgs(int previousIndex, int selectedIndex) : EventArgs
{
    public int PreviousIndex { get; } = previousIndex;
    public int SelectedIndex { get; } = selectedIndex;
}

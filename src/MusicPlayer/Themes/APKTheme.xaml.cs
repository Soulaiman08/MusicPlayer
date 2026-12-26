using System;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MusicPlayer.Themes;

public partial class APKTheme
{
    private sealed class DropDownScrollState
    {
        public DateTime LastUserScrollUtc = DateTime.MinValue;
        public double LastValidOffset;
        public bool Restoring;
        public bool Initialized;
    }

    private static readonly ConditionalWeakTable<ScrollViewer, DropDownScrollState> DropDownScrollStates = new();

    private static ComboBox? _openDropDownCombo;

    public static readonly DependencyProperty IntendedVerticalOffsetProperty =
        DependencyProperty.RegisterAttached("IntendedVerticalOffset", typeof(double), typeof(APKTheme), new PropertyMetadata(0.0));

    public static double GetIntendedVerticalOffset(DependencyObject target)
        => (double)target.GetValue(IntendedVerticalOffsetProperty);

    public static void SetIntendedVerticalOffset(DependencyObject target, double value)
        => target.SetValue(IntendedVerticalOffsetProperty, value);

    private static bool _comboHandlersRegistered;

    public APKTheme()
    {
        InitializeComponent();
        RegisterComboHandlersOnce();
    }

    private static void RegisterComboHandlersOnce()
    {
        if (_comboHandlersRegistered) return;
        _comboHandlersRegistered = true;
        try
        {
            EventManager.RegisterClassHandler(typeof(ComboBox), UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnComboBoxPreviewKeyDown), true);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnDropDownScrollViewerMouseWheel), true);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(ScrollViewer), ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler(OnDropDownScrollChanged), true);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(Popup), UIElement.MouseLeaveEvent, new MouseEventHandler(OnDropDownPopupMouseLeave), true);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(Slider), UIElement.PreviewMouseLeftButtonUpEvent, new MouseButtonEventHandler(OnSliderPreviewMouseLeftButtonUp), true);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(Thumb), Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnCenterSliderThumbDragDelta), false);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(Slider), UIElement.MouseLeftButtonDownEvent, new MouseButtonEventHandler(OnCenterSliderMouseLeftButtonDown), false);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(Thumb), Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnSliderThumbDragCompleted), true);
        }
        catch { }

        try
        {
            EventManager.RegisterClassHandler(typeof(ComboBoxItem), UIElement.MouseEnterEvent, new MouseEventHandler(OnComboBoxItemMouseEnterClass), true);
        }
        catch { }
        try
        {
            EventManager.RegisterClassHandler(typeof(ComboBoxItem), UIElement.MouseLeaveEvent, new MouseEventHandler(OnComboBoxItemMouseLeaveClass), true);
        }
        catch { }
    }

    public void OnComboBoxItemRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        try
        {
            // Hover-triggered bring-into-view inside the dropdown ScrollViewer jumps
            // it to the bottom and swallows wheel routing; only allow keyboard-driven
            // bring-into-view (when the item actually has keyboard focus within).
            if (sender is ComboBoxItem item && !item.IsKeyboardFocusWithin)
                e.Handled = true;
        }
        catch { }
    }

    public void OnComboBoxItemMouseEnter(object sender, MouseEventArgs e)
        => HandleItemMouseEnter(sender as ComboBoxItem);

    private static void OnComboBoxItemMouseEnterClass(object sender, MouseEventArgs e)
        => HandleItemMouseEnter(sender as ComboBoxItem);

    private static void HandleItemMouseEnter(ComboBoxItem? item)
    {
        try
        {
            if (item == null) return;
            var owner = ItemsControl.ItemsControlFromItemContainer(item);
            if (owner != null)
            {
                if (owner is ComboBox ownerCombo) _openDropDownCombo = ownerCombo;
                foreach (var obj in owner.Items)
                {
                    if (owner.ItemContainerGenerator.ContainerFromItem(obj) is ComboBoxItem sibling && !ReferenceEquals(sibling, item))
                        sibling.Tag = null;
                }
            }
            item.Tag = "Hover";
        }
        catch { }
    }

    private static void OnComboBoxItemMouseLeaveClass(object sender, MouseEventArgs e)
    {
        try
        {
            if (sender is ComboBoxItem item && Equals(item.Tag, "Hover"))
                item.Tag = null;
        }
        catch { }
    }

    public void OnComboBoxItemMouseLeave(object sender, MouseEventArgs e)
    {
        try
        {
            if (sender is ComboBoxItem item && Equals(item.Tag, "Hover"))
                item.Tag = null;
        }
        catch { }
    }

    public void OnComboBoxDropDownPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        try
        {
            if (sender is not ComboBox combo || !combo.IsDropDownOpen) return;
            _openDropDownCombo = combo;
            ClearAllHoverTags(combo);
            var viewer = FindDropDownScrollViewer(combo);
            if (viewer == null) return;
            ScrollDropDown(viewer, e.Delta);
            e.Handled = true;
        }
        catch { }
    }

    private static void OnSliderPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        => LatchSliderToCenter(sender as Slider);

    private static void OnSliderThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is Thumb thumb && thumb.TemplatedParent is Slider slider)
            LatchSliderToCenter(slider);
    }

    private static void LatchSliderToCenter(Slider? slider)
    {
        try
        {
            if (slider == null || slider.Minimum >= 0 || Math.Abs(slider.Minimum + slider.Maximum) > 1e-9) return;
            double center = (slider.Minimum + slider.Maximum) / 2.0;
            double threshold = (slider.Maximum - slider.Minimum) * 0.035;
            if (Math.Abs(slider.Value - center) <= threshold)
            {
                slider.Value = center;
                slider.GetBindingExpression(RangeBase.ValueProperty)?.UpdateSource();
            }
        }
        catch { }
    }

    private static void OnCenterSliderThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        try
        {
            if (sender is not Thumb thumb || thumb.TemplatedParent is not Slider slider) return;
            if (TryMapPointerToCenteredValue(slider) is double mapped)
            {
                slider.Value = mapped;
                e.Handled = true;
            }
        }
        catch { }
    }

    private static void OnCenterSliderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        try
        {
            if (sender is Slider slider && TryMapPointerToCenteredValue(slider) is double mapped)
                slider.Value = mapped;
        }
        catch { }
    }

    private static double? TryMapPointerToCenteredValue(Slider? slider)
    {
        try
        {
            if (slider == null || slider.Minimum >= 0 || Math.Abs(slider.Minimum + slider.Maximum) > 1e-9) return null;
            var track = slider.FindName("PART_Track") as FrameworkElement ?? FindVisualByName(slider, "PART_Track");
            if (track == null) return null;
            bool vertical = slider.Orientation == Orientation.Vertical;
            double size = vertical ? track.ActualHeight : track.ActualWidth;
            if (size <= 0) return null;
            var pos = Mouse.GetPosition(track);
            double rawRatio = vertical ? 1.0 - (pos.Y / size) : pos.X / size;
            double ratio = Math.Clamp(rawRatio, 0.0, 1.0);
            const double deadzone = 0.045;
            double mapped;
            if (Math.Abs(ratio - 0.5) <= deadzone) mapped = 0.5;
            else if (ratio < 0.5) mapped = 0.5 * (ratio / (0.5 - deadzone));
            else mapped = 0.5 + 0.5 * ((ratio - (0.5 + deadzone)) / (0.5 - deadzone));
            return slider.Minimum + mapped * (slider.Maximum - slider.Minimum);
        }
        catch { return null; }
    }

    private static void OnDropDownScrollViewerMouseWheel(object sender, MouseWheelEventArgs e)
    {
        try
        {
            if (sender is not ScrollViewer viewer || viewer.Name != "DropDownScrollViewer") return;
            ScrollDropDown(viewer, e.Delta);
            e.Handled = true;
        }
        catch { }
    }

    private static void ScrollDropDown(ScrollViewer viewer, int delta)
    {
        if (_openDropDownCombo != null) ClearAllHoverTags(_openDropDownCombo);
        var state = DropDownScrollStates.GetOrCreateValue(viewer);
        state.LastUserScrollUtc = DateTime.UtcNow;
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - delta * 0.4);
        state.LastValidOffset = viewer.VerticalOffset;
        SetIntendedVerticalOffset(viewer, viewer.VerticalOffset);
    }

    private static void OnComboBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        try
        {
            if (sender is not ComboBox combo || !combo.IsDropDownOpen) return;
            if (e.Key is not (Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)) return;
            var viewer = FindDropDownScrollViewer(combo);
            if (viewer != null)
                DropDownScrollStates.GetOrCreateValue(viewer).LastUserScrollUtc = DateTime.UtcNow;
        }
        catch { }
    }

    private static void OnDropDownScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        try
        {
            if (sender is not ScrollViewer viewer || viewer.Name != "DropDownScrollViewer") return;
            var state = DropDownScrollStates.GetOrCreateValue(viewer);
            if (state.Restoring || e.VerticalChange == 0) return;
            if (!state.Initialized)
            {
                // First scroll of this dropdown instance (e.g. open-to-selected
                // positioning): accept it as the intended offset.
                state.Initialized = true;
                state.LastValidOffset = viewer.VerticalOffset;
                SetIntendedVerticalOffset(viewer, viewer.VerticalOffset);
                return;
            }
            bool userDriven = (DateTime.UtcNow - state.LastUserScrollUtc).TotalMilliseconds < 400;
            if (userDriven)
            {
                state.LastValidOffset = viewer.VerticalOffset;
                SetIntendedVerticalOffset(viewer, viewer.VerticalOffset);
            }
            else
            {
                double intended = GetIntendedVerticalOffset(viewer);
                if (Math.Abs(viewer.VerticalOffset - intended) > 0.5)
                {
                    state.Restoring = true;
                    viewer.ScrollToVerticalOffset(intended);
                    state.Restoring = false;
                }
            }
        }
        catch { }
    }

    private static void OnDropDownPopupMouseLeave(object sender, MouseEventArgs e)
    {
        try
        {
            if (_openDropDownCombo != null)
                ClearAllHoverTags(_openDropDownCombo);
        }
        catch { }
    }

    private static void ClearAllHoverTags(ComboBox combo)
    {
        try
        {
            foreach (var obj in combo.Items)
            {
                if (combo.ItemContainerGenerator.ContainerFromItem(obj) is ComboBoxItem item)
                    item.Tag = null;
            }
        }
        catch { }
    }

    private static ScrollViewer? FindDropDownScrollViewer(ComboBox combo)
    {
        try
        {
            combo.ApplyTemplate();
            if (combo.FindName("PART_Popup") is Popup popup && popup.Child is DependencyObject child)
            {
                var viewer = FindVisualByName(child, "DropDownScrollViewer") as ScrollViewer;
                if (viewer != null) return viewer;
            }
            return FindVisualByName(combo, "DropDownScrollViewer") as ScrollViewer;
        }
        catch
        {
            return null;
        }
    }

    private static FrameworkElement? FindVisualByName(DependencyObject root, string name)
    {
        if (root is FrameworkElement fe && fe.Name == name) return fe;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var match = FindVisualByName(VisualTreeHelper.GetChild(root, i), name);
            if (match != null) return match;
        }
        return null;
    }
}

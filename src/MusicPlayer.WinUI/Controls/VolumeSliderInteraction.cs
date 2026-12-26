using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MusicPlayer.WinUI.Controls;

/// <summary>Gives volume sliders immediate track clicks and consistent wheel steps.</summary>
internal static class VolumeSliderInteraction
{
    public static void Attach(Slider slider)
    {
        slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(PointerPressed), true);
        slider.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(PointerWheelChanged), true);
    }

    private static void PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Slider slider) return;
        if (IsPointerOverThumb(slider, e.OriginalSource as DependencyObject)) return;
        double width = slider.ActualWidth;
        if (width > 0)
        {
            double ratio = Math.Clamp(e.GetCurrentPoint(slider).Position.X / width, 0, 1);
            slider.Value = slider.Minimum + ratio * (slider.Maximum - slider.Minimum);
        }
        slider.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private static void PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Slider slider) return;
        int delta = e.GetCurrentPoint(slider).Properties.MouseWheelDelta;
        if (delta != 0)
        {
            double notches = Math.Max(1, Math.Round(Math.Abs(delta) / 120d));
            slider.Value = Math.Clamp(slider.Value + Math.Sign(delta) * notches * 5,
                slider.Minimum, slider.Maximum);
        }
        e.Handled = true;
    }

    private static bool IsPointerOverThumb(Slider slider, DependencyObject? source)
    {
        while (source is not null && source != slider)
        {
            if (source is FrameworkElement element && element.Name == "HorizontalThumb") return true;
            source = VisualTreeHelper.GetParent(source);
        }
        return false;
    }
}

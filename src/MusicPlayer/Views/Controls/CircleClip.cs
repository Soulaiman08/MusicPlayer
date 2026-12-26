using System;
using System.Windows;
using System.Windows.Media;

namespace MusicPlayer.Views.Controls;

// Bulletproof circular clip for artist avatars. A binding/converter clip can
// evaluate to null (invalid width during rebuilds/virtualization), leaving
// the square image unclipped. This attached behavior instead maintains an
// EllipseGeometry from the element's ACTUAL size on both Loaded and
// SizeChanged, reusing one mutable geometry per element. It never clears a
// valid clip when size momentarily reads 0 (collapsed/rebuild), so cards
// stay circular across folder remove/re-add, recycling, and resize.
public static class CircleClip
{
    public static readonly DependencyProperty IsEnabledProperty =
        DependencyProperty.RegisterAttached(
            "IsEnabled",
            typeof(bool),
            typeof(CircleClip),
            new PropertyMetadata(false, OnIsEnabledChanged));

    public static void SetIsEnabled(DependencyObject target, bool value)
        => target.SetValue(IsEnabledProperty, value);

    public static bool GetIsEnabled(DependencyObject target)
        => (bool)target.GetValue(IsEnabledProperty);

    private static void OnIsEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;

        if (e.NewValue is true)
        {
            element.Loaded += OnLoaded;
            element.SizeChanged += OnSizeChanged;
            UpdateClip(element);
        }
        else
        {
            element.Loaded -= OnLoaded;
            element.SizeChanged -= OnSizeChanged;
            if (element.Clip is EllipseGeometry)
                element.Clip = null;
        }
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            UpdateClip(element);
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (sender is FrameworkElement element)
            UpdateClip(element);
    }

    private static void UpdateClip(FrameworkElement element)
    {
        double width = element.ActualWidth;
        double height = element.ActualHeight;
        if (width <= 0 || height <= 0) return; // keep last valid clip

        if (element.Clip is not EllipseGeometry ellipse)
        {
            ellipse = new EllipseGeometry();
            element.Clip = ellipse;
        }

        var center = new Point(width / 2.0, height / 2.0);
        if (ellipse.Center != center
            || Math.Abs(ellipse.RadiusX - width / 2.0) > 0.01
            || Math.Abs(ellipse.RadiusY - height / 2.0) > 0.01)
        {
            ellipse.Center = center;
            ellipse.RadiusX = width / 2.0;
            ellipse.RadiusY = height / 2.0;
        }
    }
}

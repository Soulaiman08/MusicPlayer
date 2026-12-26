using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace MusicPlayer.WinUI.Controls;

public static class AddActionPillButtonBehavior
{
    public static void Attach(Button button)
    {
        ArgumentNullException.ThrowIfNull(button);

        UIElement? fillGlow = null;
        UIElement? borderGlow = null;

        // Vector XAML scale on the button root (EnableDependentAnimation):
        // pill, icon and label scale directly as vectors instead of
        // stretching a rasterized composition snapshot. Leave snaps to 1.0.
        var scaleTransform = new ScaleTransform { ScaleX = 1, ScaleY = 1 };
        button.RenderTransform = scaleTransform;
        button.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        var scaleEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var scaleDuration = new Duration(TimeSpan.FromMilliseconds(200));
        var scaleAnimX = new DoubleAnimation { Duration = scaleDuration, EasingFunction = scaleEase, EnableDependentAnimation = true };
        var scaleAnimY = new DoubleAnimation { Duration = scaleDuration, EasingFunction = scaleEase, EnableDependentAnimation = true };
        var scaleStoryboard = new Storyboard();
        scaleStoryboard.Children.Add(scaleAnimX);
        scaleStoryboard.Children.Add(scaleAnimY);
        Storyboard.SetTarget(scaleAnimX, scaleTransform);
        Storyboard.SetTargetProperty(scaleAnimX, "ScaleX");
        Storyboard.SetTarget(scaleAnimY, scaleTransform);
        Storyboard.SetTargetProperty(scaleAnimY, "ScaleY");
        float lastScaleTarget = 1f;
        scaleStoryboard.Completed += (_, _) =>
        {
            if (Math.Abs(lastScaleTarget - 1f) >= 0.001f) return;
            scaleTransform.ScaleX = 1;
            scaleTransform.ScaleY = 1;
            scaleStoryboard.Stop();
        };

        void AnimatePillScale(float scale)
        {
            var visual = ElementCompositionPreview.GetElementVisual(button);
            visual.StopAnimation("Scale");
            visual.Scale = Vector3.One;
            scaleStoryboard.Stop();
            scaleTransform.ScaleX = lastScaleTarget;
            scaleTransform.ScaleY = lastScaleTarget;
            scaleAnimX.From = lastScaleTarget;
            scaleAnimX.To = scale;
            scaleAnimY.From = lastScaleTarget;
            scaleAnimY.To = scale;
            lastScaleTarget = scale;
            scaleStoryboard.Begin();
        }

        void AnimateGlow(UIElement? element, float opacity)
        {
            if (element is null) return;
            var glowVisual = ElementCompositionPreview.GetElementVisual(element);
            var animation = glowVisual.Compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = TimeSpan.FromMilliseconds(120);
            animation.InsertKeyFrame(1, opacity,
                glowVisual.Compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f)));
            glowVisual.StartAnimation("Opacity", animation);
        }

        void SetHovered(bool hovered)
        {
            AnimateGlow(fillGlow, hovered ? 0.10f : 0f);
            AnimateGlow(borderGlow, hovered ? 0.246f : 0f);
        }

        button.Loaded += (_, _) =>
        {
            button.ApplyTemplate();
            fillGlow = FindNamedDescendant(button, "AddActionPillFillGlow");
            borderGlow = FindNamedDescendant(button, "AddActionPillBorderGlow");
        };
        button.PointerEntered += (_, _) =>
        {
            AnimatePillScale(1.03f);
            SetHovered(true);
        };
        button.PointerExited += (_, _) =>
        {
            AnimatePillScale(1f);
            SetHovered(false);
        };
        button.PointerPressed += (_, _) => AnimatePillScale(0.985f);
        button.PointerReleased += (_, _) => AnimatePillScale(button.IsPointerOver ? 1.03f : 1f);
        button.PointerCaptureLost += (_, _) => AnimatePillScale(button.IsPointerOver ? 1.03f : 1f);
    }

    private static UIElement? FindNamedDescendant(DependencyObject root, string name)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is FrameworkElement element && element.Name == name)
                return element;

            var descendant = FindNamedDescendant(child, name);
            if (descendant is not null)
                return descendant;
        }

        return null;
    }
}

using System.Numerics;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using MusicPlayer.WinUI.Appearance;
using Windows.UI;

namespace MusicPlayer.WinUI.Controls;

/// <summary>GPU backdrop blur and theme tint for the expanded navigation surface.</summary>
internal sealed class SideNavFrostedGlass : IDisposable
{
    private const string BlurAmountProperty = "SidebarBlur.BlurAmount";
    private readonly FrameworkElement _element;
    private readonly ContainerVisual _container;
    private readonly SpriteVisual _blurVisual;
    private readonly SpriteVisual _tintVisual;
    private readonly CompositionEffectBrush _effectBrush;
    private readonly CompositionColorBrush _tintBrush;
    private readonly CompositionRoundedRectangleGeometry _roundedGeometry;
    private readonly CompositionGeometricClip _roundedClip;
    private CompositionPropertySet? _boundProps;
    private ExpressionAnimation? _sizeExpr;
    private ExpressionAnimation? _radiusExpr;
    private ThemeService? _themeService;
    private bool _disposed;

    public SideNavFrostedGlass(FrameworkElement element)
    {
        _element = element;
        var compositor = ElementCompositionPreview.GetElementVisual(element).Compositor;
        var blur = new GaussianBlurEffect
        {
            Name = "SidebarBlur",
            Source = new CompositionEffectSourceParameter("Backdrop"),
            BlurAmount = 14,
            BorderMode = EffectBorderMode.Hard
        };
        var factory = compositor.CreateEffectFactory(blur, new[] { BlurAmountProperty });
        _effectBrush = factory.CreateBrush();
        _effectBrush.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());
        _tintBrush = compositor.CreateColorBrush(ColorHelper.FromArgb(0x32, 22, 27, 36));
        _container = compositor.CreateContainerVisual();
        _blurVisual = compositor.CreateSpriteVisual();
        _blurVisual.Brush = _effectBrush;
        _tintVisual = compositor.CreateSpriteVisual();
        _tintVisual.Brush = _tintBrush;
        _container.Children.InsertAtBottom(_blurVisual);
        _container.Children.InsertAtTop(_tintVisual);
        _roundedGeometry = compositor.CreateRoundedRectangleGeometry();
        _roundedClip = compositor.CreateGeometricClip(_roundedGeometry);
        _container.Clip = _roundedClip;
        ElementCompositionPreview.SetElementChildVisual(_element, _container);
    }

    public void SetThemeService(ThemeService? service)
    {
        if (ReferenceEquals(_themeService, service)) return;
        if (_themeService is not null) _themeService.Changed -= ThemeService_Changed;
        _themeService = service;
        if (_themeService is not null)
        {
            _themeService.Changed += ThemeService_Changed;
            ApplyTheme();
        }
    }

    public void UpdateSize(double width, double height)
    {
        if (_disposed) return;
        float actualWidth = (float)Math.Max(0, width);
        float actualHeight = (float)Math.Max(0, height);
        var size = new Vector2(actualWidth, actualHeight);
        _container.Size = size;
        _blurVisual.Size = size;
        _tintVisual.Size = size;
        _roundedGeometry.Size = size;
        float expansion = Math.Clamp((actualWidth - 52f) / (216f - 52f), 0f, 1f);
        float radius = Math.Min(26f - 4f * expansion, Math.Min(actualWidth, actualHeight) / 2f);
        _roundedGeometry.CornerRadius = new Vector2(Math.Max(0, radius));
    }

    public void BindSizeProperties(CompositionPropertySet props)
    {
        if (_disposed) return;
        _boundProps = props;
        var compositor = _container.Compositor;

        _sizeExpr?.Dispose();
        _sizeExpr = compositor.CreateExpressionAnimation("Vector2(props.Width, props.Height)");
        _sizeExpr.SetReferenceParameter("props", props);

        _radiusExpr?.Dispose();
        _radiusExpr = compositor.CreateExpressionAnimation(
            "Vector2(Max(0.0f, Min(props.Radius, Min(props.Width, props.Height) * 0.5f)), Max(0.0f, Min(props.Radius, Min(props.Width, props.Height) * 0.5f)))");
        _radiusExpr.SetReferenceParameter("props", props);

        _container.StartAnimation("Size", _sizeExpr);
        _blurVisual.StartAnimation("Size", _sizeExpr);
        _tintVisual.StartAnimation("Size", _sizeExpr);
        _roundedGeometry.StartAnimation("Size", _sizeExpr);
        _roundedGeometry.StartAnimation("CornerRadius", _radiusExpr);
    }

    private void ThemeService_Changed(object? sender, EventArgs e)
    {
        if (_element.DispatcherQueue.HasThreadAccess) ApplyTheme();
        else _element.DispatcherQueue.TryEnqueue(ApplyTheme);
    }

    private void ApplyTheme()
    {
        if (_disposed || _themeService is null) return;
        var settings = _themeService.Settings;
        var palette = ThemePalette.All.FirstOrDefault(item => item.Name == settings.Theme) ?? ThemePalette.All[0];
        Color surface = ParseColor(palette.Toolbar);
        _tintBrush.Color = surface;
        _tintVisual.Opacity = (float)Math.Clamp(0.10 + settings.Dim / 255d * 0.18, 0.10, 0.28);
        float blur = (float)Math.Clamp(8 + settings.Blur * 0.28, 8, 22);
        _effectBrush.Properties.InsertScalar(BlurAmountProperty, blur);
    }

    private static Color ParseColor(string hex)
    {
        if (hex.Length == 7) hex = "#FF" + hex[1..];
        return ColorHelper.FromArgb(
            Convert.ToByte(hex.Substring(1, 2), 16),
            Convert.ToByte(hex.Substring(3, 2), 16),
            Convert.ToByte(hex.Substring(5, 2), 16),
            Convert.ToByte(hex.Substring(7, 2), 16));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_themeService is not null) _themeService.Changed -= ThemeService_Changed;
        if (_boundProps is not null)
        {
            _container.StopAnimation("Size");
            _blurVisual.StopAnimation("Size");
            _tintVisual.StopAnimation("Size");
            _roundedGeometry.StopAnimation("Size");
            _roundedGeometry.StopAnimation("CornerRadius");
            _boundProps = null;
        }
        _sizeExpr?.Dispose();
        _radiusExpr?.Dispose();
        ElementCompositionPreview.SetElementChildVisual(_element, null);
        _container.Dispose();
        _blurVisual.Dispose();
        _tintVisual.Dispose();
        _roundedClip.Dispose();
        _roundedGeometry.Dispose();
        _effectBrush.Dispose();
        _tintBrush.Dispose();
    }
}

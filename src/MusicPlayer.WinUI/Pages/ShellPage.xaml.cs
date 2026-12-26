using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MusicPlayer.WinUI.Pages;

public sealed partial class ShellPage : Page
{
    public HomePage Home => HomeSurface;
    public AppearancePage Appearance => AppearanceSurface;
    public ContentControl RouteHost => RouteContentHost;

    public ShellPage() => InitializeComponent();

    public void ShowHome()
    {
        HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch;
        VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch;
        Width = double.NaN;
        Margin = new Microsoft.UI.Xaml.Thickness(0);
        RouteContentHost.HorizontalAlignment = Microsoft.UI.Xaml.HorizontalAlignment.Stretch;
        RouteContentHost.VerticalAlignment = Microsoft.UI.Xaml.VerticalAlignment.Stretch;
        RouteContentHost.Width = double.NaN;
        RouteContentHost.Margin = new Microsoft.UI.Xaml.Thickness(0);
        HomeSurface.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        RouteContentHost.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        AppearanceSurface.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        HomeSurface.ResetLayout();
    }

    public void ShowRoute()
    {
        HomeSurface.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        RouteContentHost.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        AppearanceSurface.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
    }

    public void ShowAppearance()
    {
        HomeSurface.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        RouteContentHost.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        AppearanceSurface.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
    }
}

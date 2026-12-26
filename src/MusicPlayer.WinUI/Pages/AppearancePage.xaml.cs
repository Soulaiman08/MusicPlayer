using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Windows.Foundation;
using System.Numerics;
using MusicPlayer.WinUI.Appearance;
using MusicPlayer.WinUI.Navigation;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MusicPlayer.WinUI.Pages;

public sealed partial class AppearancePage : UserControl
{
    public Border Panel => AppearancePanel;
    public ItemsControl Wallpapers => WallpaperItems;
    public Border PreviewOverlay => PreviewTint;
    public Slider Blur => BlurSlider;
    public Slider Dim => DimSlider;
    public bool IsEditorVisible => ThemeEditorView.Visibility == Visibility.Visible;

    private readonly ObservableCollection<WallpaperCardView> _wallpaperCards = new();
    private CanvasBitmap? _previewBitmap;
    private double _wallpaperLuminance = 0.58;
    private GaussianBlurEffect? _previewBlurEffect;
    private double _previewBlurRadius;

    public event RoutedEventHandler? BackRequested;
    public event RoutedEventHandler? WallpaperRequested;
    public event RoutedEventHandler? ChoosePictureRequested;
    public event RangeBaseValueChangedEventHandler? BackdropSettingChanged;
    public event RoutedEventHandler? ResetRequested;
    public event RoutedEventHandler? CancelRequested;
    public event RoutedEventHandler? SaveRequested;
    public event RoutedEventHandler? EditRequested;
    public event EventHandler? PageLoaded;

    public AppearancePage()
    {
        InitializeComponent();
        // Apply the non-zero design default after XAML has established the
        // Slider range; this avoids RangeBase validating Value against its
        // default Maximum (1) during component loading.
        DimSlider.Value = 51;
        PreviewSeekSlider.Value = 35;
        PreviewVolumeSlider.Value = 80;
        PreviewFrame.SizeChanged += (_, _) => UpdatePreviewClip();
        SizeChanged += (_, _) => UpdateWallpaperTileSize();
        WallpaperItems.SizeChanged += (_, _) => UpdateWallpaperTileSize();
        Loaded += (_, _) =>
        {
            UpdateWallpaperTileSize();
            UpdateAdaptiveSliderContrast(DimSlider.Value / 255d, BlurSlider.Value, _wallpaperLuminance);
            PageLoaded?.Invoke(this, EventArgs.Empty);
        };
        Loaded += (_, _) => UpdatePreviewClip();
    }

    private void UpdatePreviewClip()
    {
        if (PreviewFrame.ActualWidth <= 0 || PreviewFrame.ActualHeight <= 0) return;
        PreviewFrame.Clip = new RectangleGeometry
        {
            Rect = new Windows.Foundation.Rect(0, 0, PreviewFrame.ActualWidth, PreviewFrame.ActualHeight)
        };
    }

    public void ShowGallery()
    {
        GalleryView.Visibility = Visibility.Visible;
        ThemeEditorView.Visibility = Visibility.Collapsed;
    }

    public void ShowEditor()
    {
        GalleryView.Visibility = Visibility.Collapsed;
        ThemeEditorView.Visibility = Visibility.Visible;
    }

    public void SetHomePreview(HomeNavigationData data)
    {
        PreviewSongsCount.Text = $"{data.Songs} tracks";
        PreviewFoldersCount.Text = $"{data.Folders} folders";
        PreviewFavoritesCount.Text = $"{data.Favorites} favorites";
        PreviewRecentPlayCount.Text = $"{data.RecentPlay} tracks";
        PreviewRecentAddCount.Text = $"{data.RecentAdd} tracks";
        PreviewMostPlayedCount.Text = $"{data.MostPlayed} tracks";
    }

    public void SetPreviewBitmap(CanvasBitmap bitmap, double wpfPreviewRadius)
    {
        _previewBitmap = bitmap;
        _previewBlurRadius = Math.Clamp(wpfPreviewRadius, 0d, 25d);
        UpdatePreviewBlurEffect();
        PreviewCanvas.Invalidate();
    }

    public void SetPreviewBlurRadius(double wpfPreviewRadius)
    {
        _previewBlurRadius = Math.Clamp(wpfPreviewRadius, 0d, 25d);
        UpdatePreviewBlurEffect();
        PreviewCanvas.Invalidate();
    }

    private void UpdatePreviewBlurEffect()
    {
        if (_previewBitmap is null || _previewBlurRadius <= 0)
        {
            _previewBlurEffect = null;
            return;
        }

        int boxHalfWidth = Math.Max(1, (int)Math.Round(_previewBlurRadius / 3d));
        // WPF blurs a 336x189 image then enlarges it to 672x378. Convert the
        // three-box standard deviation into the same displayed-pixel radius.
        float amount = (float)(2d * Math.Sqrt(boxHalfWidth * (boxHalfWidth + 1d)));
        _previewBlurEffect ??= new GaussianBlurEffect
        {
            BorderMode = EffectBorderMode.Hard,
            Optimization = EffectOptimization.Speed
        };
        _previewBlurEffect.Source = _previewBitmap;
        _previewBlurEffect.BlurAmount = amount;
    }

    private void PreviewCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var bitmap = _previewBitmap;
        if (bitmap is null || sender.ActualWidth <= 0 || sender.ActualHeight <= 0) return;
        double targetWidth = sender.ActualWidth, targetHeight = sender.ActualHeight;
        double targetAspect = targetWidth / targetHeight;
        double sourceAspect = bitmap.Size.Width / bitmap.Size.Height;
        Rect sourceRect = sourceAspect > targetAspect
            ? new Rect((bitmap.Size.Width - bitmap.Size.Height * targetAspect) / 2d, 0, bitmap.Size.Height * targetAspect, bitmap.Size.Height)
            : new Rect(0, (bitmap.Size.Height - bitmap.Size.Width / targetAspect) / 2d, bitmap.Size.Width, bitmap.Size.Width / targetAspect);
        var destinationRect = new Rect(0, 0, targetWidth, targetHeight);
        if (_previewBlurEffect is { BlurAmount: > 0 })
            args.DrawingSession.DrawImage(_previewBlurEffect, destinationRect, sourceRect);
        else
            args.DrawingSession.DrawImage(bitmap, destinationRect, sourceRect);
    }

    public void SetWallpaperItems(IEnumerable<WallpaperEntry> entries, string selectedId, int transitionDirection = 0)
    {
        var visibleEntries = entries.ToList();
        _wallpaperCards.Clear();
        foreach (var entry in visibleEntries)
            _wallpaperCards.Add(new WallpaperCardView(entry, IsSameWallpaper(entry, selectedId)));
        if (!ReferenceEquals(WallpaperItems.ItemsSource, _wallpaperCards))
            WallpaperItems.ItemsSource = _wallpaperCards;
        if (transitionDirection != 0 && WallpaperItems.IsLoaded && WallpaperItems.ActualWidth > 0)
            AnimateWallpaperGrid(transitionDirection);
    }

    private void AnimateWallpaperGrid(int direction)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(WallpaperItems, true);
        var visual = ElementCompositionPreview.GetElementVisual(WallpaperItems);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Opacity");
        visual.Properties.InsertVector3("Translation", new Vector3(direction * 36, 0, 0));
        visual.Opacity = 0.35f;

        var compositor = visual.Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));
        var translation = compositor.CreateVector3KeyFrameAnimation();
        translation.Duration = TimeSpan.FromMilliseconds(220);
        translation.InsertKeyFrame(0, new Vector3(direction * 36, 0, 0));
        translation.InsertKeyFrame(1, Vector3.Zero, easing);
        visual.StartAnimation("Translation", translation);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        opacity.Duration = TimeSpan.FromMilliseconds(220);
        opacity.InsertKeyFrame(0, 0.35f);
        opacity.InsertKeyFrame(1, 1f, easing);
        visual.StartAnimation("Opacity", opacity);
    }

    public void SetSelectedWallpaper(string selectedId)
    {
        foreach (var item in _wallpaperCards)
            item.IsSelected = IsSameWallpaper(item.Entry, selectedId);
    }

    private static bool IsSameWallpaper(WallpaperEntry entry, string? selectedId)
    {
        if (string.IsNullOrWhiteSpace(selectedId)) return false;
        if (string.Equals(entry.Id, selectedId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(entry.SourcePath, selectedId, StringComparison.OrdinalIgnoreCase)) return true;
        return string.Equals(Path.GetFileName(entry.SourcePath), Path.GetFileName(selectedId), StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateWallpaperTileSize()
    {
        double width = ActualWidth - WallpaperItems.Margin.Left - WallpaperItems.Margin.Right;
        if (!double.IsFinite(width) || width <= 0) return;
        if (Math.Abs(WallpaperItems.Width - width) > .5) WallpaperItems.Width = width;
        const double min = 200, gap = 12;
        int columns = Math.Clamp((int)Math.Floor((width + gap) / (min + gap)), 1, 5);
        double cellWidth = width / columns;
        double tileWidth = Math.Max(1, cellWidth - gap);
        var panel = FindWrapGrid(WallpaperItems);
        if (panel is null) return;
        panel.ItemWidth = cellWidth;
        panel.ItemHeight = tileWidth * 9 / 16 + gap;
    }

    private static WrapGrid? FindWrapGrid(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is WrapGrid panel) return panel;
            if (FindWrapGrid(child) is { } nested) return nested;
        }
        return null;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(sender, e);
    private void Wallpaper_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string id }) SetSelectedWallpaper(id);
        WallpaperRequested?.Invoke(sender, e);
    }
    private void EditWallpaper_Click(object sender, RoutedEventArgs e) => EditRequested?.Invoke(sender, e);
    private void EditorBack_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(sender, e);
    private void ChoosePicture_Click(object sender, RoutedEventArgs e) => ChoosePictureRequested?.Invoke(sender, e);
    private void BackdropSetting_Changed(object sender, RangeBaseValueChangedEventArgs e)
    {
        UpdateAdaptiveSliderContrast(DimSlider.Value / 255d, BlurSlider.Value, _wallpaperLuminance);
        BackdropSettingChanged?.Invoke(sender, e);
    }

    public void UpdateAdaptiveSliderContrast(double dimAlpha, double blur, double wallpaperLuminance = 0.58)
    {
        _wallpaperLuminance = wallpaperLuminance;
        AdaptiveSliderContrast.Apply(DimSlider, wallpaperLuminance, dimAlpha, blur);
        AdaptiveSliderContrast.Apply(BlurSlider, wallpaperLuminance, dimAlpha, blur);
    }
    private void Reset_Click(object sender, RoutedEventArgs e) => ResetRequested?.Invoke(sender, e);
    private void Cancel_Click(object sender, RoutedEventArgs e) => CancelRequested?.Invoke(sender, e);
    private void Save_Click(object sender, RoutedEventArgs e) => SaveRequested?.Invoke(sender, e);
}

public sealed class WallpaperCardView : INotifyPropertyChanged
{
    public WallpaperEntry Entry { get; }
    public string Id { get; }
    public string Name { get; }
    public Microsoft.UI.Xaml.Media.Imaging.BitmapImage? ThumbnailImage { get; }
    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedVisibility));
        }
    }
    public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public WallpaperCardView(WallpaperEntry entry, bool isSelected)
    {
        Entry = entry;
        Id = entry.Id;
        Name = entry.Name;
        ThumbnailImage = entry.ThumbnailImage;
        _isSelected = isSelected;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

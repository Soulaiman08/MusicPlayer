using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Media.Imaging;

namespace MusicPlayer.ImageLoading;

public static class ImageDecoder
{
    public const int ThumbnailPixelSize = 64;
    public const int SmallPixelSize = 320;
    // Card grids size cards up to (and past) the old 240px bucket; decoding
    // at 480 keeps artwork crisp across a FLIP scale-up without blockiness.
    public const int MediumPixelSize = 480;
    public const int LargePixelSize = 560;
    public const int FullPixelSize = 1024;

    public static int GetTargetPixelSize(ImageQuality quality) => quality switch
    {
        ImageQuality.Thumbnail => ThumbnailPixelSize,
        ImageQuality.Small => SmallPixelSize,
        ImageQuality.Medium => MediumPixelSize,
        ImageQuality.Large => LargePixelSize,
        ImageQuality.Full => FullPixelSize,
        _ => MediumPixelSize
    };

    public static BitmapSource? Decode(byte[]? data, ImageQuality quality, string? sourceKey = null, int decodePixelWidth = 0)
    {
        if (data == null || data.Length == 0) return null;
        try
        {
            using var ms = new MemoryStream(data);
            return Decode(ms, quality, sourceKey, decodePixelWidth);
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource? Decode(Stream? stream, ImageQuality quality, string? sourceKey = null, int decodePixelWidth = 0)
    {
        if (stream == null) return null;
        try
        {
            int size = decodePixelWidth > 0 ? decodePixelWidth : GetTargetPixelSize(quality);
            return DecodeSized(stream, size, 0, sourceKey);
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource? DecodeFromFile(string? filePath, ImageQuality quality, string? sourceKey = null, int decodePixelWidth = 0)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return null;
        try
        {
            // Cache readers cooperate with atomic replacement/deletion by other readers.
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            return Decode(fs, quality, sourceKey, decodePixelWidth);
        }
        catch
        {
            return null;
        }
    }

    public static BitmapSource? DecodeSized(Stream stream, int pixelWidth, int pixelHeight, string? sourceKey = null)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.StreamSource = stream;
            // Width-only decode, always: setting DecodePixelHeight as well
            // (e.g. a square 240x240 request) makes WPF squish non-square
            // artwork into the requested rectangle, so a 16:9 cover becomes
            // a distorted 1:1 bitmap before display Stretch ever applies.
            // With only the width set the decoded bitmap keeps its natural
            // aspect ratio and display-side Stretch="UniformToFill" crops
            // it cleanly inside the 1:1 card. pixelHeight is accepted for
            // call compatibility but intentionally ignored.
            if (pixelWidth > 0) bitmap.DecodePixelWidth = pixelWidth;
            bitmap.EndInit();
            bitmap.Freeze();
            long elapsedTicks = Stopwatch.GetTimestamp() - started;
            ImageDecodeMetrics.RecordDecode(
                $"{pixelWidth}x0",
                sourceKey,
                elapsedTicks);
            MusicPlayer.Diagnostics.ScrollDiagHarness.RecordDecode(elapsedTicks * 1000.0 / Stopwatch.Frequency);
            return bitmap;
        }
        catch
        {
            ImageDecodeMetrics.RecordDecode(
                $"{pixelWidth}x0",
                sourceKey,
                Stopwatch.GetTimestamp() - started);
            return null;
        }
    }

    public static BitmapSource? DecodePreservingAspect(Stream stream, int maxDimension, string? sourceKey = null)
    {
        long started = Stopwatch.GetTimestamp();
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bitmap.StreamSource = stream;
            if (maxDimension > 0) bitmap.DecodePixelWidth = maxDimension;
            bitmap.EndInit();
            bitmap.Freeze();
            ImageDecodeMetrics.RecordDecode(
                $"max{maxDimension}",
                sourceKey,
                Stopwatch.GetTimestamp() - started);
            return bitmap;
        }
        catch
        {
            ImageDecodeMetrics.RecordDecode(
                $"max{maxDimension}",
                sourceKey,
                Stopwatch.GetTimestamp() - started);
            return null;
        }
    }

    public static byte[]? EncodeToBytes(BitmapSource? bitmap, bool isPng = false, int jpegQuality = 85)
    {
        if (bitmap == null) return null;
        try
        {
            using var ms = new MemoryStream();
            BitmapEncoder encoder = isPng
                ? new PngBitmapEncoder()
                : new JpegBitmapEncoder { QualityLevel = Math.Clamp(jpegQuality, 10, 100) };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }
}


using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using UniversalVideoDownloader.Core.Models;

namespace UniversalVideoDownloader.App.Services;

/// <summary>
/// Fast, thread-safe WPF bitmap and clipboard helpers for screenshots and overlays.
/// </summary>
public static class CaptureBitmapHelper
{
    public static BitmapSource ToFrozenBitmapSource(CaptureImageBuffer buffer)
    {
        var bmp = BitmapSource.Create(
            buffer.Width,
            buffer.Height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            buffer.BgraPixels,
            buffer.Stride);
        bmp.Freeze();
        return bmp;
    }

    public static BitmapSource? BytesToFrozenBitmapSource(byte[] encodedBytes)
    {
        if (encodedBytes is null || encodedBytes.Length == 0)
            return null;

        try
        {
            using var ms = new MemoryStream(encodedBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public static bool CopyImageToClipboard(byte[] encodedImageBytes, string? optionalSavedFilePath = null)
    {
        var bmp = BytesToFrozenBitmapSource(encodedImageBytes);
        if (bmp is null)
            return false;

        return CopyBitmapToClipboard(bmp, optionalSavedFilePath);
    }

    public static bool CopyBitmapToClipboard(BitmapSource bitmap, string? optionalSavedFilePath = null)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                var data = new DataObject();
                data.SetImage(bitmap);
                if (!string.IsNullOrWhiteSpace(optionalSavedFilePath) && File.Exists(optionalSavedFilePath))
                {
                    var dropList = new StringCollection { Path.GetFullPath(optionalSavedFilePath) };
                    data.SetFileDropList(dropList);
                }

                Clipboard.SetDataObject(data, copy: true);
                return true;
            }
            catch
            {
                Thread.Sleep(35);
            }
        }

        return false;
    }

    public static CaptureImageBuffer ToCaptureImageBuffer(BitmapSource bitmap, string backendUsed = "BitmapSource")
    {
        var bgra = bitmap.Format == PixelFormats.Bgra32
            ? bitmap
            : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);

        var width = Math.Max(1, bgra.PixelWidth);
        var height = Math.Max(1, bgra.PixelHeight);
        var stride = width * 4;
        var pixels = new byte[stride * height];
        bgra.CopyPixels(pixels, stride, 0);

        return new CaptureImageBuffer
        {
            Width = width,
            Height = height,
            Stride = stride,
            BgraPixels = pixels,
            ScreenRegion = new CaptureRegion(0, 0, width, height),
            BackendUsed = backendUsed
        };
    }

    public static Color SampleBufferPixel(CaptureImageBuffer buffer, int x, int y)
    {
        if (buffer.Width <= 0 || buffer.Height <= 0 || buffer.BgraPixels.Length < buffer.Stride * buffer.Height)
            return Colors.Black;

        var cx = Math.Clamp(x, 0, buffer.Width - 1);
        var cy = Math.Clamp(y, 0, buffer.Height - 1);
        var off = cy * buffer.Stride + cx * 4;
        return Color.FromRgb(buffer.BgraPixels[off + 2], buffer.BgraPixels[off + 1], buffer.BgraPixels[off]);
    }
}

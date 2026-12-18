using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Didyma.Ssms.Assistant;

/// <summary>
/// Pictures pasted or dropped on the Assistant: PNG or JPEG, at most 1,600 pixels on the long side.
/// <see cref="Take"/> reads the clipboard or the drop on the UI thread; <see cref="Encode"/> decodes,
/// shrinks and encodes off it.
/// </summary>
internal static class ImageInput
{
    private const int MaxSide = 1600;
    private static readonly string[] Extensions = { ".png", ".jpg", ".jpeg" };

    /// <summary>Whether <paramref name="data"/> holds a picture or a PNG/JPEG file; false when another program holds the data.</summary>
    public static bool Has(IDataObject data)
    {
        try
        {
            return data.GetDataPresent("PNG") || data.GetDataPresent(DataFormats.Bitmap) || Files(data).Any();
        }
        catch (COMException)
        {
            return false;
        }
    }

    /// <summary>
    /// What <paramref name="data"/> holds, in a form <see cref="Encode"/> can work on from any thread: image files'
    /// paths, PNG bytes (as Snipping Tool and browsers put them), or a frozen bitmap. UI thread (the clipboard is STA).
    /// </summary>
    public static List<object> Take(IDataObject data)
    {
        try
        {
            var files = Files(data).ToList<object>();
            if (files.Count > 0) return files;
            if (data.GetData("PNG") is MemoryStream png) return new List<object> { png.ToArray() };
            if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
            {
                // A copy of the pixels: the clipboard's bitmap wraps a handle that is not safe to read from another thread.
                var copy = new WriteableBitmap(bitmap);
                copy.Freeze();
                return new List<object> { copy };
            }
        }
        catch (COMException ex)
        {
            Log.Info("A picture could not be taken: " + ex.Message); // another program holds the data
        }

        return new List<object>();
    }

    /// <summary>
    /// A path, PNG bytes or bitmap from <see cref="Take"/> as PNG or JPEG bytes within the size limit; null when it is no
    /// readable picture. Always encoded afresh, so no metadata (EXIF, GPS position, camera) goes along.
    /// </summary>
    public static (byte[] Data, string Mime)? Encode(object source)
    {
        try
        {
            var bytes = source as byte[] ?? (source is string path ? File.ReadAllBytes(path) : null);
            var bitmap = source as BitmapSource ?? Decode(bytes!);
            var jpeg = bytes is not null && bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8;
            var mime = jpeg ? "image/jpeg" : "image/png";
            var longSide = Math.Max(bitmap.PixelWidth, bitmap.PixelHeight);
            if (longSide > MaxSide)
            {
                var scale = (double)MaxSide / longSide;
                bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }

            BitmapEncoder encoder = mime == "image/jpeg" ? new JpegBitmapEncoder { QualityLevel = 90 } : new PngBitmapEncoder();
            // No metadata: the one-argument Create would copy a decoded frame's own.
            // shortcut: EXIF orientation goes with it, so a phone photo may arrive turned; apply it first if photos matter.
            encoder.Frames.Add(BitmapFrame.Create(bitmap, null, null, null));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return (stream.ToArray(), mime);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or FileFormatException or UnauthorizedAccessException or ArgumentException or InvalidOperationException
                                       or COMException or OverflowException)
        {
            Log.Info("A picture could not be read: " + ex.Message);
            return null;
        }
    }

    /// <summary>A small, frozen copy of an encoded picture for a thumbnail; null when it does not decode.</summary>
    public static BitmapSource? Thumbnail(byte[] data, int height)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelHeight = height;
            image.StreamSource = new MemoryStream(data);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static IEnumerable<string> Files(IDataObject data) =>
        (data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null)?
        .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) ?? Enumerable.Empty<string>();

    private static BitmapSource Decode(byte[] bytes)
    {
        var frame = BitmapDecoder.Create(new MemoryStream(bytes), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        frame.Freeze();
        return frame;
    }
}

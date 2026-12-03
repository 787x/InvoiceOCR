using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace Invoice.App;

internal sealed class PreviewReader(IPdfPageRenderer renderer)
{
    public (BitmapSource Image, int Count) Read(string path, int index, CancellationToken token, int maxEdge = 1600, int? reviewRotation = null)
    {
        byte[] bytes = Batch.ReadSnapshot(path, token);
        string extension = Path.GetExtension(path);
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var page = renderer.Render(bytes, index, maxEdge, token);
            BitmapSource image = BitmapSource.Create(page.Width, page.Height, 96, 96, PixelFormats.Bgr32, null, page.Bgra, page.Width * 4);
            if (reviewRotation is int extra && extra % 360 != 0) image = new TransformedBitmap(image, new RotateTransform(extra));
            image.Freeze();
            return (image, page.PageCount);
        }
        if (reviewRotation is int rotation)
        {
            var prepared = new OcrImageReader(renderer, rotation).ReadPage(bytes, false, maxEdge, index, token);
            using var normalized = new MemoryStream(prepared.Png);
            var frame = BitmapFrame.Create(normalized, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            frame.Freeze();
            return (frame, prepared.PageCount);
        }
        using var input = new MemoryStream(bytes);
        if (extension.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            using var png = new MemoryStream();
            var settings = new ProcessImageSettings { Width = 1600, Height = 1600, ResizeMode = CropScaleMode.Max };
            settings.TrySetEncoderFormat(ImageMimeTypes.Png);
            MagicImageProcessor.ProcessImage(input, png, settings);
            png.Position = 0;
            return (Frame(png), 1);
        }
        if (extension.Equals(".tiff", StringComparison.OrdinalIgnoreCase) || extension.Equals(".tif", StringComparison.OrdinalIgnoreCase))
        {
            var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
            int count = decoder.Frames.Count;
            BitmapSource frame = decoder.Frames[Math.Clamp(index, 0, count - 1)];
            double scale = 1600d / Math.Max(frame.PixelWidth, frame.PixelHeight);
            if (scale < 1) frame = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            var copy = BitmapSource.Create(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Bgra32, null,
                Pixels(frame), frame.PixelWidth * 4);
            copy.Freeze();
            return (copy, count);
        }
        return (Frame(input), 1);
    }

    private static BitmapImage Frame(Stream input)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 1600;
        image.StreamSource = input;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static byte[] Pixels(BitmapSource frame)
    {
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int stride = frame.PixelWidth * 4;
        var pixels = new byte[checked(stride * frame.PixelHeight)];
        converted.CopyPixels(pixels, stride, 0);
        return pixels;
    }
}

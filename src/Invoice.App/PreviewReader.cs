using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace Invoice.App;

// Count describes the pages that can be navigated, including a lone fallback image for an animation.
internal sealed record PreviewBitmap(BitmapSource Image, int Count, int? OriginalEdge = null, bool IsPartial = false)
{
    public int Edge => Math.Max(Image.PixelWidth, Image.PixelHeight);
}

internal delegate PreviewBitmap RenderPreview(int maxEdge, CancellationToken token);

internal sealed class PreviewReader(IPdfPageRenderer renderer)
{
    internal static int PageRotation(InvoiceRow row, int index) =>
        row.Locations?.FirstOrDefault(location => location.Page == index + 1)?.Rotation ??
        row.Automatic?.OcrRotation ??
        row.Automatic?.Local?.Pages?.FirstOrDefault(page => page.Page == index + 1)?.Result.Local?.Image?.ExtraRotation ??
        row.Automatic?.Local?.Image?.ExtraRotation ?? 0;

    public RenderPreview ForPage(InvoiceRow row, int index) =>
        ForPage(row.CurrentPath, index, PageRotation(row, index));

    public RenderPreview ForPage(string path, int index, int? rotation)
    {
        // Keep a single snapshot for the displayed page and its resolution upgrades.
        byte[]? snapshot = null;
        return (edge, token) => Decode(snapshot ??= Batch.ReadSnapshot(path, token),
            Path.GetExtension(path), index, token, edge, rotation);
    }

    public PreviewBitmap Read(string path, int index, CancellationToken token, int maxEdge = 1600, int? reviewRotation = null) =>
        ForPage(path, index, reviewRotation)(maxEdge, token);

    private PreviewBitmap Decode(byte[] bytes, string extension, int index, CancellationToken token, int maxEdge, int? rotation)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEdge);
        token.ThrowIfCancellationRequested();
        BitmapSource image;
        int count;
        int? originalEdge = null;
        bool isPartial = false;
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            var page = renderer.Render(bytes, index, maxEdge, token);
            token.ThrowIfCancellationRequested();
            count = page.PageCount;
            image = BitmapSource.Create(page.Width, page.Height, 96, 96, PixelFormats.Bgr32, null, page.Bgra, page.Width * 4);
        }
        else
        {
            isPartial = OcrImageReader.IsAnimated(bytes);
            bool webp = extension.Equals(".webp", StringComparison.OrdinalIgnoreCase);
            bool tiff = extension.Equals(".tif", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
            if (rotation.HasValue || webp || tiff)
            {
                using var input = new OcrImageReader.CancellableBuffer(bytes, token);
                var info = ImageFileInfo.Load(input);
                isPartial |= !tiff && info.Frames.Count > 1;
                count = isPartial ? 1 : info.Frames.Count;
                if (rotation.HasValue && (uint)index >= (uint)count)
                    throw new InvalidDataException("无法读取指定图像帧。");
                int frameIndex = Math.Clamp(index, 0, count - 1);
                var frame = info.Frames[frameIndex];
                originalEdge = Math.Max(frame.Width, frame.Height);
                var settings = new ProcessImageSettings
                {
                    Width = Math.Min(maxEdge, originalEdge.Value),
                    Height = Math.Min(maxEdge, originalEdge.Value),
                    ResizeMode = CropScaleMode.Max,
                    OrientationMode = rotation.HasValue || webp ? OrientationMode.Normalize : OrientationMode.Ignore,
                    DecoderOptions = tiff ? new TiffDecoderOptions(frameIndex..(frameIndex + 1)) :
                        webp && isPartial ? WebpDecoderOptions.Default with { FrameRange = 0..1 } : null
                };
                if (rotation.HasValue && !isPartial) settings.MatteColor = System.Drawing.Color.White;
                token.ThrowIfCancellationRequested();
                input.Position = 0;
                using var pipeline = MagicImageProcessor.BuildPipeline(input, settings);
                pipeline.AddTransform(new PhotoSauce.MagicScaler.Transforms.FormatConversionTransform(
                    PhotoSauce.MagicScaler.PixelFormats.Bgra32bpp));
                var pixels = pipeline.PixelSource;
                token.ThrowIfCancellationRequested();
                int stride = checked(pixels.Width * 4);
                var buffer = new byte[checked(stride * pixels.Height)];
                const int rowsPerCopy = 128;
                for (int y = 0; y < pixels.Height; y += rowsPerCopy)
                {
                    token.ThrowIfCancellationRequested();
                    int rows = Math.Min(rowsPerCopy, pixels.Height - y);
                    pixels.CopyPixels(new System.Drawing.Rectangle(0, y, pixels.Width, rows),
                        stride, buffer.AsSpan(y * stride, rows * stride));
                }
                image = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgra32, null, buffer, stride);
            }
            else
            {
                count = 1;
                using var input = new OcrImageReader.CancellableBuffer(bytes, token);
                var frames = BitmapDecoder.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.OnDemand).Frames;
                isPartial |= frames.Count > 1;
                var frame = frames[0];
                originalEdge = Math.Max(frame.PixelWidth, frame.PixelHeight);
                token.ThrowIfCancellationRequested();
                input.Position = 0;
                var bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                if (originalEdge > maxEdge)
                {
                    if (frame.PixelWidth >= frame.PixelHeight) bitmap.DecodePixelWidth = maxEdge;
                    else bitmap.DecodePixelHeight = maxEdge;
                }
                bitmap.StreamSource = input;
                bitmap.EndInit();
                image = bitmap;
            }
        }
        token.ThrowIfCancellationRequested();
        if (rotation is int extra && extra % 360 != 0) image = new TransformedBitmap(image, new RotateTransform(extra));
        image.Freeze();
        return new PreviewBitmap(image, count, originalEdge, isPartial);
    }
}

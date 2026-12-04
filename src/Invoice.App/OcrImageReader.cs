using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Invoice.Core;
using PhotoSauce.MagicScaler;

namespace Invoice.App;

internal sealed class OcrImageReader(IPdfPageRenderer pdf, int rotate) : IOcrImageReader
{
    public IOcrImageReader WithRotation(int degrees) => new OcrImageReader(pdf, degrees);

    public int PageCount(byte[] snapshot, bool isPdf, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (isPdf) return pdf.PageCount(snapshot, token);
        if (IsAnimated(snapshot)) throw new MultipleOcrPagesException();
        return ImageFileInfo.Load(snapshot).Frames.Count;
    }

    public OcrPage ReadRegion(byte[] snapshot, bool isPdf, int maxEdge, InvoiceLocation location, CancellationToken token)
    {
        var input = location.Rotation is int angle ? new OcrImageReader(pdf, angle) : this;
        var page = input.ReadPage(snapshot, isPdf, maxEdge, location.Page - 1, token);
        if (!location.HasRegion) return page;
        var image = ReadRegionBitmap(page, location);
        using var output = new CancellableBuffer(token);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(output);
        return page with { Png = output.ToArray(), Width = image.PixelWidth, Height = image.PixelHeight };
    }

    internal static BitmapSource ReadRegionBitmap(OcrPage page, InvoiceLocation location)
    {
        using var png = new MemoryStream(page.Png, writable: false);
        BitmapSource image = BitmapFrame.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        if (!location.HasRegion) return image;
        var box = location.Rotation is null ? location.Box! : location.RotateTo(page.ExtraRotation).Box!;
        int left = (int)Math.Floor(box[0] * image.PixelWidth), top = (int)Math.Floor(box[1] * image.PixelHeight);
        int right = (int)Math.Ceiling(box[2] * image.PixelWidth), bottom = (int)Math.Ceiling(box[3] * image.PixelHeight);
        return new CroppedBitmap(image, new Int32Rect(left, top, right - left, bottom - top));
    }

    public OcrPage Read(byte[] snapshot, bool isPdf, int maxEdge, CancellationToken token)
    {
        var page = ReadPage(snapshot, isPdf, maxEdge, 0, token);
        return page.PageCount == 1 ? page : throw new MultipleOcrPagesException();
    }

    public OcrPage ReadPage(byte[] snapshot, bool isPdf, int maxEdge, int index, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        BitmapSource image;
        int extraRotation = (rotate % 360 + 360) % 360;
        int width, height, orientation, pdfRotation = 0, pageCount;
        PageBounds? pdfBounds = null;
        if (isPdf)
        {
            var page = pdf.Render(snapshot, index, maxEdge, token);
            pageCount = page.PageCount;
            pdfBounds = page.Bounds;
            pdfRotation = page.Rotation;
            width = page.Width;
            height = page.Height;
            orientation = 1;
            image = BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, page.Bgra, width * 4);
        }
        else
        {
            var info = ImageFileInfo.Load(snapshot);
            if (IsAnimated(snapshot)) throw new MultipleOcrPagesException();
            pageCount = info.Frames.Count;
            if ((uint)index >= (uint)pageCount) throw new InvalidDataException("无法读取指定图像帧。");
            var frame = info.Frames[index];
            (width, height, orientation) = (frame.Width, frame.Height, (int)frame.ExifOrientation);
            if (orientation >= 5) (width, height) = (height, width);
            if (width < 1 || height < 1)
                throw new InvalidDataException("图片尺寸超出处理范围。");
            using var scaled = new CancellableBuffer(token);
            var settings = new ProcessImageSettings
            {
                Width = Math.Min(maxEdge, frame.Width), Height = Math.Min(maxEdge, frame.Height), ResizeMode = CropScaleMode.Max,
                OrientationMode = OrientationMode.Normalize, MatteColor = System.Drawing.Color.White,
                DecoderOptions = pageCount > 1 ? new TiffDecoderOptions(index..(index + 1)) : null
            };
            settings.TrySetEncoderFormat(ImageMimeTypes.Png);
            using var input = new CancellableBuffer(snapshot, token);
            MagicImageProcessor.ProcessImage(input, scaled, settings);
            token.ThrowIfCancellationRequested();
            if (extraRotation == 0)
            {
                byte[] png = scaled.ToArray();
                int outputWidth = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4));
                int outputHeight = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4));
                return new(png, outputWidth, outputHeight, width, height, orientation, Page: index + 1, PageCount: pageCount);
            }
            scaled.Position = 0;
            image = BitmapDecoder.Create(scaled, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad).Frames[0];
        }
        token.ThrowIfCancellationRequested();
        if (extraRotation != 0) image = new TransformedBitmap(image, new RotateTransform(extraRotation));
        using var output = new CancellableBuffer(token);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(output);
        return new(output.ToArray(), image.PixelWidth, image.PixelHeight, width, height, orientation, Page: index + 1, ExtraRotation: extraRotation,
            PdfBounds: pdfBounds, PdfRotation: pdfRotation, PageCount: pageCount);
    }

    internal sealed class CancellableBuffer : MemoryStream
    {
        private readonly CancellationToken token;
        public CancellableBuffer(CancellationToken token) => this.token = token;
        public CancellableBuffer(byte[] bytes, CancellationToken token) : base(bytes, writable: false) => this.token = token;
        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            return base.Read(buffer, offset, count);
        }
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            return base.Read(buffer);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            base.Write(buffer);
        }
    }

    internal static bool IsAnimated(ReadOnlySpan<byte> data)
    {
        // The PNG decoder can expose an APNG as a single frame. Fail closed on its animation chunk.
        if (data.Length >= 8 && data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            int offset = 8;
            while (offset <= data.Length - 12)
            {
                if (data.Slice(offset + 4, 4).SequenceEqual("acTL"u8)) return true;
                uint length = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
                if (length > data.Length - offset - 12) throw new InvalidDataException("PNG 数据块长度无效。");
                offset += (int)length + 12;
            }
        }
        // VP8X bit 1 indicates the presence of animation, even when only one frame is decoded.
        return data.Length >= 21 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 8).SequenceEqual("WEBPVP8X"u8) &&
            (data[20] & 2) != 0;
    }
}

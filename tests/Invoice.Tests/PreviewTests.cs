using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Invoice.App;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace Invoice.Tests;

public sealed class PreviewTests
{
    [Theory]
    [InlineData(1000, 600)]
    [InlineData(600, 1000)]
    public void WheelKeepsThePagePointUnderTheMouseAndPanReachesBothEdges(int width, int height)
    {
        var view = new PreviewGeometry();
        view.SetPage(new Size(width, height));
        Assert.True(view.Bounds.IsEmpty);
        view.Resize(new Size(600, 400));
        var fitted = view.Bounds;
        var anchor = new Point(310, 225);
        var position = RelativePoint(fitted, anchor);
        view.Scroll(anchor, 60);
        Assert.Equal(Math.Sqrt(1.15), view.Zoom, 12);
        view.Scroll(anchor, -60);
        CloseTo(fitted.Location, view.Bounds.Location);

        view.Scroll(anchor, 1200);
        CloseTo(position, RelativePoint(view.Bounds, anchor));
        view.Pan(new Vector(10000, 10000));
        Assert.Equal(new Point(), view.Bounds.Location);
        view.Pan(new Vector(-10000, -10000));
        CloseTo(new Point(600, 400), view.Bounds.BottomRight);
        view.Scroll(anchor, int.MaxValue);
        Assert.Equal(10, view.Zoom);
        view.Scroll(anchor, int.MinValue);
        Assert.Equal(.5, view.Zoom);
        CloseTo(new Point(.5, .5), RelativePoint(view.Bounds, new Point(300, 200)));
        view.Fit();
        Assert.Equal(1, view.Zoom);
        Assert.Equal(fitted, view.Bounds);
    }

    [Fact]
    public void ResizeRecomputesFitAndPreservesTheViewedPointWhenZoomed()
    {
        var view = new PreviewGeometry();
        view.SetPage(new Size(300, 900));
        view.Resize(new Size(600, 300));
        Assert.Equal(new Rect(250, 0, 100, 300), view.Bounds);
        view.Resize(new Size(420, 600));
        Assert.Equal(new Rect(110, 0, 200, 600), view.Bounds);
        view.Scroll(new Point(215, 310), 1200);
        view.Pan(new Vector(-20, 45));
        Point viewed = RelativePoint(view.Bounds, new Point(210, 300));
        double zoom = view.Zoom;
        view.Resize(new Size(500, 700));
        CloseTo(viewed, RelativePoint(view.Bounds, new Point(250, 350)));
        Assert.Equal(zoom, view.Zoom);
        view.Fit();
        CloseTo(new Point(.5, .5), RelativePoint(view.Bounds, new Point(250, 350)));
    }

    [Fact]
    public async Task ACancelledPageCannotPublishItsResultWhileANewerPageIsLoading()
    {
        await OnSta(async () =>
        {
            var oldStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var oldFinish = new ManualResetEventSlim();
            using var newFinish = new ManualResetEventSlim();
            var preview = new InvoicePreviewControl();
            var stale = Bitmap(100, 50);
            var current = Bitmap(50, 100);
            var old = preview.OpenPage((_, _) =>
            {
                oldStarted.SetResult();
                Assert.True(oldFinish.Wait(TimeSpan.FromSeconds(5)));
                return new(stale, 2);
            }, 0);
            await oldStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var newer = preview.OpenPage((_, _) =>
            {
                newStarted.SetResult();
                Assert.True(newFinish.Wait(TimeSpan.FromSeconds(5)));
                return new(current, 2);
            }, 1);
            oldFinish.Set();
            await newStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(await old);
            Assert.Null(preview.Source);
            newFinish.Set();
            Assert.Equal(2, await newer);
            Assert.Same(current, preview.Source);
            Assert.Equal("2 / 2", preview.PageLabel);
            Assert.Equal(1, preview.Zoom);
            preview.ClearPage();
            Assert.Null(preview.Source);
            Assert.Equal("", preview.PageLabel);
        });
    }

    [Fact]
    public void ReaderRespectsRequestedEdgeAndPreservesSourceFramesAndRotation()
    {
        using var folder = new TestFolder();
        CodecManager.Configure(codecs => codecs.UseLibwebp());
        var reader = new PreviewReader(new Pdfium());
        var landscape = Bitmap(3000, 1200);
        var portrait = Bitmap(1200, 3000);
        string png = folder.Write("portrait.png", Encode(new PngBitmapEncoder(), portrait));
        string jpeg = folder.Write("landscape.jpg", Encode(new JpegBitmapEncoder(), landscape));
        string tiff = folder.Write("frames.tiff", Encode(new TiffBitmapEncoder(), landscape, portrait));
        using var webp = new MemoryStream();
        var settings = new ProcessImageSettings();
        Assert.True(settings.TrySetEncoderFormat(ImageMimeTypes.Webp));
        MagicImageProcessor.ProcessImage(Encode(new PngBitmapEncoder(), landscape), webp, settings);
        string webpPath = folder.Write("photo.webp", webp.ToArray());

        AssertReading(png, 0, null, 1, (640, 1600), (1200, 3000));
        AssertReading(jpeg, 0, null, 1, (1600, 640), (3000, 1200));
        AssertReading(webpPath, 0, null, 1, (1600, 640), (3000, 1200));
        AssertReading(tiff, 1, null, 2, (640, 1600), (1200, 3000));
        AssertReading(tiff, 1, 90, 2, (1600, 640), (3000, 1200));
        string small = folder.Write("small.png", Encode(new PngBitmapEncoder(), Bitmap(100, 90)));
        Assert.Equal(100, reader.Read(small, 0, default).Edge);
        var metadata = new BitmapMetadata("jpg");
        metadata.SetQuery("/app1/ifd/{ushort=274}", (ushort)6);
        string exif = folder.Write("oriented.jpg", Encode(new JpegBitmapEncoder(),
            BitmapFrame.Create(Bitmap(100, 90), null, metadata, null)));
        var raw = reader.Read(exif, 0, default).Image;
        var oriented = reader.Read(exif, 0, default, reviewRotation: 0).Image;
        Assert.Equal((100, 90), (raw.PixelWidth, raw.PixelHeight));
        Assert.Equal((90, 100), (oriented.PixelWidth, oriented.PixelHeight));

        string pdf = folder.Write("rotated.pdf", PdfFixture.Invoice(rotation: 90, pages: 2));
        var first = reader.Read(pdf, 1, default, 1600);
        var second = reader.Read(pdf, 1, default, 3200, reviewRotation: 90);
        Assert.Equal((2, 1600), (first.Count, first.Edge));
        Assert.Equal((2, 3200), (second.Count, second.Edge));
        Assert.True(first.Image.PixelHeight > first.Image.PixelWidth);
        Assert.True(second.Image.PixelWidth > second.Image.PixelHeight);

        void AssertReading(string path, int index, int? rotation, int count, (int, int) low, (int, int) high)
        {
            var initial = reader.Read(path, index, default, 1600, rotation);
            var upgrade = reader.Read(path, index, default, 3200, rotation);
            Assert.Equal(count, initial.Count);
            Assert.Equal(count, upgrade.Count);
            Assert.Equal(low, (initial.Image.PixelWidth, initial.Image.PixelHeight));
            Assert.Equal(high, (upgrade.Image.PixelWidth, upgrade.Image.PixelHeight));
            Assert.Equal(3000, upgrade.OriginalEdge);
        }
    }

    private static Point RelativePoint(Rect bounds, Point point) =>
        new((point.X - bounds.X) / bounds.Width, (point.Y - bounds.Y) / bounds.Height);

    private static void CloseTo(Point expected, Point actual)
    {
        Assert.Equal(expected.X, actual.X, 9);
        Assert.Equal(expected.Y, actual.Y, 9);
    }

    private static BitmapSource Bitmap(int width, int height)
    {
        var source = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null,
            new byte[width * height * 4], width * 4);
        source.Freeze();
        return source;
    }

    private static byte[] Encode(BitmapEncoder encoder, params BitmapSource[] images)
    {
        foreach (var image in images) encoder.Frames.Add(image as BitmapFrame ?? BitmapFrame.Create(image));
        using var output = new MemoryStream();
        encoder.Save(output);
        return output.ToArray();
    }

    private static Task OnSta(Func<Task> action)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await action(); completed.SetResult(); }
                catch (Exception ex) { completed.SetException(ex); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }
}

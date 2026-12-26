using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Invoice.App;
using Invoice.Core;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;
using PixelFormats = System.Windows.Media.PixelFormats;

namespace Invoice.Tests;

[Collection("WPF preview")]
public sealed class PreviewTests
{
    // Two 16 x 12 lossless frames, red followed by blue, generated with Pillow.
    internal const string AnimatedPng = "iVBORw0KGgoAAAANSUhEUgAAABAAAAAMCAIAAADkharWAAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAAQAAAADAAAAAAAAAAAAAEACgAAYtH5jgAAABpJREFUeJxjfMYlwkAKYCJJNcOoBuLAcAhWAHH0ARwe+CtQAAAAGmZjVEwAAAABAAAAEAAAAAwAAAAAAAAAAAABAAoAAPmiE1oAAAAeZmRBVAAAAAJ4nGPkEvnAQApgIkk1w6gG4sBwCFYAhyABJpGFao8AAAAASUVORK5CYII=";
    internal const string AnimatedWebp = "UklGRogAAABXRUJQVlA4WAoAAAACAAAADwAACwAAQU5JTQYAAAAAAAAAAABBTk1GKgAAAAAAAAAAAA8AAAsAAGQAAAJWUDhMEQAAAC8PwAIAB1CFmpei/4GI6H8AAEFOTUYqAAAAAAAAAAAADwAACwAAZAAAAFZQOEwRAAAALw/AAgAHUIoqFL7/gYjofwAA";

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
        view.Scroll(anchor, 1200);
        Assert.True(view.Zoom > 10);
        view.Scroll(anchor, -3600);
        Assert.True(view.Zoom is > 0 and < .5);
        double zoom = view.Zoom;
        view.Scroll(anchor, int.MaxValue);
        view.Scroll(anchor, int.MinValue);
        Assert.Equal(zoom, view.Zoom);
        CloseTo(new Point(.5, .5), RelativePoint(view.Bounds, new Point(300, 200)));
        view.Fit();
        Assert.Equal(1, view.Zoom);
        Assert.Equal(fitted, view.Bounds);
    }

    [Fact]
    public Task FailedPageKeepsNavigationAndClearsThePreviousImage() =>
        WithLoadedPreview(async (preview, _) =>
        {
            using var folder = new TestFolder();
            string path = folder.Write("pages.pdf", PdfFixture.Invoice(pages: 3));
            var row = new InvoiceRow(1, 1, path, path, null, null, null, ValidationState.Pending, "",
                MoveState.None, ExportState.None, "");
            var reader = new PreviewReader(new Pdfium());
            Assert.NotNull(await preview.OpenInvoicePage(reader, row, 0));
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Null(await preview.OpenInvoicePage(reader, row, 1));
            Assert.Null(preview.Source);
            Assert.True(preview.HasPreviousPage && preview.HasNextPage);
            Assert.Equal("2 / 3", preview.PageLabel);
            Assert.NotNull(await preview.OpenInvoicePage(reader, row, 2));
            Assert.Equal("3 / 3", preview.PageLabel);
            Assert.False(preview.HasNextPage);
            Assert.Null(await preview.OpenInvoicePage(reader, row with { CurrentPath = path + ".missing" }, 0));
            Assert.False(preview.HasMultiplePages);
        });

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
            Assert.Equal(2, (await newer)?.Count);
            Assert.Same(current, preview.Source);
            Assert.Equal("2 / 2", preview.PageLabel);
            Assert.Equal(1, preview.Zoom);
            preview.ClearPage();
            Assert.Null(preview.Source);
            Assert.Equal("", preview.PageLabel);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AStaleUpgradeCannotPublishAfterSelectionOrDetachment(bool unload) =>
        WithLoadedPreview(async (preview, root) =>
        {
            var initial = new PreviewBitmap(Bitmap(256, 128), 3);
            var upgrade = new PreviewBitmap(Bitmap(512, 256), 3);
            var original = new ControlledUpgrade(initial);
            Assert.Same(initial, await preview.OpenPage(original.Render, 0));
            preview.ScrollAt(new Point(210, 120), 1200);
            var oldToken = await original.Started;

            var latest = new ControlledUpgrade(initial with { Image = Bitmap(256, 128) });
            var selectionDelay = TimeSpan.FromMilliseconds(75);
            int skipped = 0;
            var transient = preview.OpenPage((_, _) =>
            {
                Interlocked.Increment(ref skipped);
                return initial;
            }, 1, selectionDelay);
            var selected = preview.OpenPage(latest.Render, 2, selectionDelay);
            Assert.True(oldToken.IsCancellationRequested);
            Assert.Null(await transient);
            Assert.Null(preview.Source);
            Assert.Equal("正在载入预览…", preview.Status);
            original.Complete(upgrade); // This renderer deliberately ignores cancellation.
            Assert.Same(latest.Initial, await selected);
            Assert.Equal(0, skipped);
            Assert.Same(latest.Initial.Image, preview.Source);
            Assert.Equal("3 / 3", preview.PageLabel);
            Assert.Empty(preview.Status);
            Assert.Equal(1, preview.Zoom);

            preview.ScrollAt(new Point(210, 120), 1200);
            var latestToken = await latest.Started;
            var bounds = preview.ImageBounds;
            var zoom = preview.Zoom;
            if (unload)
            {
                root.Children.Remove(preview);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.False(preview.IsLoaded);
            }
            else preview.ClearPage("选择文件以查看预览");
            Assert.True(latestToken.IsCancellationRequested);
            latest.Complete(upgrade);
            await WaitForRenderSlot();

            Assert.Same(unload ? latest.Initial.Image : null, preview.Source);
            Assert.Equal(unload ? "3 / 3" : "", preview.PageLabel);
            Assert.Equal(unload ? "" : "选择文件以查看预览", preview.Status);
            Assert.Equal(unload ? zoom : 1, preview.Zoom);
            Assert.Equal(unload ? bounds : Rect.Empty, preview.ImageBounds);
        });

    [Fact]
    public Task PendingSelectionLeavesTheRenderSlotFree() => OnSta(async () =>
    {
        var preview = new InvoicePreviewControl();
        var initial = new PreviewBitmap(Bitmap(24, 24), 1);
        int reads = 0;
        var pending = preview.OpenPage((_, _) =>
        {
            Interlocked.Increment(ref reads);
            return initial;
        }, 0, TimeSpan.FromSeconds(30));
        await WaitForRenderSlot();
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, reads);
        Assert.Same(initial, await preview.OpenPage((_, _) => initial, 0));
        Assert.Null(await pending);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task WheelBurstCoalescesAndUpgradeKeepsTheViewUsable(bool fails) =>
        WithLoadedPreview(async (preview, _) =>
        {
            var initial = new PreviewBitmap(Bitmap(256, 128), 3);
            var upgrade = new PreviewBitmap(Bitmap(2048, 1024), 3);
            var renderer = new ControlledUpgrade(initial);
            await preview.OpenPage(renderer.Render, 1);
            var anchor = new Point(210, 120);
            for (int i = 0; i < 10; i++) preview.ScrollAt(anchor, 120);
            Assert.Equal(0, renderer.Upgrades);
            await renderer.Started;

            preview.PanBy(new Vector(-20, -18));
            var bounds = preview.ImageBounds;
            var zoom = preview.Zoom;
            if (fails) renderer.Fail();
            else renderer.Complete(upgrade);
            await WaitForRenderSlot();
            Assert.Same(fails ? initial.Image : upgrade.Image, preview.Source);
            Assert.Equal("2 / 3", preview.PageLabel);
            Assert.Empty(preview.Status);
            Assert.Equal(zoom, preview.Zoom);
            Assert.Equal(bounds, preview.ImageBounds);
            Assert.Equal(1, renderer.Upgrades);

            preview.ScrollAt(anchor, -120);
            Assert.True(preview.Zoom < zoom);
            var beforePan = preview.ImageBounds;
            preview.PanBy(new Vector(22, 16));
            Assert.NotEqual(beforePan.Location, preview.ImageBounds.Location);
            preview.Fit();
            Assert.Equal(1, preview.Zoom);
            await preview.OpenPage((_, _) => initial, 0);
            Assert.Equal("1 / 3", preview.PageLabel);
            Assert.Equal(1, renderer.Upgrades);
        });

    [Theory]
    [InlineData("animation.png", AnimatedPng)]
    [InlineData("animation.webp", AnimatedWebp)]
    public void FirstAnimationFrameCanBePreviewedButIsNotACompleteOriginal(string name, string base64)
    {
        using var folder = new TestFolder();
        CodecManager.Configure(codecs => codecs.UseLibwebp());
        var bytes = Convert.FromBase64String(base64);
        string path = folder.Write(name, bytes);
        var pdf = new Pdfium();
        var reader = new PreviewReader(pdf);
        foreach (int? rotation in new int?[] { null, 0 })
        {
            var result = reader.Read(path, 0, default, reviewRotation: rotation);
            Assert.Equal((1, true), (result.Count, result.IsPartial));
            Assert.Equal((16, 12), (result.Image.PixelWidth, result.Image.PixelHeight));
            byte[] pixel = new byte[4];
            var converted = new FormatConvertedBitmap(result.Image, PixelFormats.Bgra32, null, 0);
            converted.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
            Assert.Equal(new byte[] { 20, 10, 230, 255 }, pixel);
        }
        Assert.Throws<MultipleOcrPagesException>(() => new OcrImageReader(pdf, 0).ReadPage(bytes, false, 1600, 0, default));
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
            Assert.False(initial.IsPartial);
            Assert.False(upgrade.IsPartial);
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

    private static Task WithLoadedPreview(Func<InvoicePreviewControl, Grid, Task> test) => OnSta(async () =>
    {
        using var hwnd = new HwndSource(new HwndSourceParameters("Preview test")
        {
            Width = 480, Height = 360, WindowStyle = unchecked((int)0x80000000)
        });
        var preview = new InvoicePreviewControl();
        var root = new Grid { Children = { preview } };
        hwnd.RootVisual = root;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.True(preview.IsLoaded);
        Assert.True(preview.Viewport.ActualWidth > 0);
        try { await test(preview, root); }
        finally
        {
            preview.ClearPage();
            hwnd.RootVisual = null;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        }
    });

    // A later render completing guarantees the previous worker released the slot and its UI continuation ran.
    private static Task WaitForRenderSlot() =>
        new InvoicePreviewControl().OpenPage((_, _) => new PreviewBitmap(Bitmap(12, 12), 1), 0);

    private sealed class ControlledUpgrade(PreviewBitmap initial)
    {
        private readonly TaskCompletionSource<CancellationToken> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<PreviewBitmap> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int renders;

        public PreviewBitmap Initial => initial;
        public int Upgrades => Volatile.Read(ref renders) - 1;
        public Task<CancellationToken> Started => started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public PreviewBitmap Render(int edge, CancellationToken token)
        {
            if (Interlocked.Increment(ref renders) == 1) return initial;
            started.TrySetResult(token);
            return result.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }

        public void Complete(PreviewBitmap bitmap) => result.SetResult(bitmap);
        public void Fail() => result.SetException(new IOException("高清解码失败"));
    }

    private static async Task OnSta(Func<Task> action)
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
        try { await completed.Task.WaitAsync(TimeSpan.FromSeconds(15)); }
        finally { Assert.True(thread.Join(TimeSpan.FromSeconds(5))); }
    }
}

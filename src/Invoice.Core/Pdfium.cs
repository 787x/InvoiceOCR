using System.Runtime.InteropServices;
using System.Text;

namespace Invoice.Core;

public record Glyph(string Text, double Left, double Bottom, double Right, double Top, bool Suspicious = false)
{
    public double CenterY => (Bottom + Top) / 2;
    internal double? Baseline { get; init; }
}
public readonly record struct PageBounds(double Left, double Bottom, double Right, double Top)
{
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public bool IsValid => double.IsFinite(Width) && double.IsFinite(Height) && Width > 0 && Height > 0;
}
public record PdfPage(double Width, double Height, int Rotation, IReadOnlyList<Glyph> Glyphs, PageBounds? VisibleBounds = null)
{
    internal IReadOnlyList<PageBounds>? GraphicBounds { get; init; }
}
public record PageImage(int Width, int Height, int PageCount, byte[] Bgra, PageBounds? Bounds = null, int Rotation = 0);
public interface IPdfPageRenderer
{
    PageImage Render(ReadOnlyMemory<byte> document, int pageIndex, int maxEdge = 1600);
    int PageCount(ReadOnlyMemory<byte> document, CancellationToken token) => Render(document, 0, 1, token).PageCount;
    PageImage Render(ReadOnlyMemory<byte> document, int pageIndex, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Render(document, pageIndex, maxEdge);
    }
}

public sealed class Pdfium : IPdfPageRenderer
{
    // PDFium's public C API requires serialized access across documents and instances.
    private static readonly object Gate = new();

    static Pdfium()
    {
        var dll = NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "pdfium.dll"));
        NativeLibrary.SetDllImportResolver(typeof(Pdfium).Assembly, (name, _, _) => name == "pdfium" ? dll : 0);
        Native.FPDF_InitLibrary();
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Gate) Native.FPDF_DestroyLibrary();
        };
    }

    public void CopyPages(ReadOnlyMemory<byte> document, IReadOnlyList<int> pages, Stream output, CancellationToken token, int rotation = 0,
        IReadOnlyDictionary<int, int>? pageRotations = null)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            using var source = new Document(document);
            using var target = new Resource(Native.FPDF_CreateNewDocument(), Native.FPDF_CloseDocument, "无法创建拆分 PDF。");
            var indices = pages.Select(page => page - 1).ToArray();
            if (indices.Any(index => index < 0 || index >= Native.FPDF_GetPageCount(source.Handle)) ||
                Native.FPDF_ImportPagesByIndex(target.Handle, source.Handle, indices, (uint)indices.Length, 0) == 0)
                throw new InvalidDataException("无法复制发票对应的 PDF 页面。");
            for (int index = 0; index < indices.Length; index++)
            {
                int degrees = pageRotations?.GetValueOrDefault(pages[index], rotation) ?? rotation;
                int turns = (degrees % 360 + 360) % 360 / 90;
                if (turns == 0) continue;
                token.ThrowIfCancellationRequested();
                using var page = new Resource(Native.FPDF_LoadPage(target.Handle, index),
                    Native.FPDF_ClosePage, "无法打开拆分 PDF 页面。");
                Native.FPDFPage_SetRotation(page.Handle, (Native.FPDFPage_GetRotation(page.Handle) + turns) % 4);
            }
            Exception? failure = null;
            Native.WriteBlock callback = (_, data, size) =>
            {
                try
                {
                    token.ThrowIfCancellationRequested();
                    unsafe { output.Write(new ReadOnlySpan<byte>((void*)data, checked((int)size))); }
                    return 1;
                }
                catch (Exception ex) { failure = ex; return 0; }
            };
            var writer = new Native.FileWriter { Version = 1, Write = Marshal.GetFunctionPointerForDelegate(callback) };
            int saved = Native.FPDF_SaveAsCopy(target.Handle, ref writer, 0);
            GC.KeepAlive(callback);
            if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            if (saved == 0) throw new IOException("无法保存拆分 PDF。");
        }
    }

    public int PageCount(ReadOnlyMemory<byte> document, CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            using var pdf = new Document(document);
            int count = Native.FPDF_GetPageCount(pdf.Handle);
            return count > 0 ? count : throw new InvalidDataException("PDF 中没有可读取的页面。");
        }
    }

    public (int Count, PdfPage FirstPage) Read(ReadOnlyMemory<byte> document, CancellationToken token)
    {
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            using var pdf = new Document(document);
            var count = Native.FPDF_GetPageCount(pdf.Handle);
            using var page = OpenPage(pdf, 0);
            using var text = new Resource(Native.FPDFText_LoadPage(page.Handle), Native.FPDFText_ClosePage, "无法打开 PDF 文本层。");
            var length = Native.FPDFText_CountChars(text.Handle);
            if (length is < 0 or > 100_000) throw new InvalidDataException("PDF 文本层大小异常。");
            var glyphs = new List<Glyph>(length);
            for (var i = 0; i < length; i++)
            {
                if (i % 256 == 0) token.ThrowIfCancellationRequested();
                var unicode = Native.FPDFText_GetUnicode(text.Handle, i);
                if (Native.FPDFText_IsGenerated(text.Handle, i) == 1) continue;
                var value = Rune.TryCreate((int)unicode, out var rune) ? rune.ToString() : "\uFFFD";
                if (string.IsNullOrWhiteSpace(value) || unicode == 0x200B) continue;
                var textObject = Native.FPDFText_GetTextObject(text.Handle, i);
                var renderMode = textObject == 0 ? -1 : Native.FPDFTextObj_GetTextRenderMode(textObject);
                bool transparentFill = Native.FPDFText_GetFillColor(text.Handle, i, out _, out _, out _, out var fillAlpha) == 1 && fillAlpha == 0;
                bool transparentStroke = Native.FPDFText_GetStrokeColor(text.Handle, i, out _, out _, out _, out var strokeAlpha) == 1 && strokeAlpha == 0;
                var suspicious = unicode is 0 or 0xFFFD || Native.FPDFText_HasUnicodeMapError(text.Handle, i) == 1 ||
                    renderMode is 3 or 7 || value.Any(char.IsControl) ||
                    (renderMode is 0 or 4 && transparentFill) || (renderMode is 1 or 5 && transparentStroke) ||
                    (renderMode is 2 or 6 && transparentFill && transparentStroke);
                if (Native.FPDFText_GetCharBox(text.Handle, i, out var left, out var right, out var bottom, out var top) != 0)
                    glyphs.Add(new Glyph(value, left, bottom, right, top, suspicious)
                    {
                        Baseline = Native.FPDFText_GetCharOrigin(text.Handle, i, out _, out var baseline) != 0 &&
                            double.IsFinite(baseline) ? baseline : null
                    });
                else if (suspicious)
                    glyphs.Add(new(value, 0, 0, 0, 0, true));
            }
            var rotation = Native.FPDFPage_GetRotation(page.Handle);
            // Character boxes are in unrotated page coordinates. PDFium applies /Rotate for rendering.
            var width = Native.FPDF_GetPageWidthF(page.Handle);
            var height = Native.FPDF_GetPageHeightF(page.Handle);
            // PDFium supplies the MediaBox/CropBox intersection in the same page space as character boxes.
            PageBounds? bounds = Native.FPDF_GetPageBoundingBox(page.Handle, out var box) != 0
                ? new(box.Left, box.Bottom, box.Right, box.Top) : null;
            var result = rotation % 2 == 0 ? new PdfPage(width, height, rotation, glyphs, bounds) :
                new PdfPage(height, width, rotation, glyphs, bounds);
            if (count == 1 && glyphs.Count > 0) result = result with { GraphicBounds = PageGraphics(page.Handle, token) };
            return (count, result);
        }
    }

    private static IReadOnlyList<PageBounds>? PageGraphics(nint page, CancellationToken token)
    {
        int count = Native.FPDFPage_CountObjects(page);
        if (count is < 0 or > 10_000) return null;
        var graphics = new List<PageBounds>();
        for (int i = 0; i < count; i++)
        {
            if (i % 256 == 0) token.ThrowIfCancellationRequested();
            var item = Native.FPDFPage_GetObject(page, i);
            if (item == 0) return null;
            int type = Native.FPDFPageObj_GetType(item);
            if (type == 1) continue; // FPDF_PAGEOBJ_TEXT is covered by the glyphs.
            // Simple rules and rectangles are common table borders. Complex paths can contain outlines.
            if (type == 2 && Native.FPDFPath_CountSegments(item) is >= 0 and <= 5) continue;
            if (Native.FPDFPageObj_GetBounds(item, out var left, out var bottom, out var right, out var top) == 0)
                return null;
            var bounds = new PageBounds(left, bottom, right, top);
            if (bounds.IsValid) graphics.Add(bounds);
        }
        return graphics;
    }

    public PageImage Render(ReadOnlyMemory<byte> document, int pageIndex, int maxEdge = 1600) =>
        Render(document, pageIndex, maxEdge, CancellationToken.None);

    public unsafe PageImage Render(ReadOnlyMemory<byte> document, int pageIndex, int maxEdge, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEdge, 1);
        token.ThrowIfCancellationRequested();
        lock (Gate)
        {
            token.ThrowIfCancellationRequested();
            using var pdf = new Document(document);
            int count = Native.FPDF_GetPageCount(pdf.Handle);
            using var page = OpenPage(pdf, Math.Clamp(pageIndex, 0, Math.Max(count - 1, 0)));
            double width = Native.FPDF_GetPageWidthF(page.Handle), height = Native.FPDF_GetPageHeightF(page.Handle);
            if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height <= 0)
                throw new InvalidDataException("PDF 页面尺寸无效。");
            var scale = maxEdge / Math.Max(width, height);
            int w = Math.Max(1, (int)Math.Round(scale * width));
            int h = Math.Max(1, (int)Math.Round(scale * height));
            if ((long)w * h > Array.MaxLength / 4)
                throw new InvalidDataException("PDF 页面栅格超出 32 位像素数组容量。");
            int stride = checked(w * 4);
            var pixels = new byte[stride * h];
            fixed (byte* buffer = pixels)
            {
                using var bitmap = new Resource(Native.FPDFBitmap_CreateEx(w, h, 3, (nint)buffer, stride),
                    Native.FPDFBitmap_Destroy, "无法创建 PDF 栅格。");
                Native.FPDFBitmap_FillRect(bitmap.Handle, 0, 0, w, h, 0xFFFFFFFF);
                RenderBitmap(bitmap.Handle, page.Handle, w, h, token);
            }
            PageBounds? bounds = Native.FPDF_GetPageBoundingBox(page.Handle, out var box) != 0
                ? new(box.Left, box.Bottom, box.Right, box.Top) : null;
            return new(w, h, count, pixels, bounds, Native.FPDFPage_GetRotation(page.Handle) * 90);
        }
    }

    private static void RenderBitmap(nint bitmap, nint page, int width, int height, CancellationToken token)
    {
        if (!token.CanBeCanceled)
        {
            Native.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, 1);
            return;
        }
        Native.PauseCallback callback = _ => token.IsCancellationRequested ? 1 : 0;
        var pause = new Native.Pause { Version = 1, NeedToPause = Marshal.GetFunctionPointerForDelegate(callback) };
        try
        {
            int result = Native.FPDF_RenderPageBitmap_Start(bitmap, page, 0, 0, width, height, 0, 1, ref pause);
            while (result == 1)
            {
                token.ThrowIfCancellationRequested();
                result = Native.FPDF_RenderPage_Continue(page, ref pause);
            }
            token.ThrowIfCancellationRequested();
            if (result != 2) throw new InvalidDataException("PDF 渲染未完成。");
        }
        finally
        {
            Native.FPDF_RenderPage_Close(page);
            GC.KeepAlive(callback);
        }
    }

    private static Resource OpenPage(Document pdf, int index) =>
        new(Native.FPDF_LoadPage(pdf.Handle, index), Native.FPDF_ClosePage, "无法打开 PDF 页面。");

    private sealed class Document : IDisposable
    {
        private readonly System.Buffers.MemoryHandle pin;
        public nint Handle { get; }
        public unsafe Document(ReadOnlyMemory<byte> data)
        {
            pin = data.Pin();
            Handle = Native.FPDF_LoadMemDocument64((nint)pin.Pointer, (nuint)data.Length, 0);
            if (Handle != 0) return;
            pin.Dispose();
            throw new InvalidDataException(Native.FPDF_GetLastError() switch
            {
                4 => "PDF 已加密，需要密码。", 5 => "PDF 安全设置不受支持。", _ => "PDF 损坏或无法打开。"
            });
        }
        public void Dispose()
        {
            Native.FPDF_CloseDocument(Handle);
            pin.Dispose();
        }
    }

    private sealed class Resource : IDisposable
    {
        private readonly Action<nint> release;
        public Resource(nint handle, Action<nint> release, string failure)
        {
            if (handle == 0) throw new InvalidDataException(failure);
            Handle = handle;
            this.release = release;
        }
        public nint Handle { get; }
        public void Dispose() => release(Handle);
    }

    private static class Native
    {
        private const string Dll = "pdfium";
        [DllImport(Dll)] internal static extern void FPDF_InitLibrary();
        [DllImport(Dll)] internal static extern void FPDF_DestroyLibrary();
        [DllImport(Dll)] internal static extern nint FPDF_LoadMemDocument64(nint data, nuint size, nint password);
        [DllImport(Dll)] internal static extern uint FPDF_GetLastError();
        [DllImport(Dll)] internal static extern void FPDF_CloseDocument(nint doc);
        [DllImport(Dll)] internal static extern nint FPDF_CreateNewDocument();
        [DllImport(Dll)] internal static extern int FPDF_ImportPagesByIndex(nint destination, nint source, int[] indices, uint length, int index);
        [DllImport(Dll)] internal static extern int FPDF_SaveAsCopy(nint document, ref FileWriter writer, uint flags);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int WriteBlock(nint self, nint data, uint size);
        [StructLayout(LayoutKind.Sequential)]
        internal struct FileWriter { public int Version; public nint Write; }
        [DllImport(Dll)] internal static extern int FPDF_GetPageCount(nint doc);
        [DllImport(Dll)] internal static extern nint FPDF_LoadPage(nint doc, int page);
        [DllImport(Dll)] internal static extern void FPDF_ClosePage(nint page);
        [DllImport(Dll)] internal static extern int FPDFPage_GetRotation(nint page);
        [DllImport(Dll)] internal static extern void FPDFPage_SetRotation(nint page, int turns);
        [DllImport(Dll)] internal static extern int FPDFPage_CountObjects(nint page);
        [DllImport(Dll)] internal static extern nint FPDFPage_GetObject(nint page, int index);
        [DllImport(Dll)] internal static extern int FPDFPageObj_GetType(nint item);
        [DllImport(Dll)] internal static extern int FPDFPath_CountSegments(nint path);
        [DllImport(Dll)] internal static extern int FPDFPageObj_GetBounds(nint item, out float left, out float bottom, out float right, out float top);
        [DllImport(Dll)] internal static extern float FPDF_GetPageWidthF(nint page);
        [DllImport(Dll)] internal static extern float FPDF_GetPageHeightF(nint page);
        [DllImport(Dll)] internal static extern int FPDF_GetPageBoundingBox(nint page, out NativeRect rect);
        [DllImport(Dll)] internal static extern nint FPDFText_LoadPage(nint page);
        [DllImport(Dll)] internal static extern void FPDFText_ClosePage(nint text);
        [DllImport(Dll)] internal static extern int FPDFText_CountChars(nint text);
        [DllImport(Dll)] internal static extern uint FPDFText_GetUnicode(nint text, int index);
        [DllImport(Dll)] internal static extern int FPDFText_IsGenerated(nint text, int index);
        [DllImport(Dll)] internal static extern int FPDFText_HasUnicodeMapError(nint text, int index);
        [DllImport(Dll)] internal static extern nint FPDFText_GetTextObject(nint text, int index);
        [DllImport(Dll)] internal static extern int FPDFTextObj_GetTextRenderMode(nint textObject);
        [DllImport(Dll)] internal static extern int FPDFText_GetFillColor(nint text, int index, out uint r, out uint g, out uint b, out uint a);
        [DllImport(Dll)] internal static extern int FPDFText_GetStrokeColor(nint text, int index, out uint r, out uint g, out uint b, out uint a);
        [DllImport(Dll)] internal static extern int FPDFText_GetCharBox(nint text, int index, out double left, out double right, out double bottom, out double top);
        [DllImport(Dll)] internal static extern int FPDFText_GetCharOrigin(nint text, int index, out double x, out double y);
        [DllImport(Dll)] internal static extern void FPDFBitmap_FillRect(nint bitmap, int x, int y, int width, int height, uint color);
        [DllImport(Dll)] internal static extern void FPDFBitmap_Destroy(nint bitmap);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int PauseCallback(nint pause);
        [StructLayout(LayoutKind.Sequential)]
        internal struct Pause { public int Version; public nint NeedToPause, User; }

        [DllImport(Dll)] internal static extern nint FPDFBitmap_CreateEx(int width, int height, int format, nint buffer, int stride);
        [DllImport(Dll)] internal static extern int FPDF_RenderPageBitmap_Start(nint bitmap, nint page, int x, int y,
            int width, int height, int rotate, int flags, ref Pause pause);
        [DllImport(Dll)] internal static extern int FPDF_RenderPage_Continue(nint page, ref Pause pause);
        [DllImport(Dll)] internal static extern void FPDF_RenderPage_Close(nint page);
        [DllImport(Dll)] internal static extern void FPDF_RenderPageBitmap(nint bitmap, nint page, int x, int y, int width, int height, int rotate, int flags);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public float Left, Top, Right, Bottom;
    }
}

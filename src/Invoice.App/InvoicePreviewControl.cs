using Invoice.Core;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Invoice.App;

public sealed class InvoicePreviewControl : UserControl, INotifyPropertyChanged
{
    private const int InitialEdge = 1600;
    private InvoiceRow? currentRow;
    private static readonly SemaphoreSlim RenderSlot = new(1);

    private readonly PreviewGeometry geometry = new();
    private readonly PageSurface surface;
    private readonly WrapPanel toolbar = new() { Margin = new Thickness(5, 4, 5, 0) };
    private readonly TextBlock status = new()
    {
        TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false
    };
    private readonly TextBlock percentage = new()
    {
        MinWidth = 62, Margin = new Thickness(5, 0, 0, 4), VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Button fit = new() { Content = "适合窗口", ToolTip = "滚轮缩放 · 左键拖动 · 双击复位" };
    private readonly DispatcherTimer upgradeTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private RenderPreview? renderer;
    private CancellationTokenSource? work;
    private PreviewBitmap? bitmap;
    private int requestedPage;
    private bool upgradeDue;
    private Point? dragPoint;
    private Window? window;

    public event PropertyChangedEventHandler? PropertyChanged;

    public UIElement? PageTools
    {
        get;
        set
        {
            if (field is not null) toolbar.Children.Remove(field);
            field = value;
            if (value is not null) toolbar.Children.Insert(0, value);
        }
    }

    public int PageIndex { get; private set; }
    private int PageCount { get; set; }
    public bool CanSavePage => HasMultiplePages && bitmap is not null;
    public bool HasMultiplePages => PageCount > 1;
    public bool HasPreviousPage => PageIndex > 0;
    public bool HasNextPage => PageIndex + 1 < PageCount;
    public string PageLabel => PageCount == 0 ? "" : $"{PageIndex + 1} / {PageCount}";
    internal BitmapSource? Source => bitmap?.Image;
    internal Rect ImageBounds => geometry.Bounds;
    internal double Zoom => geometry.Zoom;
    internal string Status => status.Text;
    internal FrameworkElement Viewport => surface;

    public InvoicePreviewControl()
    {
        surface = new PageSurface(this) { ClipToBounds = true };
        AutomationProperties.SetName(surface, "发票原件");
        RenderOptions.SetBitmapScalingMode(surface, BitmapScalingMode.HighQuality);
        var viewport = new Grid { ClipToBounds = true, Margin = new Thickness(5) };
        viewport.Children.Add(surface);
        viewport.Children.Add(status);
        toolbar.Children.Add(fit);
        toolbar.Children.Add(percentage);
        DockPanel.SetDock(toolbar, Dock.Top);
        Content = new DockPanel { Children = { toolbar, viewport } };

        fit.Click += (_, _) => Fit();
        surface.SizeChanged += (_, e) =>
        {
            geometry.Resize(e.NewSize);
            Redraw();
            ScheduleUpgrade();
        };
        surface.MouseWheel += (_, e) =>
        {
            if (geometry.Bounds.IsEmpty) return;
            ScrollAt(e.GetPosition(surface), e.Delta);
            e.Handled = true;
        };
        surface.MouseLeftButtonDown += StartDrag;
        surface.MouseLeftButtonUp += (_, e) =>
        {
            if (dragPoint is null) return;
            EndDrag();
            e.Handled = true;
        };
        surface.MouseMove += MoveDrag;
        surface.MouseLeave += (_, _) => UpdateCursor();
        surface.LostMouseCapture += (_, _) => EndDrag();
        upgradeTimer.Tick += (_, _) =>
        {
            upgradeTimer.Stop();
            TryUpgrade();
        };
        Loaded += async (_, _) =>
        {
            window = Window.GetWindow(this);
            if (window is not null) window.Deactivated += OnDeactivated;
            if (renderer is not null && bitmap is null && work is null) await LoadBitmap(InitialEdge, initial: true);
            else ScheduleUpgrade();
        };
        Unloaded += (_, _) =>
        {
            if (window is not null) window.Deactivated -= OnDeactivated;
            window = null;
            CancelWork();
        };
        ClearPage("选择文件以查看预览");
    }

    internal Task<PreviewBitmap?> OpenInvoicePage(PreviewReader reader, InvoiceRow row, int index, TimeSpan delay = default)
    {
        int count = ReferenceEquals(row, currentRow) && PageCount > 0 ? PageCount : row.SourcePageCount;
        return OpenPage(reader.ForPage(row, index), index, delay, row, count);
    }

    internal Task<PreviewBitmap?> OpenPage(RenderPreview render, int index, TimeSpan selectionDelay = default,
        InvoiceRow? row = null, int knownCount = 0)
    {
        ClearPage("正在载入预览…");
        currentRow = row;
        if (knownCount > 1 && index >= 0 && index < knownCount) SetPageNumbers(index, knownCount);
        renderer = render;
        requestedPage = index;
        return LoadBitmap(InitialEdge, initial: true, selectionDelay);
    }

    internal void ClearPage(string message = "")
    {
        CancelWork();
        currentRow = null;
        renderer = null;
        bitmap = null;
        surface.ToolTip = null;
        geometry.SetPage(new Size());
        status.Text = message;
        SetPageNumbers(0, 0);
        Redraw();
    }

    private void CancelWork()
    {
        EndDrag();
        upgradeTimer.Stop();
        upgradeDue = false;
        var pending = work;
        work = null;
        pending?.Cancel();
    }

    private async Task<PreviewBitmap?> LoadBitmap(int edge, bool initial, TimeSpan delay = default)
    {
        if (renderer is not { } render) return null;
        using var request = new CancellationTokenSource();
        work = request;
        var token = request.Token;
        try
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            await RenderSlot.WaitAsync(token);
            PreviewBitmap result;
            try { result = await Task.Run(() => render(edge, token), token); }
            finally { RenderSlot.Release(); }

            if (work != request) return null;
            if (initial)
            {
                bitmap = result;
                geometry.SetPage(new Size(result.Image.PixelWidth, result.Image.PixelHeight));
                status.Text = "";
                if (result.IsPartial) surface.ToolTip = "此原件仅预览首帧。";
                SetPageNumbers(Math.Clamp(requestedPage, 0, result.Count - 1), result.Count);
                Redraw();
                ScheduleUpgrade();
            }
            else if (result.Edge > bitmap!.Edge)
            {
                bitmap = result;
                surface.InvalidateVisual();
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return null; }
        catch (Exception ex)
        {
            if (initial && work == request) status.Text = $"无法预览原件：{ex.Message}";
            return null;
        }
        finally
        {
            if (work == request)
            {
                work = null;
                if (upgradeDue) TryUpgrade();
            }
        }
    }

    private void SetPageNumbers(int index, int count)
    {
        PageIndex = index;
        PageCount = count;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    private void ScheduleUpgrade()
    {
        upgradeDue = false;
        upgradeTimer.Stop();
        if (IsLoaded && bitmap is not null && !geometry.Bounds.IsEmpty) upgradeTimer.Start();
    }

    private async void TryUpgrade()
    {
        upgradeDue = false;
        if (!IsLoaded || bitmap is not { } current || geometry.Bounds.IsEmpty) return;
        Rect bounds = geometry.Bounds;
        var dpi = VisualTreeHelper.GetDpi(surface);
        var demand = Math.Max(bounds.Width * dpi.DpiScaleX / current.Image.PixelWidth,
            bounds.Height * dpi.DpiScaleY / current.Image.PixelHeight);
        if (demand <= 1.08) return;

        double aspect = (double)current.Edge / Math.Min(current.Image.PixelWidth, current.Image.PixelHeight);
        // The renderer uses a single BGRA byte array with four bytes per pixel.
        int arrayEdge = (int)Math.Sqrt(Array.MaxLength / 4d * aspect);
        int limit = Math.Min(current.OriginalEdge ?? arrayEdge, arrayEdge);
        int edge = (int)Math.Min(limit, Math.Max(current.Edge * 2d, Math.Ceiling(current.Edge * demand)));
        if (edge <= current.Edge) return;
        if (work is not null)
        {
            upgradeDue = true;
            return;
        }
        await LoadBitmap(edge, initial: false);
    }

    internal void ScrollAt(Point point, int delta)
    {
        geometry.Scroll(point, delta);
        Redraw();
        ScheduleUpgrade();
    }

    internal void PanBy(Vector movement)
    {
        geometry.Pan(movement);
        surface.InvalidateVisual();
    }

    internal void Fit()
    {
        EndDrag();
        geometry.Fit();
        Redraw();
        ScheduleUpgrade();
    }

    private void Redraw()
    {
        fit.IsEnabled = bitmap is not null;
        percentage.Text = bitmap is null ? "" : geometry.Zoom < .01 ? $"{geometry.Zoom * 100:G3}%" : $"{geometry.Zoom * 100:F0}%";
        surface.InvalidateVisual();
        UpdateCursor();
    }

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(surface);
        if (!geometry.Bounds.Contains(point)) return;
        e.Handled = true;
        if (e.ClickCount == 2) Fit();
        else if (CanPan && surface.CaptureMouse())
        {
            dragPoint = point;
            UpdateCursor();
        }
    }

    private void MoveDrag(object sender, MouseEventArgs e)
    {
        if (dragPoint is Point previous)
        {
            if (e.LeftButton != MouseButtonState.Pressed) EndDrag();
            else
            {
                var point = e.GetPosition(surface);
                dragPoint = point;
                PanBy(point - previous);
                e.Handled = true;
            }
        }
        UpdateCursor();
    }

    private void OnDeactivated(object? sender, EventArgs e) => EndDrag();

    private void EndDrag()
    {
        dragPoint = null;
        if (surface.IsMouseCaptured) surface.ReleaseMouseCapture();
        UpdateCursor();
    }

    private bool CanPan => geometry.Bounds.Width > surface.ActualWidth || geometry.Bounds.Height > surface.ActualHeight;

    private void UpdateCursor() => surface.Cursor = dragPoint is not null ? Cursors.SizeAll :
        surface.IsMouseOver && CanPan && geometry.Bounds.Contains(Mouse.GetPosition(surface)) ? Cursors.Hand : Cursors.Arrow;

    private sealed class PageSurface(InvoicePreviewControl owner) : FrameworkElement
    {
        protected override void OnRender(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
            if (owner.Source is { } source && !owner.ImageBounds.IsEmpty)
                context.DrawImage(source, owner.ImageBounds);
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            owner.ScheduleUpgrade();
        }
    }
}

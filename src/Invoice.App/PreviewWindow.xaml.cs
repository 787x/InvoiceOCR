using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Invoice.Core;

namespace Invoice.App;

public partial class PreviewWindow : Window
{
    private readonly WorkspaceView view;
    private readonly InvoiceRow row;
    private readonly Func<InvoiceRow, int, Task> load;
    private readonly int extractionEdge;

    public PreviewWindow(WorkspaceView view, InvoiceRow row, Func<InvoiceRow, int, Task> load, int extractionEdge = 2560)
    {
        this.view = view;
        this.row = row;
        this.load = load;
        this.extractionEdge = extractionEdge;
        InitializeComponent();
        DataContext = view;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await load(row,
        row.Locations is { Length: > 0 } pages ? pages.Min(page => page.Page) - 1 : 0);
    private async void OnPreviousPage(object sender, RoutedEventArgs e) => await load(row, view.PageIndex - 1);
    private async void OnNextPage(object sender, RoutedEventArgs e) => await load(row, view.PageIndex + 1);

    private async void OnSavePage(object sender, RoutedEventArgs e)
    {
        if (!view.HasMultiplePages || sender is not Button button) return;
        int index = view.PageIndex;
        var picker = new SaveFileDialog
        {
            FileName = $"{Path.GetFileNameWithoutExtension(row.Name)}-第{index + 1}页.png",
            Title = "另存单页图片以便独立复核", Filter = "PNG 图片|*.png", OverwritePrompt = false
        };
        if (picker.ShowDialog(this) != true) return;
        button.SetCurrentValue(IsEnabledProperty, false);
        using var cancellation = new CancellationTokenSource();
        Closed += Cancel;
        try
        {
            await Task.Run(() => SavePage(row, index, picker.FileName, cancellation.Token, extractionEdge), cancellation.Token);
            if (IsVisible) MessageBox.Show(this, "已另存单页图片。将单页加入任务后可独立复核和导出。", Title);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (LocalInvoiceOcr.IsImageError(ex))
        {
            if (IsVisible) MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            Closed -= Cancel;
            button.SetCurrentValue(IsEnabledProperty, view.HasMultiplePages);
        }

        void Cancel(object? window, EventArgs args) => cancellation.Cancel();
    }

    internal static void SavePage(InvoiceRow row, int index, string target, CancellationToken token, int maxEdge = 2560)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var snapshot = Batch.ReadSnapshot(row.CurrentPath, token);
        if (row.Hash is { } hash && Convert.ToHexString(SHA256.HashData(snapshot)) != hash)
            throw new IOException("原件已变化，请重新扫描后另存。");
        bool pdf = Path.GetExtension(row.CurrentPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        int extra = row.Automatic?.OcrRotation ?? row.Automatic?.Local?.Pages?
            .FirstOrDefault(page => page.Page == index + 1)?.Result.Local?.Image?.ExtraRotation ?? 0;
        var page = new OcrImageReader(new Pdfium(), extra).ReadPage(snapshot, pdf, maxEdge, index, token);
        if (page.PageCount <= 1 || index >= page.PageCount) throw new IOException("指定的原件页面不存在。");
        token.ThrowIfCancellationRequested();
        string temp = Path.Combine(Path.GetDirectoryName(target)!, ".invoice-page-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                destination.Write(page.Png);
            token.ThrowIfCancellationRequested();
            File.Move(temp, target);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void OnZoom(object sender, RoutedEventArgs e)
    {
        if (DocumentImage is null) return;
        bool actual = Zoom.IsChecked == true;
        DocumentImage.Stretch = actual ? Stretch.None : Stretch.Uniform;
        PreviewScroll.VerticalScrollBarVisibility = PreviewScroll.HorizontalScrollBarVisibility =
            actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }
}

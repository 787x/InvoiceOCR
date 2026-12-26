using System.IO;
using System.Security.Cryptography;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using Invoice.Core;

namespace Invoice.App;

public partial class PreviewWindow : Window
{
    private readonly InvoiceRow row;
    private readonly PreviewReader reader;
    private readonly int extractionEdge;

    public PreviewWindow(WorkspaceView view, InvoiceRow row, IPdfPageRenderer pdf, int extractionEdge = 2560)
    {
        this.row = row;
        reader = new PreviewReader(pdf);
        this.extractionEdge = extractionEdge;
        InitializeComponent();
        DataContext = view;
        Closed += (_, _) => OriginalPreview.ClearPage();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await LoadPage(
        row.Locations is { Length: > 0 } pages ? pages.Min(page => page.Page) - 1 : 0);
    private async void OnPreviousPage(object sender, RoutedEventArgs e) => await LoadPage(OriginalPreview.PageIndex - 1);
    private async void OnNextPage(object sender, RoutedEventArgs e) => await LoadPage(OriginalPreview.PageIndex + 1);
    private Task<PreviewBitmap?> LoadPage(int index) => OriginalPreview.OpenInvoicePage(reader, row, index);

    private async void OnSavePage(object sender, RoutedEventArgs e)
    {
        if (!OriginalPreview.CanSavePage || sender is not Button button) return;
        int index = OriginalPreview.PageIndex;
        var picker = new SaveFileDialog
        {
            FileName = $"{Path.GetFileNameWithoutExtension(row.Name)}-第{index + 1}页.png",
            Title = "另存单页图片以便独立复核", Filter = "PNG 图片|*.png", OverwritePrompt = true
        };
        if (picker.ShowDialog(this) != true) return;
        bool overwrite = File.Exists(picker.FileName);
        button.SetCurrentValue(IsEnabledProperty, false);
        using var cancellation = new CancellationTokenSource();
        Closed += Cancel;
        try
        {
            await Task.Run(() => SavePage(row, index, picker.FileName, cancellation.Token, extractionEdge, overwrite), cancellation.Token);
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
            button.SetCurrentValue(IsEnabledProperty, OriginalPreview.CanSavePage);
        }

        void Cancel(object? window, EventArgs args) => cancellation.Cancel();
    }

    internal static void SavePage(InvoiceRow row, int index, string target, CancellationToken token, int maxEdge = 2560, bool overwrite = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        var snapshot = Batch.ReadSnapshot(row.CurrentPath, token);
        if (row.Hash is { } hash && Convert.ToHexString(SHA256.HashData(snapshot)) != hash)
            throw new IOException("原件已变化，请重新扫描后另存。");
        bool pdf = Path.GetExtension(row.CurrentPath).Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        if (Path.GetFullPath(target).Equals(Path.GetFullPath(row.CurrentPath), StringComparison.OrdinalIgnoreCase))
            throw new IOException("不能覆盖发票原件，请选择其他文件名。");
        int extra = PreviewReader.PageRotation(row, index);
        var page = new OcrImageReader(new Pdfium(), extra).ReadPage(snapshot, pdf, maxEdge, index, token);
        if (page.PageCount <= 1 || index >= page.PageCount) throw new IOException("指定的原件页面不存在。");
        token.ThrowIfCancellationRequested();
        string temp = Path.Combine(Path.GetDirectoryName(target)!, ".invoice-page-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var destination = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                destination.Write(page.Png);
            token.ThrowIfCancellationRequested();
            File.Move(temp, target, overwrite);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}

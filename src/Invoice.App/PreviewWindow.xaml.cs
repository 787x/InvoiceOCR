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

    public PreviewWindow(WorkspaceView view, InvoiceRow row, Func<InvoiceRow, int, Task> load)
    {
        this.view = view;
        this.row = row;
        this.load = load;
        InitializeComponent();
        DataContext = view;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await load(row, 0);
    private async void OnPreviousPage(object sender, RoutedEventArgs e) => await load(row, view.PageIndex - 1);
    private async void OnNextPage(object sender, RoutedEventArgs e) => await load(row, view.PageIndex + 1);

    private void OnZoom(object sender, RoutedEventArgs e)
    {
        if (DocumentImage is null) return;
        bool actual = Zoom.IsChecked == true;
        DocumentImage.Stretch = actual ? Stretch.None : Stretch.Uniform;
        PreviewScroll.VerticalScrollBarVisibility = PreviewScroll.HorizontalScrollBarVisibility =
            actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }
}

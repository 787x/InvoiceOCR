using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Invoice.App;

public partial class ClassicWorkspace : UserControl
{
    public ClassicWorkspace() => InitializeComponent();

    private void OnZoom(object sender, RoutedEventArgs e)
    {
        if (DocumentImage is null) return;
        bool actual = Zoom.IsChecked == true;
        DocumentImage.Stretch = actual ? Stretch.None : Stretch.Uniform;
        PreviewScroll.VerticalScrollBarVisibility = PreviewScroll.HorizontalScrollBarVisibility =
            actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }
}

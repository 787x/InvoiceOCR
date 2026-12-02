using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PhotoSauce.MagicScaler;
using PhotoSauce.NativeCodecs.Libwebp;

namespace Invoice.App;

public partial class App : Application
{
    private Mutex? instance;
    public static string DefaultDatabase => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InvoiceDesk", "invoices.db");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            instance = new Mutex(false, @"Local\InvoiceDesk.Workspace");
            try
            {
                if (!instance.WaitOne(0))
                {
                    MessageBox.Show("发票整理台已经运行。", "发票整理台");
                    Shutdown();
                    return;
                }
            }
            catch (AbandonedMutexException) { }
            CodecManager.Configure(codecs => codecs.UseLibwebp());
            var window = new MainWindow(DefaultDatabase);
            MainWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "无法启动发票整理台", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        instance?.Dispose();
        base.OnExit(e);
    }

    public static void Rendering(bool software) =>
        RenderOptions.ProcessRenderMode = software ? RenderMode.SoftwareOnly : RenderMode.Default;
}

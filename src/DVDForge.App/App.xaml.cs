using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DVDForge.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            MessageBox.Show(ex.Exception.Message, "DVDForge", MessageBoxButton.OK, MessageBoxImage.Error);
            ex.Handled = true;
        };

        // DVDForge.exe --smoke picture.png [videos…]: opens the window, adds the videos, draws the menu,
        // saves a picture of the window and quits. CI uses it to catch start-up and layout problems.
        if (e.Args.Length >= 2 && e.Args[0] == "--smoke")
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            string png = Path.GetFullPath(e.Args[1]);
            string log = Path.ChangeExtension(png, ".log");
            try
            {
                var w = new MainWindow { Left = 0, Top = 0, ShowActivated = false };
                w.Show();
                await w.AddFilesAsync(e.Args.Skip(2).ToArray());
                await w.SmokeSettleAsync();
                // DVDFORGE_SMOKE_ISO=path also makes the whole DVD and saves it as an ISO, the way the buttons do
                if (Environment.GetEnvironmentVariable("DVDFORGE_SMOKE_ISO") is { Length: > 0 } iso)
                {
                    w.Quiet = true;
                    await w.SaveIsoAsync(iso);
                }
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var root = (FrameworkElement)w.Content;
                var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(root);
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(bmp));
                using (var f = File.Create(png)) enc.Save(f);
                File.WriteAllText(log, w.SmokeReport());
                w.Close();
                Shutdown(0);
            }
            catch (Exception ex)
            {
                File.WriteAllText(log, "FAILED\n" + ex);
                Shutdown(1);
            }
            return;
        }

        var main = new MainWindow();
        main.Show();
        if (e.Args.Length > 0) await main.AddFilesAsync(e.Args);
    }
}

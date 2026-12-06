using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WinkySetup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // --verify <folder>: extracts the package and checks the files, without registry or shortcuts (tests and builds).
        if (args.Length == 2 && args[0] == "--verify")
            return Verify(args[1]);
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        // --render <folder>: saves the setup pages as PNG (previews and videos), without installing.
        if (args.Length == 2 && args[0] == "--render")
            return Render(app, args[1]);
        if (!Installer.HasPayload)
            return Uninstaller.Run(args);
        if (Process.GetProcessesByName(Process.GetCurrentProcess().ProcessName).Length > 1)
            return 0;
        return app.Run(new SetupWindow());
    }

    private static int Verify(string folder)
    {
        try
        {
            Installer.Extract(folder, new Progress<double>(), CancellationToken.None);
            string[] required =
            {
                Installer.AppExe, "LucaUtils.dll", "LucaUtils.Core.dll", Installer.UninstallExe,
                @"Models\BiRefNet-lite.onnx", @"Models\ScaleAI_PLKSR-lite_x4.onnx", @"Models\ScaleAI_PLKSR-3M_x4.onnx",
                @"Assets\sample-photo.jpg", "THIRD-PARTY-NOTICES.md", "LICENSE.txt", "Winky-Photoshop.ccx"
            };
            var missing = required.Where(file => !File.Exists(Path.Combine(folder, file))).ToArray();
            foreach (string file in missing)
                Console.Error.WriteLine("missing: " + file);
            return missing.Length == 0 ? 0 : 2;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int Render(Application app, string folder)
    {
        Directory.CreateDirectory(folder);
        var window = new SetupWindow { PreviewOnly = true, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        void Shot(string name)
        {
            for (int i = 0; i < 20; i++)
                app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            Thread.Sleep(350);
            app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            var root = (FrameworkElement)window.Content;
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)root.ActualWidth * 2, (int)root.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            var background = new DrawingVisual();
            using (var dc = background.RenderOpen())
                dc.DrawRectangle(window.Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            bitmap.Render(background);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            encoder.Save(file);
        }
        Shot("1-welcome");
        window.GoTo(1); Shot("2-shortcut");
        window.GoTo(2); Shot("3-options");
        window.GoTo(3); window.SetProgress("Downloading FFmpeg · 48 of 114 MB", .52); Shot("4-install");
        window.GoTo(4); Shot("5-done");
        window.Close();
        return 0;
    }
}

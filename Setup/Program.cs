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
        using var single = new Mutex(true, @"Local\Winky.Setup", out bool first);
        if (!first)
            return 0;
        // --update: started by Winky for a downloaded update. Without an installed copy it falls back to the full setup.
        if (args.Contains("--update") && QuietUpdate.CanUpdate)
            return app.Run(new QuietUpdate());
        return app.Run(new SetupWindow());
    }

    private static int Verify(string folder)
    {
        try
        {
            Installer.Extract(folder, new Progress<double>(), CancellationToken.None);
            string[] required =
            {
                Installer.AppExe, "Winky.dll", "Winky.Core.dll", "WinkyD3D12.dll", "WinkyCutout.dll", Installer.UninstallExe,
                @"Models\BiRefNet-lite.onnx",
                @"Models\WinkyUpscaler-Fast_x4.onnx", @"Models\WinkyUpscaler-Fast_x4_fp16.onnx", @"Models\WinkyUpscaler-Fast_x4_cpu.onnx",
                @"Models\WinkyUpscaler-Detailed_x4.onnx", @"Models\WinkyUpscaler-Detailed_x4_fp16.onnx", @"Models\WinkyUpscaler-Detailed_x4_cpu.onnx",
                @"Assets\sample-photo.jpg", "THIRD-PARTY-NOTICES.md", "LICENSE.txt", "Winky-Photoshop.ccx"
            };
            var missing = required.Where(file => !File.Exists(Path.Combine(folder, file))).ToArray();
            foreach (string file in missing)
                Console.Error.WriteLine("missing: " + file);
            if (missing.Length > 0)
                return 2;
            // Verify shared-weight _fp16.onnx and _cpu.onnx files match their paired 32-bit host .onnx SHA-256.
            foreach (var (host, satellite) in new[]
            {
                (@"Models\WinkyUpscaler-Fast_x4.onnx", @"Models\WinkyUpscaler-Fast_x4_fp16.onnx"),
                (@"Models\WinkyUpscaler-Fast_x4.onnx", @"Models\WinkyUpscaler-Fast_x4_cpu.onnx"),
                (@"Models\WinkyUpscaler-Detailed_x4.onnx", @"Models\WinkyUpscaler-Detailed_x4_fp16.onnx"),
                (@"Models\WinkyUpscaler-Detailed_x4.onnx", @"Models\WinkyUpscaler-Detailed_x4_cpu.onnx")
            })
            {
                if (!VerifySharedPair(Path.Combine(folder, host), Path.Combine(folder, satellite)))
                {
                    Console.Error.WriteLine("pair mismatch: " + satellite);
                    return 3;
                }
            }
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static bool VerifySharedPair(string hostPath, string fp16Path)
    {
        byte[] data = File.ReadAllBytes(fp16Path);
        byte[] marker = System.Text.Encoding.ASCII.GetBytes("winky.weights_sha256");
        int pos = -1;
        for (int i = 0; i <= data.Length - marker.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < marker.Length; j++)
                if (data[i + j] != marker[j]) { match = false; break; }
            if (match) { pos = i; break; }
        }
        if (pos < 0)
            return true;
        string expected = "";
        for (int i = pos + marker.Length; i + 66 <= data.Length && i < pos + marker.Length + 16; i++)
            if (data[i] == 0x12 && data[i + 1] == 64) { expected = System.Text.Encoding.ASCII.GetString(data, i + 2, 64); break; }
        if (expected.Length != 64)
            return false;
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var stream = File.OpenRead(hostPath);
        string actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "");
        return string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase);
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

        var update = new QuietUpdate { PreviewOnly = true, Left = -20000, Top = -20000, ShowActivated = false, ShowInTaskbar = false,
                                       WindowStartupLocation = WindowStartupLocation.Manual };
        update.Show();
        void UpdateShot(string name)
        {
            for (int i = 0; i < 20; i++)
                app.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            Thread.Sleep(200);
            var root = (FrameworkElement)update.Content;
            root.Measure(new Size(380, double.PositiveInfinity));
            root.Arrange(new Rect(0, 0, 380, root.DesiredSize.Height));
            root.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)root.ActualWidth * 2, (int)root.ActualHeight * 2, 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var file = File.Create(Path.Combine(folder, name + ".png"));
            encoder.Save(file);
        }
        // update-NN: the quiet update at 0..100% (frames for videos).
        string heading = $"Updating Winky to {Installer.Version}";
        for (int step = 0; step <= 20; step++)
        {
            double value = step / 20.0;
            if (step == 20)
                update.SetProgress($"Winky {Installer.Version} is ready", "Starting Winky…", 1);
            else
                update.SetProgress(heading, step == 0 ? "Closing Winky…" : "Replacing the app files…", value);
            UpdateShot($"update-{step:D2}");
        }
        update.Close();
        return 0;
    }
}

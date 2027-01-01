using System;
using System.Runtime.CompilerServices;

namespace Winky;

// Custom entry point so idle/background tray mode runs as pure Win32 (~5-9 MB RAM, 0 MB VRAM)
// without loading WPF, WinForms, Direct3D9, or the NVIDIA shader compiler until the user opens Winky.
internal static class EntryPoint
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--probe-backend"])
            return WpfRunner.RunProbe();

        foreach (string arg in args)
        {
            if (arg.Equals("--ui", StringComparison.OrdinalIgnoreCase))
                return WpfRunner.RunUi(args);
        }

        return TrayHost.Run(args);
    }
}

// Isolated in a separate class with NoInlining so the JIT never loads PresentationFramework/PresentationCore
// during EntryPoint.Main or TrayHost.Run.
internal static class WpfRunner
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunProbe()
    {
        App.LaunchArgs = new[] { "--probe-backend" };
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int RunUi(string[] args)
    {
        App.LaunchArgs = args;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

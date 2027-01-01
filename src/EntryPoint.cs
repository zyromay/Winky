using System;

namespace Winky;

internal static class EntryPoint
{
    [STAThread]
    private static int Main(string[] args)
    {
        App.LaunchArgs = args;
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }
}

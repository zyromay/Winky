using System;
using System.IO;

namespace Winky;

// App folders on disk. The Photoshop plugin (2.0+) uses the same Winky folders.
internal static class AppPaths
{
    internal const string Name = "Winky";

    internal static string LocalData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
    internal static string Temp => Path.Combine(Path.GetTempPath(), Name);

    internal static string LocalFile(string fileName) => Path.Combine(LocalData, fileName);
}

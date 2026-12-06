using System;
using System.IO;

namespace LucaUtils;

// App folders on disk. The app is called Winky: LucaUtils is only the internal project name.
// The Photoshop plugin (2.0+) uses the same Winky folders.
internal static class AppPaths
{
    internal const string Name = "Winky";
    private const string LegacyName = "LucaUtils";

    internal static string LocalData => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name);
    internal static string Temp => Path.Combine(Path.GetTempPath(), Name);

    // First version with the new name: brings along the settings saved in the old folder.
    internal static string LocalFile(string fileName)
    {
        string file = Path.Combine(LocalData, fileName);
        string legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), LegacyName, fileName);
        if (!File.Exists(file) && File.Exists(legacy))
        {
            try
            {
                Directory.CreateDirectory(LocalData);
                File.Copy(legacy, file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        return file;
    }
}

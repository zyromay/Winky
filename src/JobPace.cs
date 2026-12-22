using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Winky;

// The built-in time estimates come from one PC. After each job Winky notes how far off they were on this one
// (only a number per tool, model and device, kept on the PC) and corrects the next estimate.
internal static class JobPace
{
    private const double Fastest = 0.15, Slowest = 25;

    internal static string File { get; set; } = AppPaths.LocalFile("timing.json");

    private static Dictionary<string, double> Load()
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, double>>(System.IO.File.ReadAllText(File)) ?? new();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return new();
    }

    internal static int Seconds(string key, int builtIn)
    {
        double factor = Load().TryGetValue(key, out var learned) && learned > 0 ? Math.Clamp(learned, Fastest, Slowest) : 1;
        return Math.Max(1, (int)Math.Ceiling(builtIn * factor));
    }

    internal static void Learn(string key, int builtIn, double actualSeconds)
    {
        if (builtIn <= 0 || !(actualSeconds > 0))
            return;
        var all = Load();
        double ratio = Math.Clamp(actualSeconds / builtIn, Fastest, Slowest);
        // The first job sets the pace; later ones move it halfway, so one busy moment does not stick.
        all[key] = all.TryGetValue(key, out var before) && before > 0 ? (before + ratio) / 2 : ratio;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File)!);
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(all));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}

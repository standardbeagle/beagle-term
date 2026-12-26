using BeagleTerm.Utilities;

namespace BeagleTerm.App.Updates;

/// <summary>
/// The version an update is about to put in, written down before the swap. The updater runs after the app has ended: when
/// Windows refuses to replace the install directory (a terminal's current folder is in it, a program has a file of it open),
/// it starts the old version again and says nothing. The next start of the app reads this and says it.
/// </summary>
internal static class UpdateAttempt
{
    public const string FileName = "update.attempt";

    public static string PathFor(PathSettings settings) =>
        Path.Combine(Path.GetDirectoryName(BeagleTermPaths.WebInfoPathFor(BeagleTermPaths.InstanceName, settings))!, FileName);

    /// <summary>Never throws: without the record an update that fails is not reported, and that is no reason to refuse one.</summary>
    public static void Record(string path, string version, Action<string> log)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"could not write down the update to {version}: {ex.Message}");
        }
    }

    /// <summary>The version that was to be put in and is not <paramref name="running"/>, once; null when there is none.</summary>
    public static string? Take(string path, string running, Action<string> log)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var version = File.ReadAllText(path).Trim();
            File.Delete(path);
            if (version.Length == 0 || version == running) return null;
            log($"the update to {version} was not put in; {running} is still running");
            return version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log($"could not read whether the last update was put in: {ex.Message}");
            return null;
        }
    }
}

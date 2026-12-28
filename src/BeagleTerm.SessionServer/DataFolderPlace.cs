using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whether the folder with the user's databases is really on this computer. SQLite relies on file locks and on writes landing in
/// order, and a network share promises neither when the connection drops or a second computer has the same file open. Windows
/// only: there a profile or a drive letter can be a share without the user knowing.
/// </summary>
internal static class DataFolderPlace
{
    /// <summary>The share <paramref name="file"/> is on (<c>\\server\share</c>), through drive letters and links; null when it is on this computer or that can't be told.</summary>
    public static string? ShareOf(string file)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            // As SQLite shares it, so looking never gets in its way.
            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ShareIn(GitRpcHandler.GetFinalPath(handle));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Server and share of a network path, <c>\\?\UNC\</c> form included; null for any other path.</summary>
    internal static string? ShareIn(string path)
    {
        var rest = path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? path[8..]
            : path.StartsWith(@"\\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal) ? path[2..]
            : null;
        return rest?.Split('\\', 3) is [{ Length: > 0 } server, { Length: > 0 } share, ..] ? $@"\\{server}\{share}" : null;
    }

    /// <summary>A folder on this computer to move to, outside the installer's own (<c>%LOCALAPPDATA%\BeagleTerm</c>).</summary>
    internal static string Suggested =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "beagle-term", "data");

    /// <summary>How to set <paramref name="folder"/>: where the setting is now, or the settings file to add it to. A variable wins over the file.</summary>
    internal static string HowToSet(string folder, PathSettings settings)
    {
        const string variable = "BEAGLE_DATA_DIR";
        var source = settings.Get(PathSetting.Data)?.Source;
        return source == variable
            ? $"set the environment variable {variable} to {folder}"
            : $"put this line in {source ?? Path.Combine(BeagleTermPaths.ConfigRoot, PathSettings.FileName)}:\n\ndata = {folder}";
    }
}

namespace BeagleTerm.Utilities;

/// <summary>
/// The file a module package is in between the gallery and its install, on this computer and on the host alike: only its owner
/// may read it, and it goes when its handle closes.
/// </summary>
internal static class ModulePackageFile
{
    internal const string Prefix = ".beagleterm-package-";
    private static readonly TimeSpan LeftBehindAfter = TimeSpan.FromDays(1);

    /// <param name="id">Names the file; never text a client chose.</param>
    internal static FileStream Create(string folder, Guid id)
    {
        Directory.CreateDirectory(folder);
        RemoveLeftBehind(folder);
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            // Unbuffered: closing after a failed write must not write again.
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous, BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(folder, Prefix + id.ToString("N")), options);
    }

    /// <summary>On Unix a process that was killed leaves its files behind; no package is on its way for a day.</summary>
    private static void RemoveLeftBehind(string folder)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, Prefix + "*"))
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > LeftBehindAfter)
                    File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only housekeeping; creating the file says if the folder cannot be written.
        }
    }
}

namespace BeagleTerm.Lifetimes;

/// <summary>
/// A folder in the temporary directory, for its owner only, that goes when this is disposed. It is on record first as this server's, so
/// one a killed server leaves is removed by the next (<c>LifetimeKeeper</c>).
/// </summary>
public sealed class TempFolder : IDisposable
{
    /// <summary>How the name of every one begins: nothing else is ever deleted for its record.</summary>
    public const string NamePrefix = "beagle-";

    private readonly LifetimeStore? _store = LifetimeStore.Current;

    /// <param name="what">What it is for, as part of its name: <c>history</c>.</param>
    /// <exception cref="LifetimeNotRecordedException"/>
    public TempFolder(string what)
    {
        var path = Path.Combine(Path.GetTempPath(), $"{NamePrefix}{what}-{Guid.NewGuid():N}");
        _store?.Write(Thing.Folder(path), LifetimeOwner.Server, LifetimeEnd.WithOwner);
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
            else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
            _store?.Forget(Thing.Folder(path));
            throw;
        }
        FullName = path;
    }

    public string FullName { get; }

    /// <summary>Whether it is one of these, going by what it is called and that it is right in the <paramref name="temporary"/> directory.</summary>
    public static bool IsOne(string path, string temporary) =>
        Path.GetFileName(path).StartsWith(NamePrefix, StringComparison.Ordinal)
        && Path.GetDirectoryName(path) is { } parent && Path.GetRelativePath(temporary, parent) == ".";

    /// <summary>A folder that could not be deleted keeps its record, and is tried again after the next start.</summary>
    public void Dispose()
    {
        if (Delete(FullName)) _store?.Forget(Thing.Folder(FullName));
    }

    /// <summary>False when something of it is left.</summary>
    public static bool Delete(string path)
    {
        try
        {
            var folder = new DirectoryInfo(path);
            if (!folder.Exists) return true;
            // Git makes its objects read-only, and Windows deletes nothing that is.
            if (OperatingSystem.IsWindows() && folder.LinkTarget is null)
                foreach (var file in folder.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                    file.Attributes = FileAttributes.Normal;
            folder.Delete(recursive: true);
            return true;
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

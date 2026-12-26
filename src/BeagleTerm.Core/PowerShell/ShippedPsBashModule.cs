using PsBash.Core.Runtime;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The ps-bash module as files of the install (docs/design/windows-local-persistence.md §7.1). ps-bash carries it inside its
/// assembly and unpacks it to the temporary folder at run time, and scripts there are what a company's AppLocker or App
/// Control rules block first. In the install the files are signed with the rest of the release. A build without the folder
/// (a developer's, Linux) unpacks as before.
/// </summary>
internal static class ShippedPsBashModule
{
    internal const string Folder = "psbash";
    internal const string ModuleFile = "PsBash.psd1";
    /// <summary>
    /// First line: which PsBash.Core the files came out of; not a hash of them, for signing changes their bytes. Then the name
    /// of every file, so that a folder a virus scanner took one out of is not used: its commands would fail one by one.
    /// </summary>
    internal const string StampFile = "psbash-core.id";

    private static readonly string[] Extensions = [".psd1", ".psm1", ".ps1xml", ".json", ".dll"];

    /// <summary>Names this build of PsBash.Core; the module works with that one only.</summary>
    internal static string Stamp => typeof(ModuleExtractor).Module.ModuleVersionId.ToString("N");

    /// <summary>The module in <paramref name="appFolder"/>, or null when it is not there, not whole, or belongs to another ps-bash.</summary>
    /// <param name="whyNot">Set when the answer is null: what the log says about the unpacking that follows.</param>
    public static string? Find(string appFolder, out string? whyNot)
    {
        var folder = Path.Combine(appFolder, Folder);
        whyNot = null;
        try
        {
            if (!Directory.Exists(folder))
                whyNot = $"the app folder has no {Folder} folder";
            else if (File.ReadAllLines(Path.Combine(folder, StampFile)) is not { Length: > 1 } stamp || stamp[0] != Stamp)
                whyNot = $"the {Folder} folder belongs to another ps-bash";
            else if (stamp.Skip(1).Append(ModuleFile).FirstOrDefault(f => !File.Exists(Path.Combine(folder, f))) is { } missing)
                whyNot = $"the {Folder} folder lacks {missing}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            whyNot = $"{Folder}/{StampFile} cannot be read ({ex.GetType().Name})";
        }
        return whyNot is null ? Path.Combine(folder, ModuleFile) : null;
    }

    /// <summary>
    /// Lays the module down in <paramref name="appFolder"/>, for the release build. The stamp goes last: a folder that was
    /// only half written is not used.
    /// </summary>
    public static int WriteTo(string appFolder)
    {
        var from = Path.GetDirectoryName(ModuleExtractor.ExtractEmbedded())!;
        var to = Directory.CreateDirectory(Path.Combine(appFolder, Folder)).FullName;
        var stamp = Path.Combine(to, StampFile);
        File.Delete(stamp);
        var files = Directory.GetFiles(from).Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).ToList();
        foreach (var file in files) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        File.WriteAllLines(stamp, files.Select(f => Path.GetFileName(f)).Prepend(Stamp));
        return files.Count;
    }
}

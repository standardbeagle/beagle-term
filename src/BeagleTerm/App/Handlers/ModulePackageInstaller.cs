using System.IO.Compression;
using System.Text.RegularExpressions;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Safe extraction of a PowerShell Gallery .nupkg. The archive and the module name/version
/// that locate it are untrusted: entries are contained by normalized path, sizes are bounded,
/// and the install is staged then moved so a failure never leaves a half-written module.
/// </summary>
internal static class ModulePackageInstaller
{
    internal const long MaxPackageBytes = 100L * 1024 * 1024;
    internal const long MaxExtractedBytes = 500L * 1024 * 1024;
    internal const int MaxEntries = 20_000;

    // Module names / versions become path components; allow only what the Gallery itself uses.
    private static readonly Regex ComponentPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._+\-]{0,127}$", RegexOptions.Compiled);

    internal static void ValidateComponent(string value, string what)
    {
        if (string.IsNullOrEmpty(value) || !ComponentPattern.IsMatch(value) || value.Contains(".."))
            throw new InvalidDataException($"Invalid module {what}");
    }

    internal static async Task<byte[]> ReadBoundedAsync(HttpClient client, string url, long maxBytes = MaxPackageBytes)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
            throw new InvalidDataException("Module package is too large");

        await using var stream = await response.Content.ReadAsStreamAsync();
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new InvalidDataException("Module package is too large");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>Extract into <paramref name="destDir"/>, which must be an empty (staging) directory.</summary>
    internal static void ExtractContained(byte[] nupkgBytes, string destDir,
        long maxExtractedBytes = MaxExtractedBytes, int maxEntries = MaxEntries)
    {
        var root = Path.GetFullPath(destDir);
        var rootWithSep = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

        using var zipStream = new MemoryStream(nupkgBytes);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException("Module package has too many entries");

        long declaredTotal = 0;
        foreach (var e in archive.Entries)
        {
            declaredTotal += e.Length;
            if (declaredTotal > maxExtractedBytes)
                throw new InvalidDataException("Module package expands beyond the allowed size");
        }

        long written = 0;
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name.StartsWith("_rels/") || name.StartsWith("package/") ||
                name == "[Content_Types].xml" || name.EndsWith(".nuspec"))
            {
                continue;
            }

            // Zip names are '/'-separated, but some writers emit '\'; treat both as separators on every OS.
            name = name.Replace('\\', '/');
            if (Path.IsPathRooted(name) || name.StartsWith('/') || (name.Length > 1 && name[1] == ':'))
                throw new InvalidDataException("Module package contains an absolute path");

            var destPath = Path.GetFullPath(Path.Combine(root, name));
            if (!destPath.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new InvalidDataException("Module package contains a path outside the install directory");

            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            // Declared lengths can lie; count what is actually written.
            using var src = entry.Open();
            using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                written += read;
                if (written > maxExtractedBytes)
                    throw new InvalidDataException("Module package expands beyond the allowed size");
                dst.Write(buffer, 0, read);
            }
        }
    }

    /// <summary>Extract to a sibling staging dir, then swap into <paramref name="moduleDir"/>.</summary>
    internal static void InstallStaged(byte[] nupkgBytes, string modulesPath, string moduleName, string moduleVersion)
    {
        ValidateComponent(moduleName, "name");
        ValidateComponent(moduleVersion, "version");

        var moduleDir = Path.Combine(modulesPath, moduleName, moduleVersion);
        var parent = Path.GetDirectoryName(moduleDir)!;
        Directory.CreateDirectory(parent);

        var staging = Path.Combine(parent, $".{moduleVersion}.staging-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(staging);
            ExtractContained(nupkgBytes, staging);

            var backup = Directory.Exists(moduleDir) ? $"{staging}.old" : null;
            if (backup != null) Directory.Move(moduleDir, backup);
            try
            {
                Directory.Move(staging, moduleDir);
            }
            catch
            {
                if (backup != null && !Directory.Exists(moduleDir)) Directory.Move(backup, moduleDir);
                throw;
            }
            if (backup != null)
            {
                try { Directory.Delete(backup, recursive: true); } catch (IOException) { }
            }
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (IOException) { }
        }
    }
}

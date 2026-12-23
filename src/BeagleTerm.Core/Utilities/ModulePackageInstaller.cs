using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace BeagleTerm.Utilities;

/// <summary>
/// Safe extraction of a PowerShell Gallery .nupkg. The archive and the module name/version
/// that locate it are untrusted: entries are contained by normalized path, sizes are bounded,
/// and the install is staged then moved so a failure never leaves a half-written module.
/// Lives in Core because the extraction runs on the host that owns the session (the daemon's
/// <c>sm.modules.install</c>), while the download stays with the GUI.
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

    /// <summary>How long a download may deliver nothing before it is abandoned.</summary>
    internal static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Downloads <paramref name="url"/> into memory, bounded in size and in SILENCE: the deadline
    /// restarts on every chunk, so a slow download finishes and a stalled one ends. With
    /// <see cref="HttpCompletionOption.ResponseHeadersRead"/> the client's own timeout covers the
    /// headers only, so a body that stopped arriving never reached the size limit and never
    /// returned. A stall throws <see cref="TimeoutException"/>; the caller's cancellation
    /// propagates as itself.
    /// </summary>
    internal static async Task<byte[]> ReadBoundedAsync(HttpClient client, string url, long maxBytes = MaxPackageBytes,
        CancellationToken ct = default, TimeSpan? stallTimeout = null)
    {
        var stall = stallTimeout ?? DefaultStallTimeout;
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            silence.CancelAfter(stall);
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, silence.Token);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } len && len > maxBytes)
                throw new InvalidDataException("Module package is too large");

            await using var stream = await response.Content.ReadAsStreamAsync(silence.Token);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                silence.CancelAfter(stall);
                var read = await stream.ReadAsync(buffer, silence.Token);
                if (read <= 0) break;
                if (ms.Length + read > maxBytes)
                    throw new InvalidDataException("Module package is too large");
                ms.Write(buffer, 0, read);
            }
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException
                                   && silence.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The download delivered nothing for {stall.TotalSeconds:0} seconds", ex);
        }
    }

    internal const long MaxNuspecBytes = 1024 * 1024;

    /// <summary>
    /// The modules a package says it needs, from its .nuspec. Extracting one package and calling
    /// the module installed left every module with a RequiredModules entry unimportable: the
    /// files were there and <c>Import-Module</c> failed on the first dependency.
    /// </summary>
    internal static IReadOnlyList<ModuleDependency> ReadDependencies(byte[] nupkgBytes)
    {
        using var zipStream = new MemoryStream(nupkgBytes);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        // The package's own manifest sits at the archive root; a .nuspec deeper down is content.
        var nuspec = archive.Entries.FirstOrDefault(e =>
            !e.FullName.Contains('/') && !e.FullName.Contains('\\')
            && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
        if (nuspec is null) return [];
        if (nuspec.Length > MaxNuspecBytes)
            throw new InvalidDataException("Module package manifest is too large");

        XDocument doc;
        try
        {
            using var stream = nuspec.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxNuspecBytes,
            });
            doc = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            throw new InvalidDataException("Module package manifest is not valid XML");
        }

        // The nuspec namespace differs by schema version; match on local names.
        var dependencies = new List<ModuleDependency>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in doc.Descendants().Where(e => e.Name.LocalName == "dependency"))
        {
            var id = element.Attribute("id")?.Value;
            if (string.IsNullOrEmpty(id) || !seen.Add(id)) continue;
            ValidateComponent(id, "dependency name");
            dependencies.Add(new ModuleDependency(id, ModuleVersionRange.Parse(element.Attribute("version")?.Value)));
        }
        return dependencies;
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
            if (backup != null) HeldRename.Run(() => Directory.Move(moduleDir, backup));
            try
            {
                HeldRename.Run(() => Directory.Move(staging, moduleDir));
            }
            catch
            {
                if (backup != null && !Directory.Exists(moduleDir)) HeldRename.Run(() => Directory.Move(backup, moduleDir));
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

/// <summary>A module a package depends on, and the versions of it that will do.</summary>
internal sealed record ModuleDependency(string Name, ModuleVersionRange Range);

/// <summary>
/// A NuGet dependency version range, as PowerShell Gallery packages write them: <c>1.2</c> is a
/// minimum, <c>[1.2]</c> is exactly that version, <c>[1.0,2.0)</c> is an interval with either end
/// optional. An unreadable range is treated as "any version" — refusing the install over a
/// constraint we cannot parse would be worse than the mismatch it might allow.
/// </summary>
internal sealed record ModuleVersionRange(
    Version? Min, bool MinInclusive, Version? Max, bool MaxInclusive, string? Exact)
{
    public static readonly ModuleVersionRange Any = new(null, true, null, true, null);

    public static ModuleVersionRange Parse(string? text)
    {
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return Any;

        if (text[0] is not ('[' or '('))
            return ParseVersion(text) is { } min ? new(min, true, null, true, null) : Any;

        if (text.Length < 2 || text[^1] is not (']' or ')')) return Any;
        var minInclusive = text[0] == '[';
        var maxInclusive = text[^1] == ']';
        var parts = text[1..^1].Split(',');
        if (parts.Length == 1)
        {
            var exact = parts[0].Trim();
            return minInclusive && maxInclusive && ParseVersion(exact) is { } only
                ? new(only, true, only, true, exact)
                : Any;
        }
        if (parts.Length != 2) return Any;

        var lower = parts[0].Trim();
        var upper = parts[1].Trim();
        var minVersion = lower.Length == 0 ? null : ParseVersion(lower);
        var maxVersion = upper.Length == 0 ? null : ParseVersion(upper);
        if ((lower.Length > 0 && minVersion is null) || (upper.Length > 0 && maxVersion is null)) return Any;
        return new(minVersion, minInclusive, maxVersion, maxInclusive, null);
    }

    /// <summary>The range as a package would write it, for an error a user reads.</summary>
    public override string ToString()
    {
        if (Exact is not null) return $"[{Exact}]";
        if (Min is null && Max is null) return "any version";
        if (Max is null && MinInclusive) return $"{Min} or later";
        return $"{(MinInclusive ? '[' : '(')}{Min},{Max}{(MaxInclusive ? ']' : ')')}";
    }

    public bool IsSatisfiedBy(string? version)
    {
        if (ParseVersion(version) is not { } v) return false;
        if (Min is not null && (MinInclusive ? v < Min : v <= Min)) return false;
        if (Max is not null && (MaxInclusive ? v > Max : v >= Max)) return false;
        return true;
    }

    /// <summary>
    /// The numeric part of a module version, padded so <c>1.2</c> and <c>1.2.0</c> compare equal.
    /// A prerelease label is dropped: ordering prereleases is not needed to decide "is something
    /// good enough already installed", and <see cref="Version"/> cannot hold one.
    /// </summary>
    internal static Version? ParseVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var numeric = text.Trim().Split('-', '+')[0];
        var fields = numeric.Split('.');
        if (fields.Length is 0 or > 4) return null;
        var values = new int[4];
        for (var i = 0; i < fields.Length; i++)
            if (!int.TryParse(fields[i], out values[i]) || values[i] < 0) return null;
        return new Version(values[0], values[1], values[2], values[3]);
    }
}

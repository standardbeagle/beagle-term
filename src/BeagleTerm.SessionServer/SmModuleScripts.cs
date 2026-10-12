using System.Text.Json;
using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The PowerShell scripts behind <c>sm.modules.*</c>, and the parse of what they print. They run
/// on the OWNING session manager's runspace, on whichever host that is — the module list, an
/// import and a remove used to run on the GUI's own companion runspace, so an import landed in a
/// runspace no terminal was using and a WSL/SSH session's modules were never the ones listed.
///
/// Pure functions (no runspace), so the quoting rules and the parse are unit-testable.
/// </summary>
internal static partial class SmModuleScripts
{
    // Module and version strings are interpolated into a script, so they are validated rather
    // than escaped-and-hoped: a gallery id or a SemVer string never needs anything else.
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.\-]{0,127}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[0-9A-Za-z][0-9A-Za-z.\-+]{0,63}$")]
    private static partial Regex VersionPattern();

    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    public static bool IsValidVersion(string? version) => version is not null && VersionPattern().IsMatch(version);

    /// <summary>A single-quoted PowerShell literal: the only escape inside one is a doubled quote.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>
    /// The user-scope module directory on THIS host. Computed where the module is used — the GUI's
    /// path is meaningless on a WSL/SSH host.
    /// </summary>
    public static string UserModulesPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return OperatingSystem.IsWindows()
            ? Path.Combine(home, "Documents", "PowerShell", "Modules")
            : Path.Combine(home, ".local", "share", "powershell", "Modules");
    }

    /// <summary>
    /// Runs <paramref name="body"/> with the user module directory on the search path, for the
    /// duration of the call only: PSModulePath is process-global (every session on the daemon
    /// shares it), so leaving it changed would leak across sessions. Every script that looks a
    /// module up goes through this — the panel installs into that directory, so a lookup without
    /// it cannot see what the panel itself installed.
    /// </summary>
    private static string WithUserModulePath(string userModulesPath, string body) =>
        $"$__old = $env:PSModulePath; try {{ $env:PSModulePath = {Quote(userModulesPath)} + [IO.Path]::PathSeparator + $env:PSModulePath; " +
        body + " } finally { $env:PSModulePath = $__old }";

    /// <summary>Lists every available module — every installed VERSION of each — as compressed JSON.</summary>
    public static string ListAvailable(string userModulesPath) => WithUserModulePath(userModulesPath,
        "$mods = Get-Module -ListAvailable | Select-Object Name, @{N='Version';E={$_.Version.ToString()}}, Description, Author, ModuleType, Path, " +
        "@{N='ExportedCommands';E={$_.ExportedCommands.Keys -join ','}}, @{N='RequiredModules';E={$_.RequiredModules.Name -join ','}}, " +
        "@{N='CompatiblePSEditions';E={$_.CompatiblePSEditions -join ','}}, RepositorySourceLocation; " +
        "if ($mods) { $mods | ConvertTo-Json -Depth 2 -Compress } else { '[]' }");

    /// <summary>One <c>Name|Version</c> line per loaded module: which VERSION is loaded matters.</summary>
    public const string ListLoaded = "Get-Module | ForEach-Object { $_.Name + '|' + $_.Version.ToString() }";

    /// <summary>One <c>Name|Version</c> line per installed module version.</summary>
    public static string ListInstalled(string userModulesPath) => WithUserModulePath(userModulesPath,
        "Get-Module -ListAvailable | ForEach-Object { $_.Name + '|' + $_.Version.ToString() }");

    /// <summary>Splits a <c>Name|Version</c> line; null when it is not one.</summary>
    public static (string Name, string Version)? ParseNameVersion(string line)
    {
        var trimmed = line.Trim();
        var bar = trimmed.IndexOf('|');
        if (bar <= 0) return null;
        return (trimmed[..bar], trimmed[(bar + 1)..]);
    }

    public static string Import(string userModulesPath, string name, string? version) =>
        WithUserModulePath(userModulesPath, string.IsNullOrEmpty(version)
            ? $"Import-Module -Name {Quote(name)} -ErrorAction Stop"
            : $"Import-Module -Name {Quote(name)} -RequiredVersion {Quote(version)} -ErrorAction Stop");

    /// <summary>Unloads a module; with a version, only that version (another may be the one in use).</summary>
    public static string Unload(string name, string? version) => string.IsNullOrEmpty(version)
        ? $"Remove-Module -Name {Quote(name)} -Force -ErrorAction SilentlyContinue"
        : $"Get-Module -Name {Quote(name)} | Where-Object {{ $_.Version.ToString() -eq {Quote(version)} }} | " +
          "Remove-Module -Force -ErrorAction SilentlyContinue";

    /// <summary>
    /// Prints the directory holding one installed module version (its <c>ModuleBase</c>), narrowed
    /// to the manifest <paramref name="path"/> when the caller knows which copy it means — the
    /// same name and version can be installed in two module directories.
    /// </summary>
    public static string ResolveModuleBase(string userModulesPath, string name, string version, string? path)
    {
        var pathFilter = string.IsNullOrEmpty(path) ? "" : $" -and $_.Path -eq {Quote(path)}";
        return WithUserModulePath(userModulesPath,
            $"Get-Module -ListAvailable -Name {Quote(name)} | Where-Object {{ $_.Version.ToString() -eq {Quote(version)}{pathFilter} }} | " +
            "Select-Object -First 1 -ExpandProperty ModuleBase");
    }

    /// <summary>
    /// PowerShellGet's uninstall, for a module that does NOT live in the user module directory
    /// (see <see cref="UserModuleDirectory"/>). It only knows modules it installed itself.
    /// </summary>
    public static string Uninstall(string name, string? version)
    {
        var versionArg = string.IsNullOrEmpty(version) ? " -AllVersions" : $" -RequiredVersion {Quote(version)}";
        return $"Uninstall-Module -Name {Quote(name)}{versionArg} -Force -ErrorAction Stop";
    }

    /// <summary>
    /// The directory to delete to remove one module version, or null when
    /// <paramref name="moduleBase"/> is not a module the panel may delete by hand.
    ///
    /// <para>
    /// A module the panel installed has no PowerShellGet metadata, so <c>Uninstall-Module</c>
    /// answers "was not installed by using Install-Module" and it could never be removed. What
    /// the panel extracted, the panel deletes — but only exactly
    /// <c>&lt;user modules&gt;/&lt;name&gt;/&lt;version&gt;</c> (or the unversioned
    /// <c>&lt;user modules&gt;/&lt;name&gt;</c> layout), rebuilt here from validated components
    /// rather than trusted from the runspace, and never through a link.
    /// </para>
    /// </summary>
    public static string? UserModuleDirectory(string moduleBase, string userModulesPath, string name, string version)
    {
        if (!IsValidName(name) || !IsValidVersion(version) || name.Contains("..") || version.Contains("..")) return null;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userModulesPath));
        var actual = Path.TrimEndingDirectorySeparator(Path.GetFullPath(moduleBase));
        var moduleDir = Path.Combine(root, name);
        var versionDir = Path.Combine(moduleDir, version);

        string candidate;
        if (string.Equals(actual, versionDir, comparison)) candidate = versionDir;
        else if (string.Equals(actual, moduleDir, comparison)) candidate = moduleDir;
        else return null;

        foreach (var dir in new[] { moduleDir, candidate })
        {
            var info = new DirectoryInfo(dir);
            if (!info.Exists || info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                return null;
        }
        return candidate;
    }

    /// <summary>
    /// Removes a module directory as one step: renamed aside first, then deleted. A module in use
    /// (a loaded binary module's DLL is locked on Windows) fails the RENAME and leaves the module
    /// whole, where deleting in place would have left half of it.
    /// </summary>
    public static void RemoveModuleDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory)!;
        var aside = Path.Combine(parent, $".{Path.GetFileName(directory)}.removing-{Guid.NewGuid():N}");
        Directory.Move(directory, aside);
        try { Directory.Delete(aside, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Out of the module path already, so the module IS removed; the leftover is litter.
            ServerLog.Log($"Module directory cleanup deferred: {ex.GetType().Name}: {ex.Message}");
        }

        // The last version gone leaves an empty <name> directory that lists as nothing.
        try
        {
            if (!Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static string AddToModulePath(string modulesRoot) =>
        $"if (($env:PSModulePath -split [IO.Path]::PathSeparator) -notcontains {Quote(modulesRoot)}) " +
        $"{{ $env:PSModulePath = {Quote(modulesRoot)} + [IO.Path]::PathSeparator + $env:PSModulePath }}";

    /// <summary>Parses the JSON <see cref="ListAvailable"/> printed. A single module prints as an object.</summary>
    public static List<Dictionary<string, object?>> ParseModules(string json)
    {
        var modules = new List<Dictionary<string, object?>>();
        var trimmed = json.Trim();
        if (trimmed.Length == 0 || trimmed == "[]") return modules;

        using var doc = JsonDocument.Parse(trimmed);
        var root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray()) modules.Add(ParseModule(item, false));
        }
        else
        {
            modules.Add(ParseModule(root, false));
        }
        return modules;
    }

    public static Dictionary<string, object?> ParseModule(JsonElement item, bool isLoaded)
    {
        static string[] Split(JsonElement item, string name)
            => item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []
                : [];

        string version = "";
        if (item.TryGetProperty("Version", out var v))
        {
            if (v.ValueKind == JsonValueKind.String)
            {
                version = v.GetString() ?? "";
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                var major = v.TryGetProperty("Major", out var maj) && maj.TryGetInt32(out var mj) ? mj : 0;
                var minor = v.TryGetProperty("Minor", out var min) && min.TryGetInt32(out var mn) ? mn : 0;
                var build = v.TryGetProperty("Build", out var bld) && bld.TryGetInt32(out var bl) ? bl : -1;
                version = build >= 0 ? $"{major}.{minor}.{build}" : $"{major}.{minor}";
            }
        }

        string moduleType = "Script";
        if (item.TryGetProperty("ModuleType", out var mt))
        {
            if (mt.ValueKind == JsonValueKind.String)
            {
                moduleType = mt.GetString() ?? "Script";
            }
            else if (mt.ValueKind == JsonValueKind.Number && mt.TryGetInt32(out var mtn))
            {
                moduleType = mtn switch
                {
                    0 => "Script",
                    1 => "Binary",
                    2 => "Manifest",
                    3 => "Cim",
                    _ => "Script"
                };
            }
        }

        return new Dictionary<string, object?>
        {
            ["name"] = GetString(item, "Name"),
            ["version"] = version,
            ["description"] = GetString(item, "Description"),
            ["author"] = GetString(item, "Author"),
            ["moduleType"] = moduleType,
            ["path"] = GetString(item, "Path"),
            ["isLoaded"] = isLoaded,
            ["exportedCommands"] = Split(item, "ExportedCommands"),
            ["requiredModules"] = Split(item, "RequiredModules"),
            ["compatiblePSEditions"] = Split(item, "CompatiblePSEditions"),
            ["repositorySourceLocation"] = GetString(item, "RepositorySourceLocation")
        };
    }

    private static string? GetString(JsonElement item, string propertyName)
    {
        if (!item.TryGetProperty(propertyName, out var prop)) return null;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString(),
            JsonValueKind.Number => prop.GetRawText(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Null => null,
            _ => prop.GetRawText()
        };
    }
}

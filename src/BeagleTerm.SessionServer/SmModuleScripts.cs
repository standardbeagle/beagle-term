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
    /// Lists every available module as compressed JSON. The user module directory is put on the
    /// search path for the duration of the call only: PSModulePath is process-global (every
    /// session on the daemon shares it), so leaving it changed would leak across sessions.
    /// </summary>
    public static string ListAvailable(string userModulesPath) =>
        $"$__old = $env:PSModulePath; try {{ $env:PSModulePath = {Quote(userModulesPath)} + [IO.Path]::PathSeparator + $env:PSModulePath; " +
        "$mods = Get-Module -ListAvailable | Select-Object Name, @{N='Version';E={$_.Version.ToString()}}, Description, Author, ModuleType, Path, " +
        "@{N='ExportedCommands';E={$_.ExportedCommands.Keys -join ','}}, @{N='RequiredModules';E={$_.RequiredModules.Name -join ','}}, " +
        "@{N='CompatiblePSEditions';E={$_.CompatiblePSEditions -join ','}}, RepositorySourceLocation; " +
        "if ($mods) { $mods | ConvertTo-Json -Depth 2 -Compress } else { '[]' } } finally { $env:PSModulePath = $__old }";

    public const string ListLoaded = "Get-Module | Select-Object -ExpandProperty Name";

    public const string ListInstalledNames = "Get-Module -ListAvailable | Select-Object -ExpandProperty Name -Unique";

    public static string Import(string name, string? version) => string.IsNullOrEmpty(version)
        ? $"Import-Module -Name {Quote(name)} -ErrorAction Stop"
        : $"Import-Module -Name {Quote(name)} -RequiredVersion {Quote(version)} -ErrorAction Stop";

    public static string Update(string name) =>
        $"Update-Module -Name {Quote(name)} -Force -ErrorAction Stop; " +
        $"$m = Get-Module -Name {Quote(name)} -ListAvailable | Select-Object -First 1; if ($m) {{ $m.Version.ToString() }}";

    public static string Unload(string name) =>
        $"Remove-Module -Name {Quote(name)} -Force -ErrorAction SilentlyContinue";

    public static string Uninstall(string name, string? version)
    {
        var versionArg = string.IsNullOrEmpty(version) ? " -AllVersions" : $" -RequiredVersion {Quote(version)}";
        return $"Uninstall-Module -Name {Quote(name)}{versionArg} -Force -ErrorAction Stop";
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

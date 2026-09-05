using System.IO.Compression;
using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

internal sealed class ModuleMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;

    // Shared HttpClient for PowerShell Gallery API calls (avoids socket exhaustion from per-request instances)
    private static readonly HttpClient GalleryHttpClient = new();

    public ModuleMessageHandler(MessageSender sender, SessionManager sessionManager)
    {
        _sender = sender;
        _sessionManager = sessionManager;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("modules:list", HandleModulesListAsync);
        register("modules:import", HandleModuleImportAsync);
        register("modules:install", HandleModuleInstallAsync);
        register("modules:update", HandleModuleUpdateAsync);
        register("modules:remove", HandleModuleRemoveAsync);
        register("modules:search", HandleModuleSearchAsync);
    }

    private async Task HandleModulesListAsync(JsonElement payload)
    {
        var session = _sessionManager.GetOrCreateDefaultSession();
        if (session == null)
        {
            _sender.Send("modules:list:result", new { modules = Array.Empty<object>() });
            return;
        }

        var modules = new List<Dictionary<string, object?>>();

        try
        {
            var userModulesPath = GetUserModulesPath();

            var jsonBuilder = new System.Text.StringBuilder();
            var errorBuilder = new System.Text.StringBuilder();

            var command = $"$env:PSModulePath = '{userModulesPath}' + [IO.Path]::PathSeparator + $env:PSModulePath; $mods = Get-Module -ListAvailable | Select-Object Name, @{{N='Version';E={{$_.Version.ToString()}}}}, Description, Author, ModuleType, Path, @{{N='ExportedCommands';E={{$_.ExportedCommands.Keys -join ','}}}}, @{{N='RequiredModules';E={{$_.RequiredModules.Name -join ','}}}}, @{{N='CompatiblePSEditions';E={{$_.CompatiblePSEditions -join ','}}}}, RepositorySourceLocation; if ($mods) {{ $mods | ConvertTo-Json -Depth 2 -Compress }} else {{ '[]' }}";

            await session.ExecuteAsync(
                command,
                output => jsonBuilder.Append(output.Content),
                _ => { },
                err => errorBuilder.AppendLine(err)
            );

            var jsonStr = jsonBuilder.ToString().Trim();

            if (!string.IsNullOrEmpty(jsonStr) && jsonStr != "[]")
            {
                try
                {
                    using var doc = JsonDocument.Parse(jsonStr);
                    var root = doc.RootElement;

                    var items = root.ValueKind == JsonValueKind.Array
                        ? root.EnumerateArray().ToList()
                        : new List<JsonElement> { root };

                    foreach (var item in items)
                    {
                        modules.Add(ParseModuleFromJson(item, false));
                    }
                }
                catch (JsonException ex)
                {
                    DiagnosticLog.Log($"[ModuleMessageHandler] HandleModulesListAsync failed: {ex}");
                    _sender.Send("modules:list:result", new { modules = Array.Empty<object>(), error = $"Failed to parse module list: {ErrorSanitizer.ForClient(ex)}. Raw: {jsonStr[..Math.Min(200, jsonStr.Length)]}" });
                    return;
                }
            }

            var loadedModuleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var loadedErrorBuilder = new System.Text.StringBuilder();
            await session.ExecuteAsync(
                "Get-Module | Select-Object -ExpandProperty Name",
                output =>
                {
                    var name = output.Content.Trim();
                    if (!string.IsNullOrEmpty(name))
                    {
                        loadedModuleNames.Add(name);
                    }
                },
                _ => { },
                err => loadedErrorBuilder.AppendLine(err)
            );

            var loadedErrors = loadedErrorBuilder.ToString().Trim();
            if (!string.IsNullOrEmpty(loadedErrors))
            {
                DiagnosticLog.Log($"[Modules:List:Loaded] Errors: {loadedErrors}");
            }

            foreach (var mod in modules)
            {
                if (mod.TryGetValue("name", out var nameObj) && nameObj is string name)
                {
                    mod["isLoaded"] = loadedModuleNames.Contains(name);
                }
            }

            _sender.Send("modules:list:result", new { modules });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Modules:List failed: {ex.Message}");
            _sender.Send("modules:list:result", new { modules = Array.Empty<object>(), error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleImportAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        var session = _sessionManager.GetOrCreateDefaultSession();
        if (session == null)
        {
            _sender.Send("modules:import:result", new { name, success = false, error = "No PowerShell session available" });
            return;
        }

        try
        {
            var command = string.IsNullOrEmpty(version)
                ? $"Import-Module -Name '{name}' -ErrorAction Stop"
                : $"Import-Module -Name '{name}' -RequiredVersion '{version}' -ErrorAction Stop";

            string? error = null;
            await session.ExecuteAsync(
                command,
                _ => { },
                _ => { },
                err => error = err
            );

            if (error != null)
            {
                _sender.Send("modules:import:result", new { name, success = false, error });
            }
            else
            {
                _sender.Send("modules:import:result", new { name, success = true });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleImportAsync failed: {ex}");
            _sender.Send("modules:import:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleInstallAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        try
        {
            var (installedVersion, installPath) = await InstallModuleFromGalleryAsync(name, version);

            var session = _sessionManager.GetOrCreateDefaultSession();
            if (session != null)
            {
                var modulesRoot = Path.GetDirectoryName(Path.GetDirectoryName(installPath));
                await session.ExecuteAsync(
                    $"if ($env:PSModulePath -notlike '*{modulesRoot}*') {{ $env:PSModulePath = '{modulesRoot}' + [IO.Path]::PathSeparator + $env:PSModulePath }}",
                    _ => { }, _ => { }, _ => { }
                );
            }

            _sender.Send("modules:install:result", new { name, success = true, installedVersion });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleInstallAsync failed: {ex}");
            _sender.Send("modules:install:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleUpdateAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;

        var session = _sessionManager.GetOrCreateDefaultSession();
        if (session == null)
        {
            _sender.Send("modules:update:result", new { name, success = false, error = "No PowerShell session available" });
            return;
        }

        try
        {
            var command = $"Update-Module -Name '{name}' -Force -ErrorAction Stop; $m = Get-Module -Name '{name}' -ListAvailable | Select-Object -First 1; if ($m) {{ $m.Version.ToString() }}";

            string? newVersion = null;
            string? error = null;

            await session.ExecuteAsync(
                command,
                output =>
                {
                    var v = output.Content.Trim();
                    if (!string.IsNullOrEmpty(v) && !v.Contains("ERROR"))
                    {
                        newVersion = v;
                    }
                },
                _ => { },
                err => error = err
            );

            if (error != null)
            {
                _sender.Send("modules:update:result", new { name, success = false, error });
            }
            else
            {
                _sender.Send("modules:update:result", new { name, success = true, newVersion });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleUpdateAsync failed: {ex}");
            _sender.Send("modules:update:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleRemoveAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        var session = _sessionManager.GetOrCreateDefaultSession();
        if (session == null)
        {
            _sender.Send("modules:remove:result", new { name, success = false, error = "No PowerShell session available" });
            return;
        }

        try
        {
            await session.ExecuteAsync(
                $"Remove-Module -Name '{name}' -Force -ErrorAction SilentlyContinue",
                _ => { },
                _ => { },
                _ => { }
            );

            var versionArg = string.IsNullOrEmpty(version) ? " -AllVersions" : $" -RequiredVersion '{version}'";
            var command = $"Uninstall-Module -Name '{name}'{versionArg} -Force -ErrorAction Stop";

            string? error = null;

            await session.ExecuteAsync(
                command,
                _ => { },
                _ => { },
                err => error = err
            );

            if (error != null)
            {
                _sender.Send("modules:remove:result", new { name, success = false, error });
            }
            else
            {
                _sender.Send("modules:remove:result", new { name, success = true });
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleRemoveAsync failed: {ex}");
            _sender.Send("modules:remove:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleSearchAsync(JsonElement payload)
    {
        var query = payload.GetProperty("query").GetString() ?? "";

        var session = _sessionManager.GetOrCreateDefaultSession();
        if (session == null)
        {
            _sender.Send("modules:search:result", new { results = Array.Empty<object>(), error = "No PowerShell session available" });
            return;
        }

        var results = new List<Dictionary<string, object?>>();

        try
        {
            var installedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await session.ExecuteAsync(
                "Get-Module -ListAvailable | Select-Object -ExpandProperty Name -Unique",
                output =>
                {
                    var name = output.Content.Trim();
                    if (!string.IsNullOrEmpty(name))
                    {
                        installedModules.Add(name);
                    }
                },
                _ => { },
                _ => { }
            );

            var encodedQuery = Uri.EscapeDataString(query);
            var searchUrl = $"https://www.powershellgallery.com/api/v2/Search()?$filter=IsLatestVersion&searchTerm='{encodedQuery}'&$top=50";

            try
            {
                var response = await GalleryHttpClient.GetStringAsync(searchUrl);

                var xmlDoc = System.Xml.Linq.XDocument.Parse(response);
                var atomNs = System.Xml.Linq.XNamespace.Get("http://www.w3.org/2005/Atom");
                var dNs = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/ado/2007/08/dataservices");
                var mNs = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/ado/2007/08/dataservices/metadata");

                var entries = xmlDoc.Descendants(atomNs + "entry");
                foreach (var entry in entries)
                {
                    var properties = entry.Element(mNs + "properties");
                    if (properties == null) continue;

                    var moduleName = properties.Element(dNs + "Id")?.Value ?? "";
                    var downloadCountStr = properties.Element(dNs + "DownloadCount")?.Value;
                    var downloadCount = int.TryParse(downloadCountStr, out var dc) ? dc : 0;

                    results.Add(new Dictionary<string, object?>
                    {
                        ["name"] = moduleName,
                        ["version"] = properties.Element(dNs + "Version")?.Value ?? "",
                        ["description"] = properties.Element(dNs + "Description")?.Value ?? "",
                        ["author"] = properties.Element(dNs + "Authors")?.Value ?? "",
                        ["publishedDate"] = properties.Element(dNs + "Published")?.Value ?? "",
                        ["downloadCount"] = downloadCount,
                        ["isInstalled"] = !string.IsNullOrEmpty(moduleName) && installedModules.Contains(moduleName)
                    });
                }
            }
            catch (HttpRequestException ex)
            {
                DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleSearchAsync failed: {ex}");
                _sender.Send("modules:search:result", new { results = Array.Empty<object>(), error = $"Failed to connect to PowerShell Gallery: {ErrorSanitizer.ForClient(ex)}" });
                return;
            }
            catch (System.Xml.XmlException ex)
            {
                _sender.Send("modules:search:result", new { results = Array.Empty<object>(), error = $"Failed to parse gallery response: {ErrorSanitizer.ForClient(ex)}" });
                return;
            }

            _sender.Send("modules:search:result", new { results });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleSearchAsync failed: {ex}");
            _sender.Send("modules:search:result", new { results = Array.Empty<object>(), error = ErrorSanitizer.ForClient(ex) });
        }
    }

    internal static Dictionary<string, object?> ParseModuleFromJson(JsonElement item, bool isLoaded)
    {
        var exportedCommands = item.TryGetProperty("ExportedCommands", out var ec) && ec.ValueKind == JsonValueKind.String
            ? ec.GetString()?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []
            : Array.Empty<string>();

        var requiredModules = item.TryGetProperty("RequiredModules", out var rm) && rm.ValueKind == JsonValueKind.String
            ? rm.GetString()?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []
            : Array.Empty<string>();

        var compatibleEditions = item.TryGetProperty("CompatiblePSEditions", out var ce) && ce.ValueKind == JsonValueKind.String
            ? ce.GetString()?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? []
            : Array.Empty<string>();

        string version = "";
        if (item.TryGetProperty("Version", out var v))
        {
            if (v.ValueKind == JsonValueKind.String)
            {
                version = v.GetString() ?? "";
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                var major = v.TryGetProperty("Major", out var maj) ? maj.GetInt32() : 0;
                var minor = v.TryGetProperty("Minor", out var min) ? min.GetInt32() : 0;
                var build = v.TryGetProperty("Build", out var bld) ? bld.GetInt32() : -1;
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
            else if (mt.ValueKind == JsonValueKind.Number)
            {
                moduleType = mt.GetInt32() switch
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
            ["name"] = GetJsonString(item, "Name"),
            ["version"] = version,
            ["description"] = GetJsonString(item, "Description"),
            ["author"] = GetJsonString(item, "Author"),
            ["moduleType"] = moduleType,
            ["path"] = GetJsonString(item, "Path"),
            ["isLoaded"] = isLoaded,
            ["exportedCommands"] = exportedCommands,
            ["requiredModules"] = requiredModules,
            ["compatiblePSEditions"] = compatibleEditions,
            ["repositorySourceLocation"] = GetJsonString(item, "RepositorySourceLocation")
        };
    }

    internal static string? GetJsonString(JsonElement item, string propertyName)
    {
        if (!item.TryGetProperty(propertyName, out var prop))
            return null;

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

    private static string GetUserModulesPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(home, "Documents", "PowerShell", "Modules");
        }
        return Path.Combine(home, ".local", "share", "powershell", "Modules");
    }

    private static async Task<(string version, string path)> InstallModuleFromGalleryAsync(string moduleName, string? version = null)
    {
        string downloadUrl;
        string moduleVersion;

        if (string.IsNullOrEmpty(version))
        {
            var infoUrl = $"https://www.powershellgallery.com/api/v2/FindPackagesById()?id='{moduleName}'&$filter=IsLatestVersion";
            var infoResponse = await GalleryHttpClient.GetStringAsync(infoUrl);
            var infoDoc = System.Xml.Linq.XDocument.Parse(infoResponse);

            var atomNs = System.Xml.Linq.XNamespace.Get("http://www.w3.org/2005/Atom");
            var dNs = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/ado/2007/08/dataservices");
            var mNs = System.Xml.Linq.XNamespace.Get("http://schemas.microsoft.com/ado/2007/08/dataservices/metadata");

            var entry = infoDoc.Descendants(atomNs + "entry").FirstOrDefault()
                ?? throw new Exception($"Module '{moduleName}' not found in PowerShell Gallery");

            var content = entry.Element(atomNs + "content");
            downloadUrl = content?.Attribute("src")?.Value
                ?? throw new Exception("Could not find download URL for module");

            var properties = entry.Element(mNs + "properties");
            moduleVersion = properties?.Element(dNs + "Version")?.Value ?? "unknown";
        }
        else
        {
            downloadUrl = $"https://www.powershellgallery.com/api/v2/package/{moduleName}/{version}";
            moduleVersion = version;
        }

        var nupkgBytes = await GalleryHttpClient.GetByteArrayAsync(downloadUrl);

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string modulesPath;
        if (OperatingSystem.IsWindows())
        {
            modulesPath = Path.Combine(home, "Documents", "PowerShell", "Modules");
        }
        else
        {
            modulesPath = Path.Combine(home, ".local", "share", "powershell", "Modules");
        }

        var moduleDir = Path.Combine(modulesPath, moduleName, moduleVersion);
        Directory.CreateDirectory(moduleDir);

        using var zipStream = new MemoryStream(nupkgBytes);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

        foreach (var entry in archive.Entries)
        {
            if (entry.FullName.StartsWith("_rels/") ||
                entry.FullName.StartsWith("package/") ||
                entry.FullName == "[Content_Types].xml" ||
                entry.FullName.EndsWith(".nuspec"))
            {
                continue;
            }

            var destPath = Path.Combine(moduleDir, entry.FullName);

            var destDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
            {
                Directory.CreateDirectory(destDir);
            }

            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            entry.ExtractToFile(destPath, overwrite: true);
        }

        return (moduleVersion, moduleDir);
    }
}

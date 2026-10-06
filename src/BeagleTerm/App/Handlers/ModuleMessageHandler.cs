using System.IO.Compression;
using System.Text.Json;
using BeagleTerm.App.Capabilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The PowerShell Modules panel. List / import / update / remove and the "already installed" mark
/// on a gallery search run on the session manager the request names (<c>sessionManagerId</c>,
/// else the default one), over its host's bridge — the runspace the user's terminal runs on. They
/// used to run on the GUI process's own companion runspace, so an import landed where no command
/// ran, and a WSL/SSH session's modules were never the ones listed. Gallery search and the download
/// half of install are not about a session and stay here.
/// </summary>
internal sealed class ModuleMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManagerBridgeResolver _resolver;

    // Shared HttpClient for PowerShell Gallery API calls (avoids socket exhaustion from per-request instances)
    private static readonly HttpClient GalleryHttpClient = new();

    public ModuleMessageHandler(MessageSender sender, SessionManagerBridgeResolver resolver)
    {
        _sender = sender;
        _resolver = resolver;
    }

    /// <summary>The proxy for the session manager the request names, or its default.</summary>
    private Task<SessionRuntimeProxy> ProxyForAsync(JsonElement payload)
        => _resolver.GetProxyAsync(_resolver.Resolve(RequestIds.From(payload)));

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
        try
        {
            var proxy = await ProxyForAsync(payload);
            var result = await proxy.ListModulesAsync();
            if (result.Value is not { } value)
            {
                _sender.Send("modules:list:result", new { modules = Array.Empty<object>(), error = result.Error });
                return;
            }

            // The daemon already parsed and marked loaded modules; `modules` (and `error` when it
            // could not parse) are forwarded as they came.
            var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(value.GetRawText()) ?? [];
            _sender.Send("modules:list:result", fields);
        }
        catch (InvalidOperationException ex)
        {
            _sender.Send("modules:list:result", new { modules = Array.Empty<object>(), error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModulesListAsync failed: {ex}");
            _sender.Send("modules:list:result", new { modules = Array.Empty<object>(), error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleImportAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        try
        {
            var proxy = await ProxyForAsync(payload);
            var result = await proxy.ImportModuleAsync(name, version);
            SendOperationResult("modules:import:result", name, result);
        }
        catch (InvalidOperationException ex)
        {
            _sender.Send("modules:import:result", new { name, success = false, error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleImportAsync failed: {ex}");
            _sender.Send("modules:import:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleModuleUpdateAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;

        try
        {
            var proxy = await ProxyForAsync(payload);
            var result = await proxy.UpdateModuleAsync(name);
            SendOperationResult("modules:update:result", name, result);
        }
        catch (InvalidOperationException ex)
        {
            _sender.Send("modules:update:result", new { name, success = false, error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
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

        try
        {
            var proxy = await ProxyForAsync(payload);
            var result = await proxy.RemoveModuleAsync(name, version);
            SendOperationResult("modules:remove:result", name, result);
        }
        catch (InvalidOperationException ex)
        {
            _sender.Send("modules:remove:result", new { name, success = false, error = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleRemoveAsync failed: {ex}");
            _sender.Send("modules:remove:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }

    /// <summary>
    /// Forwards a daemon module-operation answer (<c>{ name, success, error?, newVersion? }</c>) as
    /// the panel's result message. An RPC-level failure (no result) is a failed operation with the
    /// reason, never silence.
    /// </summary>
    private void SendOperationResult(string type, string name, SessionRuntimeResult result)
    {
        if (result.Value is not { } value)
        {
            _sender.Send(type, new { name, success = false, error = result.Error });
            return;
        }

        var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(value.GetRawText()) ?? [];
        fields["name"] = name;
        _sender.Send(type, fields);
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

            // Put the module root on the owning session's search path. The download above still
            // lands in THIS machine's user module directory (see InstallModuleFromGalleryAsync);
            // a failure here must not fail an install that succeeded.
            try
            {
                var modulesRoot = Path.GetDirectoryName(Path.GetDirectoryName(installPath));
                if (!string.IsNullOrEmpty(modulesRoot))
                {
                    var proxy = await ProxyForAsync(payload);
                    await proxy.AddModulePathAsync(modulesRoot);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagnosticLog.Log($"[ModuleMessageHandler] could not add install path to the session: {ex.Message}");
            }

            _sender.Send("modules:install:result", new { name, success = true, installedVersion });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleInstallAsync failed: {ex}");
            _sender.Send("modules:install:result", new { name, success = false, error = ErrorSanitizer.ForClient(ex) });
        }
    }



    private async Task HandleModuleSearchAsync(JsonElement payload)
    {
        var query = payload.GetProperty("query").GetString() ?? "";

        var results = new List<Dictionary<string, object?>>();

        try
        {
            // "Installed" means installed on the session the user is in, so ask its host. A
            // session that cannot answer degrades the mark, not the search.
            var installedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var proxy = await ProxyForAsync(payload);
                var installed = await proxy.ListInstalledModuleNamesAsync();
                if (installed.Value is { } installedValue
                    && installedValue.TryGetProperty("names", out var namesEl)
                    && namesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var n in namesEl.EnumerateArray())
                    {
                        if (n.ValueKind == JsonValueKind.String && n.GetString() is { Length: > 0 } installedName)
                            installedModules.Add(installedName);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagnosticLog.Log($"[ModuleMessageHandler] installed-module lookup failed: {ex.Message}");
            }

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

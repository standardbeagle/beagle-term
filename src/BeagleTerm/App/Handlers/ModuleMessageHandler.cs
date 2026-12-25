using BeagleTerm.Pty.Transport;
using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The PowerShell Modules panel. List / import / update / remove / install and the "already
/// installed" mark on a gallery search run on the session manager the request names
/// (<c>sessionManagerId</c>), over its host's bridge — the runspace the user's terminal runs on.
/// They used to run on the GUI process's own companion runspace, so an import landed where no
/// command ran, and a WSL/SSH session's modules were never the ones listed. Gallery search and the
/// DOWNLOAD half of install are not about a session and stay here; the extraction half runs on the
/// owning host (<c>sm.modules.install</c>).
///
/// <para>
/// The read-only requests (list, search) fall back to the default manager when none is named. The
/// ones that change a host (import, update, remove, install) do not: an unnamed request there
/// would uninstall a module from whichever manager happened to register first. Every reply echoes
/// the request's ids and the manager it was answered by, so a panel that has since moved to another
/// session can tell the answer is not about what it now shows.
/// </para>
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
    private Task<SessionRuntimeProxy> ProxyForAsync(RequestIds ids)
        => _resolver.GetProxyAsync(_resolver.Resolve(ids));

    /// <summary>
    /// The proxy for the manager the request NAMES. A request that changes a host must say which
    /// host; there is no default to fall back to.
    /// </summary>
    /// <summary>
    /// <see cref="NamedProxyForAsync"/> for what changes the module folder. The daemon does that work itself, so a session
    /// on another host than its daemon would have its modules installed on, or deleted from, this computer.
    /// </summary>
    private Task<SessionRuntimeProxy> FolderProxyForAsync(RequestIds ids)
    {
        if (ids.RoutingSessionId is { } named) HostWorkUnavailableException.ThrowIfRefused(_resolver.RouteFor(named).Config);
        return NamedProxyForAsync(ids);
    }

    private Task<SessionRuntimeProxy> NamedProxyForAsync(RequestIds ids)
        => ids.RoutingSessionId is { } named
            ? _resolver.GetProxyAsync(named)
            : throw new SessionRuntimeUnavailableException("No session is connected");

    /// <summary>Sends a panel reply carrying the request's ids and the manager that answered.</summary>
    private void Reply(string type, RequestIds ids, string? sessionManagerId, IDictionary<string, object?> fields)
    {
        if (sessionManagerId is not null) fields["sessionManagerId"] = sessionManagerId;
        _sender.ReplyAs(type, ids, fields);
    }

    private void ReplyFailure(string type, RequestIds ids, string name, string? error)
        => Reply(type, ids, ids.RoutingSessionId, new Dictionary<string, object?>
        {
            ["name"] = name, ["success"] = false, ["error"] = error ?? "The operation failed"
        });

    private void ReplyEmptyList(RequestIds ids, string? error)
        => Reply("modules:list:result", ids, _resolver.Resolve(ids), new Dictionary<string, object?>
        {
            ["modules"] = Array.Empty<object>(), ["error"] = error
        });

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
        var ids = RequestIds.From(payload);
        try
        {
            var proxy = await ProxyForAsync(ids);
            var result = await proxy.ListModulesAsync();
            if (result.Value is not { } value)
            {
                ReplyEmptyList(ids, result.Error);
                return;
            }

            // The daemon already parsed and marked loaded modules; `modules` (and `error` when it
            // could not parse) are forwarded as they came.
            var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(value.GetRawText()) ?? [];
            Reply("modules:list:result", ids, proxy.SessionManagerId, fields);
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            ReplyEmptyList(ids, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModulesListAsync failed: {ex}");
            ReplyEmptyList(ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleModuleImportAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        var ids = RequestIds.From(payload);
        try
        {
            var proxy = await NamedProxyForAsync(ids);
            var result = await proxy.ImportModuleAsync(name, version);
            SendOperationResult("modules:import:result", ids, proxy.SessionManagerId, name, result);
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            ReplyFailure("modules:import:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleImportAsync failed: {ex}");
            ReplyFailure("modules:import:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleModuleUpdateAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;

        var ids = RequestIds.From(payload);
        try
        {
            // Update is "install the gallery's latest", through the panel's own installer.
            // It used to be Update-Module, which knows only what Install-Module installed — so
            // it refused every module the panel itself had put there.
            var proxy = await FolderProxyForAsync(ids);
            var installed = await InstalledVersionsAsync(proxy);
            var latest = await ResolveGalleryPackageAsync(name, version: null);
            if (installed.TryGetValue(name, out var have)
                && have.Any(v => ModuleVersionRange.Parse($"[{latest.Version}]").IsSatisfiedBy(v)))
            {
                Reply("modules:update:result", ids, proxy.SessionManagerId, new Dictionary<string, object?>
                {
                    ["name"] = name, ["success"] = true, ["newVersion"] = latest.Version, ["alreadyCurrent"] = true,
                });
                return;
            }

            var outcome = await InstallWithDependenciesAsync(proxy, name, latest.Version, installed);
            Reply("modules:update:result", ids, proxy.SessionManagerId, new Dictionary<string, object?>
            {
                ["name"] = name, ["success"] = outcome.Error is null, ["error"] = outcome.Error,
                ["newVersion"] = outcome.Error is null ? outcome.Version : null,
                ["installedDependencies"] = outcome.Dependencies,
            });
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            ReplyFailure("modules:update:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleUpdateAsync failed: {ex}");
            ReplyFailure("modules:update:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleModuleRemoveAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        var ids = RequestIds.From(payload);
        try
        {
            var path = payload.TryGetProperty("path", out var pathElement) && pathElement.ValueKind == JsonValueKind.String
                ? pathElement.GetString()
                : null;
            var proxy = await FolderProxyForAsync(ids);
            var result = await proxy.RemoveModuleAsync(name, version, path);
            SendOperationResult("modules:remove:result", ids, proxy.SessionManagerId, name, result);
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            ReplyFailure("modules:remove:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleRemoveAsync failed: {ex}");
            ReplyFailure("modules:remove:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// Forwards a daemon module-operation answer (<c>{ name, success, error?, newVersion? }</c>) as
    /// the panel's result message. An RPC-level failure (no result) is a failed operation with the
    /// reason, never silence.
    /// </summary>
    private void SendOperationResult(string type, RequestIds ids, string sessionManagerId, string name,
        SessionRuntimeResult result)
    {
        if (result.Value is not { } value)
        {
            ReplyFailure(type, ids, name, result.Error);
            return;
        }

        var fields = JsonSerializer.Deserialize<Dictionary<string, object?>>(value.GetRawText()) ?? [];
        fields["name"] = name;
        Reply(type, ids, sessionManagerId, fields);
    }

    private async Task HandleModuleInstallAsync(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var version = payload.TryGetProperty("version", out var versionElement)
            ? versionElement.GetString()
            : null;

        var ids = RequestIds.From(payload);
        try
        {
            // Resolve the owning session BEFORE downloading: a request that names no reachable
            // host has nowhere to install to, and must not report anything else.
            var proxy = await FolderProxyForAsync(ids);
            var installed = await InstalledVersionsAsync(proxy);
            var outcome = await InstallWithDependenciesAsync(proxy, name, version, installed);
            Reply("modules:install:result", ids, proxy.SessionManagerId, new Dictionary<string, object?>
            {
                ["name"] = name, ["success"] = outcome.Error is null, ["error"] = outcome.Error,
                ["installedVersion"] = outcome.Error is null ? outcome.Version : null,
                ["installedDependencies"] = outcome.Dependencies,
            });
        }
        catch (SessionRuntimeUnavailableException ex)
        {
            ReplyFailure("modules:install:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleInstallAsync failed: {ex}");
            ReplyFailure("modules:install:result", ids, name, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleModuleSearchAsync(JsonElement payload)
    {
        var query = payload.GetProperty("query").GetString() ?? "";
        var ids = RequestIds.From(payload);
        void ReplySearch(object results, string? error = null)
            => Reply("modules:search:result", ids, _resolver.Resolve(ids),
                new Dictionary<string, object?> { ["results"] = results, ["error"] = error });

        var results = new List<Dictionary<string, object?>>();

        try
        {
            // "Installed" means installed on the session the user is in, so ask its host. A
            // session that cannot answer degrades the mark, not the search.
            var installedModules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var proxy = await ProxyForAsync(ids);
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
                ReplySearch(Array.Empty<object>(), $"Failed to connect to PowerShell Gallery: {ErrorSanitizer.ForClient(ex)}");
                return;
            }
            catch (System.Xml.XmlException ex)
            {
                ReplySearch(Array.Empty<object>(), $"Failed to parse gallery response: {ErrorSanitizer.ForClient(ex)}");
                return;
            }

            ReplySearch(results);
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ModuleMessageHandler] HandleModuleSearchAsync failed: {ex}");
            ReplySearch(Array.Empty<object>(), ErrorSanitizer.ForClient(ex));
        }
    }



    /// <summary>The most packages one install may pull in: the module and its dependency closure.</summary>
    internal const int MaxPackagesPerInstall = 32;

    internal sealed record InstallOutcome(string? Version, IReadOnlyList<string> Dependencies, string? Error);

    /// <summary>
    /// Every installed module version on the session's host, by module name. A host that cannot
    /// answer yields an empty map: dependencies are then installed rather than assumed present.
    /// </summary>
    private static async Task<Dictionary<string, List<string>>> InstalledVersionsAsync(SessionRuntimeProxy proxy)
    {
        var installed = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var result = await proxy.ListInstalledModuleNamesAsync();
        if (result.Value is { } value) AddInstalledVersions(value, installed);
        return installed;
    }

    internal static void AddInstalledVersions(JsonElement reply, Dictionary<string, List<string>> installed)
    {
        if (!reply.TryGetProperty("modules", out var modules) || modules.ValueKind != JsonValueKind.Array) return;
        foreach (var module in modules.EnumerateArray())
        {
            if (module.ValueKind != JsonValueKind.Object
                || !module.TryGetProperty("name", out var n) || n.GetString() is not { Length: > 0 } name
                || !module.TryGetProperty("version", out var v) || v.GetString() is not { } version) continue;
            if (!installed.TryGetValue(name, out var versions)) installed[name] = versions = [];
            versions.Add(version);
        }
    }

    /// <summary>Ends with the running request: closing the panel stops the download and the transfer.</summary>
    internal static Task<InstallOutcome> InstallWithDependenciesAsync(
        SessionRuntimeProxy proxy, string name, string? version, Dictionary<string, List<string>> installed,
        HttpClient? gallery = null, string? downloads = null)
        => InstallWithDependenciesAsync(name, version, installed,
            async (n, v, range) =>
            {
                var (resolved, url) = await ResolveGalleryPackageAsync(n, v, range);
                return (resolved, await ModulePackageInstaller.DownloadAsync(
                    gallery ?? GalleryHttpClient, url, downloads ?? BeagleTermPaths.ModuleDownloadsDirectory, GuiRequestCancellation.Token));
            },
            async (n, v, package) =>
            {
                // Extracted on the session's own host. It used to be extracted HERE and this
                // machine's module path handed to the session, with a failure to register it
                // swallowed — a WSL/SSH session was told "installed" and never received a file.
                var result = await proxy.InstallModuleAsync(n, v, package, GuiRequestCancellation.Token);
                if (result.Value is not { } value) return result.Error ?? "The operation failed";
                if (value.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True) return null;
                return value.TryGetProperty("error", out var e) && e.GetString() is { Length: > 0 } message
                    ? message
                    : "The operation failed";
            });

    /// <summary>
    /// Installs <paramref name="name"/> and, first, every dependency its package declares that the
    /// host does not already satisfy — depth first, so a module is never installed ahead of what
    /// it needs to import. A dependency that fails stops the install and is named in the error;
    /// the ones already installed by then stay (they are valid modules in their own right).
    ///
    /// <para>
    /// Every dependency EDGE is checked against its own range. "Already seen on this install" used
    /// to settle an edge whatever it asked for, so two modules needing <c>Shared [1.0]</c> and
    /// <c>Shared [2.0]</c> produced a successful install holding only the first. What is on the
    /// host — including what this install has put there — either satisfies the edge or another
    /// version is installed beside it, which is what a module directory is laid out for. Only a
    /// module still being installed (a cycle) cannot be answered that way: its version is fixed,
    /// so an edge it does not satisfy is a conflict and is reported as one.
    /// </para>
    /// </summary>
    /// <param name="download">
    /// Fetches a package: the exact version when one is named, else the newest the range allows.
    /// </param>
    internal static async Task<InstallOutcome> InstallWithDependenciesAsync(
        string name, string? version, Dictionary<string, List<string>> installed,
        Func<string, string?, ModuleVersionRange, Task<(string Version, Stream Package)>> download,
        Func<string, string, Stream, Task<string?>> install)
    {
        // Cycle detection only: the modules on the current path, and the version each resolved to.
        var installing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var packages = 0;
        var dependencies = new List<string>();

        async Task<(string? Version, string? Error)> InstallOne(string module, string? wanted, ModuleVersionRange range)
        {
            if (++packages > MaxPackagesPerInstall)
                return (null, $"'{name}' needs more than {MaxPackagesPerInstall} packages; install its dependencies separately");

            string resolved;
            Stream package;
            try
            {
                (resolved, package) = await download(module, wanted, range);
            }
            catch (TimeoutException)
            {
                return (null, $"The download of '{module}' from the PowerShell Gallery stalled; try again");
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null)
            {
                DiagnosticLog.Log($"[ModuleMessageHandler] download of {module} ended: {ex}");
                return (null, $"The connection to the PowerShell Gallery was lost while downloading {module}; try again");
            }
            catch (InvalidDataException ex)
            {
                return (null, ex.Message); // The installer's own fixed words (a full disk, an invalid name).
            }
            await using var _ = package;
            if (!range.IsSatisfiedBy(resolved))
                return (null, $"'{module}' {resolved} is outside the version range required ({range})");

            // Also refuses a package over the install limits, before it is sent anywhere.
            IReadOnlyList<ModuleDependency> needs;
            try { needs = ModulePackageInstaller.ReadDependencies(package); }
            catch (InvalidDataException ex) { return (null, ex.Message); }

            installing[module] = resolved;
            try
            {
                foreach (var dependency in needs)
                {
                    if (installed.TryGetValue(dependency.Name, out var have) && have.Any(dependency.Range.IsSatisfiedBy))
                        continue;

                    if (installing.TryGetValue(dependency.Name, out var pending))
                    {
                        // A cycle back to a module on the way in. Its version is already chosen.
                        if (dependency.Range.IsSatisfiedBy(pending)) continue;
                        return (null, $"'{module}' requires '{dependency.Name}' {dependency.Range}, " +
                            $"but this install is already installing {dependency.Name} {pending}, which depends on it");
                    }

                    var (dependencyVersion, dependencyError) =
                        await InstallOne(dependency.Name, dependency.Range.Exact, dependency.Range);
                    if (dependencyError is not null)
                    {
                        // Named once, at the dependency that failed — not re-wrapped at every level.
                        return (null, dependencyError.StartsWith("Dependency ", StringComparison.Ordinal)
                            ? dependencyError
                            : $"Dependency '{dependency.Name}' could not be installed: {dependencyError}");
                    }
                    dependencies.Add($"{dependency.Name} {dependencyVersion}");
                }
            }
            finally
            {
                installing.Remove(module);
            }

            var error = await install(module, resolved, package);
            if (error is not null) return (null, error);
            if (!installed.TryGetValue(module, out var versions)) installed[module] = versions = [];
            versions.Add(resolved);
            return (resolved, null);
        }

        var (rootVersion, rootError) = await InstallOne(name, version, ModuleVersionRange.Any);
        return new InstallOutcome(rootVersion, dependencies, rootError);
    }

    private static readonly System.Xml.Linq.XNamespace AtomNs = "http://www.w3.org/2005/Atom";
    private static readonly System.Xml.Linq.XNamespace DataNs = "http://schemas.microsoft.com/ado/2007/08/dataservices";
    private static readonly System.Xml.Linq.XNamespace MetadataNs = "http://schemas.microsoft.com/ado/2007/08/dataservices/metadata";

    /// <summary>The most gallery pages read while looking for a version inside a range.</summary>
    internal const int MaxVersionPages = 20;

    /// <summary>
    /// The gallery's download URL for a module version: the one named, else the latest when
    /// <paramref name="range"/> allows it, else the newest listed version the range does allow.
    /// Nothing is downloaded here and nothing is written to this machine.
    /// </summary>
    private static async Task<(string Version, string Url)> ResolveGalleryPackageAsync(
        string moduleName, string? version, ModuleVersionRange? range = null)
    {
        // The name goes into a gallery URL and, on the host, a path; reject it before either.
        ModulePackageInstaller.ValidateComponent(moduleName, "name");
        if (!string.IsNullOrEmpty(version))
        {
            ModulePackageInstaller.ValidateComponent(version, "version");
            return (version, $"https://www.powershellgallery.com/api/v2/package/{moduleName}/{version}");
        }

        var infoUrl = $"https://www.powershellgallery.com/api/v2/FindPackagesById()?id='{moduleName}'&$filter=IsLatestVersion";
        var infoDoc = System.Xml.Linq.XDocument.Parse(await GalleryHttpClient.GetStringAsync(infoUrl, GuiRequestCancellation.Token));

        var latest = ReadGalleryVersions(infoDoc).FirstOrDefault();
        if (latest.Version is null)
        {
            // ArgumentException: about the name the client sent, so its text reaches the panel.
            throw new ArgumentException($"Module '{moduleName}' was not found in the PowerShell Gallery");
        }
        if (range is null || range.IsSatisfiedBy(latest.Version))
            return Validated(latest);

        // The latest is too new (or too old) for what asked: look through every listed version.
        var candidates = new List<(string Version, string Url)>();
        string? page = $"https://www.powershellgallery.com/api/v2/FindPackagesById()?id='{moduleName}'";
        for (var pages = 0; page is not null && pages < MaxVersionPages; pages++)
        {
            var doc = System.Xml.Linq.XDocument.Parse(await GalleryHttpClient.GetStringAsync(page, GuiRequestCancellation.Token));
            candidates.AddRange(ReadGalleryVersions(doc));
            page = NextGalleryPage(doc);
        }

        return SelectVersion(candidates, range) is { } match
            ? Validated(match)
            : throw new ArgumentException(
                $"No version of '{moduleName}' in the PowerShell Gallery is inside the required range ({range})");

        static (string Version, string Url) Validated((string Version, string Url) package)
        {
            // The gallery chose this version; it becomes a path component on the host.
            ModulePackageInstaller.ValidateComponent(package.Version, "version");
            return package;
        }
    }

    /// <summary>
    /// The listed, released versions in one gallery feed page, with their download URLs. Unlisted
    /// versions (the gallery dates them 1900) and prereleases are left out: neither is what a
    /// dependency range means.
    /// </summary>
    internal static IEnumerable<(string Version, string Url)> ReadGalleryVersions(System.Xml.Linq.XDocument feed)
    {
        foreach (var entry in feed.Descendants(AtomNs + "entry"))
        {
            var properties = entry.Element(MetadataNs + "properties");
            var version = properties?.Element(DataNs + "Version")?.Value;
            var url = entry.Element(AtomNs + "content")?.Attribute("src")?.Value;
            if (string.IsNullOrEmpty(version) || string.IsNullOrEmpty(url)) continue;
            if (properties?.Element(DataNs + "IsPrerelease")?.Value == "true") continue;
            if (properties?.Element(DataNs + "Published")?.Value is { } published
                && published.StartsWith("1900-", StringComparison.Ordinal)) continue;
            yield return (version, url);
        }
    }

    /// <summary>The feed's next page, when it has one and it is still the gallery's.</summary>
    internal static string? NextGalleryPage(System.Xml.Linq.XDocument feed)
    {
        var next = feed.Root?.Elements(AtomNs + "link")
            .FirstOrDefault(l => l.Attribute("rel")?.Value == "next")?.Attribute("href")?.Value;
        return next is not null
               && Uri.TryCreate(next, UriKind.Absolute, out var uri)
               && uri.Scheme == Uri.UriSchemeHttps
               && uri.Host.Equals("www.powershellgallery.com", StringComparison.OrdinalIgnoreCase)
            ? next
            : null;
    }

    /// <summary>The newest of <paramref name="candidates"/> that <paramref name="range"/> allows.</summary>
    internal static (string Version, string Url)? SelectVersion(
        IEnumerable<(string Version, string Url)> candidates, ModuleVersionRange range)
    {
        (string Version, string Url)? best = null;
        Version? bestVersion = null;
        foreach (var candidate in candidates)
        {
            if (!range.IsSatisfiedBy(candidate.Version)) continue;
            var parsed = ModuleVersionRange.ParseVersion(candidate.Version)!;
            if (bestVersion is not null && parsed <= bestVersion) continue;
            best = candidate;
            bestVersion = parsed;
        }
        return best;
    }
}

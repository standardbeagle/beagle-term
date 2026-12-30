namespace BeagleTerm.Plugins;

/// <summary>
/// Discovers, loads, and manages plugins from ~/.beagleterm/plugins/.
/// Serves plugin assets for the frontend to load widget JS bundles.
/// </summary>
public sealed class PluginService
{
    private readonly string _pluginsDir;
    private readonly string _configPath;
    private Dictionary<string, PluginManifest> _plugins = new();

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".js"] = "application/javascript",
        [".mjs"] = "application/javascript",
        [".css"] = "text/css",
        [".html"] = "text/html",
        [".json"] = "application/json",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
    };

    public PluginService()
    {
        var settings = Utilities.PathSettings.Current;
        _pluginsDir = Utilities.BeagleTermPaths.PluginsDirectory(settings);
        _configPath = Utilities.BeagleTermPaths.PluginsConfigPath(settings);
    }

    /// <summary>Test seam: scan an explicit directory instead of the user's profile.</summary>
    internal PluginService(string pluginsDir, string configPath)
    {
        _pluginsDir = pluginsDir;
        _configPath = configPath;
    }

    public void ScanPlugins()
    {
        var discovered = new Dictionary<string, PluginManifest>();

        if (!System.IO.Directory.Exists(_pluginsDir))
        {
            _plugins = discovered;
            return;
        }

        var disabledPlugins = LoadDisabledSet();

        foreach (var dir in System.IO.Directory.GetDirectories(_pluginsDir))
        {
            var manifestPath = Path.Combine(dir, "manifest.kdl");
            if (!File.Exists(manifestPath))
                continue;

            try
            {
                var content = File.ReadAllText(manifestPath);
                var manifest = KdlManifestParser.Parse(content, dir);

                if (disabledPlugins.Contains(manifest.Name))
                    manifest.Enabled = false;

                discovered[manifest.Name] = manifest;
            }
            catch (Exception ex)
            {
                BeagleTerm.App.DiagnosticLog.Log(
                    $"Failed to load plugin from {dir}: {ex.Message}");
            }
        }

        _plugins = discovered;
    }

    public IReadOnlyList<PluginManifest> GetPlugins()
    {
        return _plugins.Values.ToList();
    }

    public PluginManifest? GetPlugin(string name)
    {
        return _plugins.TryGetValue(name, out var manifest) ? manifest : null;
    }

    /// <summary>False when no plugin has this name. Throws, with the plugin as it was, when the choice could not be saved.</summary>
    public bool EnablePlugin(string name) => SetEnabled(name, true);

    /// <inheritdoc cref="EnablePlugin"/>
    public bool DisablePlugin(string name) => SetEnabled(name, false);

    private bool SetEnabled(string name, bool enabled)
    {
        if (!_plugins.TryGetValue(name, out var manifest))
            return false;

        var before = manifest.Enabled;
        manifest.Enabled = enabled;
        try
        {
            PersistDisabledSet();
        }
        catch
        {
            manifest.Enabled = before;
            throw;
        }
        return true;
    }

    public void RefreshPlugins()
    {
        ScanPlugins();
    }

    /// <summary>
    /// Resolve and read a plugin asset file. Returns null if the plugin is disabled
    /// (its files run on the page's own origin), if it or the asset does not exist, or if the path attempts directory traversal.
    /// </summary>
    public (byte[] content, string contentType)? GetPluginAsset(string pluginName, string assetPath)
    {
        if (!_plugins.TryGetValue(pluginName, out var manifest) || !manifest.Enabled)
            return null;

        // Normalize and validate the path to prevent directory traversal
        var fullPath = Path.GetFullPath(Path.Combine(manifest.Directory, assetPath));
        var pluginRoot = Path.GetFullPath(manifest.Directory);

        if (!fullPath.StartsWith(pluginRoot + Path.DirectorySeparatorChar) &&
            fullPath != pluginRoot)
        {
            return null;
        }

        if (!File.Exists(fullPath))
            return null;

        var ext = Path.GetExtension(fullPath);
        var contentType = ContentTypes.TryGetValue(ext, out var ct)
            ? ct
            : "application/octet-stream";

        return (File.ReadAllBytes(fullPath), contentType);
    }

    /// <summary>
    /// Load the set of disabled plugin names from the config file.
    /// File format: one KDL node per disabled plugin.
    /// <code>
    /// disabled "plugin-name"
    /// disabled "other-plugin"
    /// </code>
    /// </summary>
    private HashSet<string> LoadDisabledSet()
    {
        var disabled = new HashSet<string>();

        if (!File.Exists(_configPath))
            return disabled;

        try
        {
            foreach (var line in File.ReadLines(_configPath))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith("disabled ", StringComparison.Ordinal))
                {
                    var rest = trimmed["disabled ".Length..].Trim();
                    if (rest.Length >= 2 && rest[0] == '"' && rest[^1] == '"')
                    {
                        disabled.Add(rest[1..^1]);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            BeagleTerm.App.DiagnosticLog.Log(
                $"Failed to read plugin config: {ex.Message}");
        }

        return disabled;
    }

    /// <summary>
    /// Persist the current set of disabled plugins to the config file.
    /// </summary>
    private void PersistDisabledSet()
    {
        var configDir = Path.GetDirectoryName(_configPath)!;
        if (!System.IO.Directory.Exists(configDir))
            System.IO.Directory.CreateDirectory(configDir);

        var lines = _plugins.Values
            .Where(p => !p.Enabled)
            .Select(p => $"disabled \"{p.Name}\"")
            .ToList();

        File.WriteAllLines(_configPath, lines);
    }
}

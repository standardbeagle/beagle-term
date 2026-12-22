using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.UiActions;

/// <summary>
/// The installed actions on disk: one <c>&lt;id&gt;.json</c> each in <c>&lt;plugins&gt;/actions</c>
/// (<see cref="BeagleTerm.Utilities.BeagleTermPaths.ActionsDirectory"/>), and a hidden bundled action as a file that says
/// only <c>{"id", "hidden": true}</c>. A write stages the whole file and renames it over the old one, so a crash leaves
/// the old file or the new one; it is refused (never half-done) when the disk is low. A file that cannot be read or does
/// not hold to the rules is skipped and logged, never half-applied.
/// </summary>
internal sealed class UiActionFiles
{
    private readonly string _dir;
    private readonly DiskSpaceGuard? _space;
    private readonly Action<string> _log;

    internal UiActionFiles(string directory, Action<string>? log = null, DiskSpaceGuard? space = null)
    {
        _dir = directory;
        _log = log ?? (m => ServerLog.Log(m));
        _space = space;
    }

    internal string Directory => _dir;

    internal sealed record Loaded(IReadOnlyList<(UiActionSpec Spec, string? InstalledBy)> Installed, IReadOnlySet<string> Hidden);

    internal Loaded Load()
    {
        var installed = new List<(UiActionSpec, string?)>();
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if (!System.IO.Directory.Exists(_dir)) return new(installed, hidden);
        string[] files;
        try { files = System.IO.Directory.GetFiles(_dir, "*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"ui actions: {_dir} could not be listed ({ex.GetType().Name})");
            return new(installed, hidden);
        }
        Array.Sort(files, StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (installed.Count >= UiActionRules.MaxInstalled)
            {
                _log($"ui actions: more than {UiActionRules.MaxInstalled} installed; {Path.GetFileName(file)} and later skipped");
                break;
            }
            try
            {
                var info = new FileInfo(file);
                if (info.LinkTarget is not null || info.Length > UiActionRules.MaxInstalledFileBytes)
                {
                    _log($"ui actions: {info.Name} skipped (a link, or over {UiActionRules.MaxInstalledFileBytes} bytes)");
                    continue;
                }
                using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                var root = doc.RootElement;
                var id = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                if (!UiActionText.IsValidId(id) || !string.Equals(id + ".json", Path.GetFileName(file), StringComparison.Ordinal))
                {
                    _log($"ui actions: {Path.GetFileName(file)} skipped (its id must match its file name)");
                    continue;
                }
                if (root.TryGetProperty("hidden", out var h) && h.ValueKind == JsonValueKind.True)
                {
                    hidden.Add(id!);
                    continue;
                }
                if (UiActionText.Parse(root, out var bad) is not { } spec)
                {
                    _log($"ui actions: {Path.GetFileName(file)} skipped ({bad!.Field}: {bad.Message})");
                    continue;
                }
                var by = root.TryGetProperty("installedBy", out var b) && b.ValueKind == JsonValueKind.String
                    ? UiActionText.OneLine(b.GetString(), 80) : null;
                installed.Add((spec, by));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                _log($"ui actions: {Path.GetFileName(file)} skipped ({ex.GetType().Name})");
            }
        }
        return new(installed, hidden);
    }

    /// <summary>Writes an installed action; false (logged) when it could not be written whole.</summary>
    internal bool Save(UiActionSpec spec, string? installedBy) => Write(spec.Id, new
    {
        version = 1,
        id = spec.Id,
        title = spec.Title,
        description = spec.Description,
        targets = spec.Targets,
        when = spec.When,
        command = spec.Command,
        installedBy,
        installedAt = DateTime.UtcNow.ToString("O"),
    });

    /// <summary>Records that a bundled action is hidden.</summary>
    internal bool SaveHidden(string id) => Write(id, new { version = 1, id, hidden = true });

    /// <summary>Removes an installed action's (or a hidden marker's) file; true when it is gone.</summary>
    internal bool Delete(string id)
    {
        var path = PathOf(id);
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"ui actions: {id}.json could not be removed ({ex.GetType().Name})");
            return false;
        }
    }

    private string PathOf(string id) => Path.Combine(_dir, id + ".json");

    private bool Write(string id, object content)
    {
        if (_space?.IsLow == true)
        {
            _log($"ui actions: {id}.json not written: the disk is low");
            return false;
        }
        var path = PathOf(id);
        var stage = path + "." + Environment.ProcessId + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(_dir);
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(content, new JsonSerializerOptions { WriteIndented = true }));
            if (bytes.Length > UiActionRules.MaxInstalledFileBytes)
            {
                _log($"ui actions: {id}.json not written: over {UiActionRules.MaxInstalledFileBytes} bytes");
                return false;
            }
            using (var fs = new FileStream(stage, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes);
                fs.Flush(flushToDisk: true);
            }
            File.Move(stage, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log($"ui actions: {id}.json not written ({ex.GetType().Name})");
            try { if (File.Exists(stage)) File.Delete(stage); } catch (Exception) { /* the stage is ours; a leftover is named for this process */ }
            return false;
        }
    }
}

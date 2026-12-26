using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.App;

/// <summary>
/// The computers where the user allows Windows' own compiler to make the helper a terminal needs there
/// (docs/features/remote-terminals.md). Asked once per computer; a file that can't be read counts as no, so the question comes again.
/// </summary>
internal sealed class RemoteCompileConsent(string path)
{
    public const string FileName = "remote-terminals.json";

    private readonly object _lock = new();

    public static RemoteCompileConsent ForThisUser() => new(Path.Combine(
        BeagleTermPaths.StateDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current), FileName));

    /// <summary>Read each time: another window may have asked meanwhile.</summary>
    public bool Has(string computer) => Read().Contains(computer);

    /// <summary>Throws when it can't be saved: nothing is allowed then.</summary>
    public void Allow(string computer)
    {
        lock (_lock)
        {
            var allowed = Read();
            if (!allowed.Add(computer)) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new { mayCompile = allowed.Order(StringComparer.OrdinalIgnoreCase) }));
                File.Move(temp, path, overwrite: true);
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
    }

    private HashSet<string> Read()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return allowed;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mayCompile", out var names) && names.ValueKind == JsonValueKind.Array)
                allowed.UnionWith(names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[RemoteCompileConsent] could not read it, so the user is asked again: {ex.GetType().Name}");
        }
        return allowed;
    }
}

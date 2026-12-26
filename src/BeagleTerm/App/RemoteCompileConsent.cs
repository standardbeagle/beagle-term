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

    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    public static RemoteCompileConsent ForThisUser() => new(Path.Combine(
        BeagleTermPaths.StateDirectoryFor(BeagleTermPaths.InstanceName, PathSettings.Current), FileName));

    /// <summary>Read each time: another window may have asked meanwhile.</summary>
    public bool Has(string computer)
    {
        try { return Read().Contains(computer); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[RemoteCompileConsent] could not read it, so the user is asked again: {ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Throws when it can't be saved, or what is there can't be read for a moment (it would be lost): nothing is allowed then.
    /// </summary>
    public async Task AllowAsync(string computer)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var held = await HoldLockAsync(); // another window's answer must not be written over
        var allowed = Read();
        if (!allowed.Add(computer)) return;
        await AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(new { mayCompile = allowed.Order(StringComparer.OrdinalIgnoreCase) }));
    }

    private async Task<FileStream> HoldLockAsync()
    {
        var since = TimeProvider.System.GetTimestamp();
        while (true)
        {
            try { return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (TimeProvider.System.GetElapsedTime(since) < LockWait) { await Task.Delay(50); }
        }
    }

    /// <summary>A file with no list in it holds nothing to keep; one that can't be read throws.</summary>
    private HashSet<string> Read()
    {
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(path)) return allowed;
            // Shared with a window that replaces it now: a reader must not make its save fail.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(file);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("mayCompile", out var names) && names.ValueKind == JsonValueKind.Array)
                allowed.UnionWith(names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) // the latter: half a surrogate pair in a name
        {
            DiagnosticLog.Log($"[RemoteCompileConsent] not a list of computers, so the user is asked again: {ex.GetType().Name}");
        }
        return allowed;
    }
}

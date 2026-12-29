using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Has Claude Code trust one worktree this server made, so that its agent does not begin at "Trust this repository?"
/// (docs/design/backlog/DESIGN.md §5.5). Claude has no option for it; its documentation names the record,
/// <c>projects["&lt;path&gt;"].hasTrustDialogAccepted</c> in <c>.claude.json</c>. That of a worktree covers the worktree alone:
/// the checkout it was made from is asked about as before (2.1.358).
///
/// <para>
/// Running sessions write the same file, each under a lock and from what it reads there then. So does this: under Claude's own
/// lock (the folder <c>.claude.json.lock</c>), it changes that one value and leaves whatever else it finds.
/// </para>
/// </summary>
internal static class ClaudeWorktreeTrust
{
    /// <summary>Claude's own time: a lock nobody has touched for this long was left behind.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
    /// <summary>Longer than a lock left behind lasts. After it the agent starts all the same, and asks.</summary>
    private static readonly TimeSpan WaitAtMost = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LookAgain = TimeSpan.FromMilliseconds(50);
    private const long MaxBytes = 64 * 1024 * 1024;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <param name="account">The config folder claude is started with (<see cref="ClaudeConversationAccount"/>); null: this server's own, "" the default one.</param>
    public static string ConfigFile(string? account)
    {
        var folder = account ?? Environment.GetEnvironmentVariable(ClaudeConversationAccount.Variable);
        return Path.Combine(string.IsNullOrEmpty(folder) ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : folder, ".claude.json");
    }

    /// <summary>
    /// Records that <paramref name="worktree"/> is trusted. False when that could not be done; the file is then as it was, and
    /// Claude asks. A file that is not there is not made: without one Claude has not been set up, and asks more than this.
    /// </summary>
    public static async Task<bool> TrustAsync(string configFile, string worktree, CancellationToken ct, TimeSpan? waitAtMost = null)
    {
        try
        {
            var held = await LockAsync(configFile + ".lock", waitAtMost ?? WaitAtMost, ct).ConfigureAwait(false);
            if (held is null)
            {
                ServerLog.Log("backlog: claude's settings stayed locked; it will ask whether to trust the worktree");
                return false;
            }
            using (held)
            {
                // Only now: while another writer replaces it, the file can be gone for a moment (Windows).
                if (!File.Exists(configFile)) return false;
                if (new FileInfo(configFile).Length > MaxBytes) return false;
                if (JsonNode.Parse(SharedFile.ReadAllText(configFile)) is not JsonObject config) return false;
                if (config["projects"] is not JsonObject projects)
                {
                    if (config["projects"] is not null) return false;
                    config["projects"] = projects = [];
                }
                var key = OperatingSystem.IsWindows() ? worktree.Replace('\\', '/') : worktree;
                if (projects[key] is not JsonObject project)
                {
                    if (projects[key] is not null) return false;
                    projects[key] = project = [];
                }
                if (project["hasTrustDialogAccepted"] is JsonValue v && v.TryGetValue(out bool already) && already) return true;
                project["hasTrustDialogAccepted"] = true;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(config, Json);
                await AtomicFile.WriteAsync(configFile, async (stream, token) => await stream.WriteAsync(bytes, token).ConfigureAwait(false),
                    // A host that stood still this long may have lost the lock to another writer, whose change this would undo.
                    beforeReplace: _ => held.IsStale ? throw new IOException("the lock was held too long") : Task.CompletedTask, ct).ConfigureAwait(false);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException)
        {
            // Not its message: that can quote the file, which holds the account's details.
            ServerLog.Log($"backlog: claude's trust of a worktree was not recorded ({ex.GetType().Name}); it will ask");
            return false;
        }
    }

    private static async Task<HeldLock?> LockAsync(string path, TimeSpan waitAtMost, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (TryMakeFolder(path)) return new HeldLock(path);
            if (IsLeftBehind(path)) Remove(path);
            if (waited.Elapsed >= waitAtMost) return null;
            await Task.Delay(LookAgain, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Its holder touches it every few seconds while it lives. Looked at once: one that is gone has the time 1601, and taken for
    /// an old one, the lock the next writer has just made would be removed.
    /// </summary>
    internal static bool IsLeftBehind(string path)
    {
        var touched = Directory.GetLastWriteTimeUtc(path);
        return touched.Year > 1601 && DateTime.UtcNow - touched > StaleAfter;
    }

    private sealed class HeldLock(string path) : IDisposable
    {
        private readonly Stopwatch _since = Stopwatch.StartNew();
        /// <summary>Well before another writer would take it.</summary>
        public bool IsStale => _since.Elapsed > StaleAfter / 2;
        public void Dispose()
        {
            if (!IsStale) Remove(path);
        }
    }

    private static void Remove(string path)
    {
        try { Directory.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* gone, or another's by now */ }
    }

    /// <summary>Makes the folder, or false when it is there: <c>Directory.CreateDirectory</c> does not tell the two apart.</summary>
    private static bool TryMakeFolder(string path)
    {
        const int exists = 17, alreadyExists = 183, accessDenied = 5; // EEXIST; Windows, the last while a deleted one is still open
        if (OperatingSystem.IsWindows() ? CreateDirectoryW(path, 0) : mkdir(path, Convert.ToUInt32("755", 8)) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        if (OperatingSystem.IsWindows() ? error is alreadyExists or accessDenied : error == exists) return false;
        throw new IOException($"The lock could not be made ({error})");
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint security);
}

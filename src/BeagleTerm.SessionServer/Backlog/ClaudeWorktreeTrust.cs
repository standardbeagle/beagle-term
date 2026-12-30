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
        var outcome = await EditAsync(configFile, config => Trust(config, worktree), ct, waitAtMost).ConfigureAwait(false);
        if (outcome is Edit.Locked or Edit.Failed)
            ServerLog.Log($"backlog: claude's trust of a worktree was not recorded ({outcome}); it will ask");
        return outcome == Edit.Done;
    }

    /// <summary>What became of a change of Claude's file. Only after <see cref="Done"/> does it say what was wanted.</summary>
    internal enum Edit
    {
        Done,
        /// <summary>Others held its lock all the while.</summary>
        Locked,
        Missing,
        /// <summary>It does not look like the file this knows, or whoever changes it refused.</summary>
        Refused,
        Failed,
    }

    /// <summary>
    /// Changes the file as a running Claude does: under its lock, from what it says there then, replaced whole.
    /// <paramref name="change"/> says whether it changed something; null leaves the file as it is and is <see cref="Edit.Refused"/>.
    /// </summary>
    /// <param name="keepToOwner">Only its owner may read the file from now on, and one that is not there is made.</param>
    internal static async Task<Edit> EditAsync(string configFile, Func<JsonObject, bool?> change, CancellationToken ct, TimeSpan? waitAtMost = null, bool keepToOwner = false)
    {
        try
        {
            using var held = await LockAsync(configFile + ".lock", waitAtMost ?? WaitAtMost, ct).ConfigureAwait(false);
            if (held is null) return Edit.Locked;
            // Only now: while another writer replaces it, the file can be gone for a moment (Windows).
            var there = File.Exists(configFile);
            if (!there && !keepToOwner) return Edit.Missing;
            if ((there ? Read(configFile) : []) is not { } config || change(config) is not { } changed) return Edit.Refused;
            if (!changed) return Edit.Done;
            if (keepToOwner) KeepToOwner(configFile, there);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(config, Json);
            await AtomicFile.WriteAsync(configFile, async (stream, token) => await stream.WriteAsync(bytes, token).ConfigureAwait(false),
                // A host that stood still this long may have lost the lock to another writer, whose change this would undo.
                beforeReplace: _ => held.IsStale ? throw new IOException("the lock was held too long") : Task.CompletedTask, ct).ConfigureAwait(false);
            return Edit.Done;
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            // Not its message: that can quote the file, which holds the account's details.
            ServerLog.Log($"backlog: claude's settings could not be changed ({ex.GetType().Name})");
            return Edit.Failed;
        }
    }

    /// <summary>What replaces the file keeps the mode it has. Under its lock.</summary>
    private static void KeepToOwner(string configFile, bool there)
    {
        const UnixFileMode ownersAlone = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        if (there)
        {
            if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(configFile) != ownersAlone) File.SetUnixFileMode(configFile, ownersAlone);
            return;
        }
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = ownersAlone;
        using var made = new FileStream(configFile, options);
        made.Write("{}"u8);
    }

    /// <summary>The file's object; null when it is another kind of file. Throws what <see cref="IsUnreadable"/> names.</summary>
    internal static JsonObject? Read(string configFile) =>
        new FileInfo(configFile).Length > MaxBytes ? null : JsonNode.Parse(SharedFile.ReadAllText(configFile)) as JsonObject;

    internal static bool IsUnreadable(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException;

    /// <summary>Has <paramref name="config"/> trust the folder: whether that changed it, or null when it is not laid out as known.</summary>
    internal static bool? Trust(JsonObject config, string folder)
    {
        if (config["projects"] is not JsonObject projects)
        {
            if (config["projects"] is not null) return null;
            config["projects"] = projects = [];
        }
        var key = KeyOf(folder);
        if (projects[key] is not JsonObject project)
        {
            if (projects[key] is not null) return null;
            projects[key] = project = [];
        }
        if (IsYes(project["hasTrustDialogAccepted"])) return false;
        project["hasTrustDialogAccepted"] = true;
        return true;
    }

    /// <summary>A folder as Claude names it in the file.</summary>
    internal static string KeyOf(string folder) => OperatingSystem.IsWindows() ? folder.Replace('\\', '/') : folder;

    internal static bool IsYes(JsonNode? value) => value is JsonValue v && v.TryGetValue(out bool yes) && yes;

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

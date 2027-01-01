using System.Collections.Concurrent;
using System.IO.Enumeration;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.HostDuties;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>What the clean-up makes of a merged branch. <c>Due</c>: it goes. <c>Unproven</c>: whether it may go can't be told, so it stays, and that is BeagleTerm's fault, not a question for the user.</summary>
internal enum MergedVerdict { Due, Stays, Unproven }

/// <summary>Whether a merged branch is one that goes by itself, as far as whoever made it says.</summary>
internal sealed record BranchClaim(MergedVerdict Verdict, string Why)
{
    public static readonly BranchClaim Ended = new(MergedVerdict.Due, "its work is merged and its item is over");

    /// <summary>When it was put down whose the branch is: a branch of that name made later is another one. Null: its name says whose it is.</summary>
    public DateTimeOffset? PutDown { get; init; }
    /// <summary>The same of its worktree; null: nothing was put down.</summary>
    public DateTimeOffset? FolderPutDown { get; init; }
    /// <summary>The folders its items had: one of these is theirs without a record.</summary>
    public IReadOnlyList<string> Folders { get; init; } = [];
    /// <summary>Keeps its items from going on while it is removed; null from it: one has just done so. Null: nobody could.</summary>
    public Func<IDisposable?>? Hold { get; init; }
    /// <summary>Its owner may be there still: as long as nothing was committed on it, it is not merged but new.</summary>
    public bool MustHoldWork { get; init; }
}

/// <summary>A merged branch, and what the clean-up makes of it.</summary>
internal sealed record MergedFinding(string Project, string Repository, string Branch, string Tip, string? Worktree, MergedVerdict Verdict, string Why)
{
    /// <inheritdoc cref="BranchClaim.Hold"/>
    public Func<IDisposable?>? Hold { get; init; }
}

/// <summary>
/// The host duty that removes a worktree, its branch and the branch's copy on the remote once the work is merged and whoever it was made
/// for is over (docs/features/merged-cleanup.md; statewalk model <c>merged-cleanup</c>). <see cref="BranchLedger"/> finds the branches and
/// removes them, at each look the backlog has it make; here are the switch, the limit, what was found, and what in a folder makes it stay.
/// </summary>
internal sealed class MergedCleanup : IDisposable
{
    internal const string EnvVar = "BEAGLE_MERGED_CLEANUP";
    internal const int DefaultLimit = 20, MostLimit = 500, MaxKeepFiles = 200, MaxPattern = 200;
    /// <summary>How long what was found of branches that stay holds while nothing about them changes: looking into folders costs more than looking at branches.</summary>
    internal static readonly TimeSpan FindingHolds = TimeSpan.FromMinutes(10);

    /// <summary>Names of files with keys, passwords or data in them: git ignores them, so no commit has them.</summary>
    internal static readonly IReadOnlyList<string> DefaultKeepFiles =
    [
        ".env*", "*.env", ".dev.vars*", ".npmrc", ".netrc", ".pgpass", ".pypirc", "id_rsa*", "id_ed25519*", "id_ecdsa*", "id_dsa*",
        "*.pem", "*.key", "*.p12", "*.pfx", "*.jks", "*.keystore", "*.kdbx", "*.ppk", "*.kubeconfig",
        "*credential*.json", "*secret*.json", "*token*.json", "appsettings.*.json", "*.local.json",
        "*.db", "*.db3", "*.sqlite", "*.sqlite3", "*.mdb", "*.mdf", "*.ldf", "*.duckdb", "*.rdb", "*.realm", "*.dump", "*.sql", "*.bak",
    ];

    /// <summary>Folders a package tool fills: what looks like a key in them came with a package.</summary>
    private static readonly HashSet<string> Packages = new(["node_modules", "__pycache__", ".venv", "venv"], StringComparer.OrdinalIgnoreCase);

    /// <summary>What git keeps in a worktree's own folder while something is half done there.</summary>
    private static readonly string[] HalfDone = ["rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "BISECT_LOG", "sequencer"];

    private readonly HostDuty _duty;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, IReadOnlyList<MergedFinding>> _found = new(StringComparer.Ordinal);
    /// <summary>By project: the merged branches as they were last gone through, and when.</summary>
    private readonly ConcurrentDictionary<string, (string Branches, DateTimeOffset At)> _gone = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _flagged = new(StringComparer.Ordinal);
    private volatile int _limit;
    private volatile IReadOnlyList<string> _keepFiles;
    private int _room;

    /// <param name="settingsPath">Null keeps the settings in memory only, as in a test.</param>
    public MergedCleanup(string? settingsPath = null, TimeProvider? time = null, string? envMode = null, Func<bool>? settled = null)
    {
        _time = time ?? TimeProvider.System;
        _duty = new HostDuty("merged", HostDutyMode.Auto, envMode, settingsPath, _time, settled) { AddSettings = Save };
        _limit = _duty.Saved.TryGetProperty("limit", out var saved) && saved.ValueKind == JsonValueKind.Number && saved.TryGetInt32(out var limit)
            && limit is >= 1 and <= MostLimit ? limit : DefaultLimit;
        _keepFiles = _duty.Saved.TryGetProperty("keepFiles", out var names) && names.ValueKind == JsonValueKind.Array
            ? [.. names.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!)] : DefaultKeepFiles;
        _room = _limit;
    }

    private void Save(JsonObject settings)
    {
        settings["limit"] = _limit;
        if (!ReferenceEquals(_keepFiles, DefaultKeepFiles)) settings["keepFiles"] = new JsonArray([.. _keepFiles.Select(k => (JsonNode)k)]);
    }

    /// <summary>Told once of each thing that can't be proven, for the state review: its path, and why.</summary>
    public Action<string, string>? Unproven { get; set; }

    /// <summary>Whether a process has a folder, or something in it, open; an <see cref="IOException"/> when that can't be told. Null: this host can't be asked.</summary>
    public Func<string, bool>? HeldOpen { get; init; }

    public HostDutyMode Mode => _duty.Mode;
    public bool PinnedByEnvironment => _duty.PinnedByEnvironment;
    public int Limit => _limit;
    public IReadOnlyList<string> KeepFiles => _keepFiles;
    public IReadOnlyList<MergedFinding> Found => [.. _found.Values.SelectMany(f => f)];

    /// <summary>Whether it removes anything now.</summary>
    public bool Acts => Mode == HostDutyMode.Auto && _duty.Settled;

    public Task<bool> SetModeAsync(HostDutyMode mode, CancellationToken ct = default)
    {
        if (mode == HostDutyMode.Off) _found.Clear();
        return _duty.SetModeAsync(mode, ct);
    }

    /// <summary>How many branches one run may take.</summary>
    public Task<bool> SetLimitAsync(int limit, CancellationToken ct = default)
    {
        _limit = Math.Clamp(limit, 1, MostLimit);
        return _duty.SaveAsync(ct);
    }

    /// <summary>The names of ignored files a folder stays for; none at all brings the built-in ones back.</summary>
    public Task<bool> SetKeepFilesAsync(IReadOnlyList<string> patterns, CancellationToken ct = default)
    {
        _keepFiles = patterns.Count == 0 ? DefaultKeepFiles : patterns;
        _gone.Clear();
        return _duty.SaveAsync(ct);
    }

    public void Dispose() => _duty.Dispose();

    /// <summary>A run begins: there is room for as many as the limit says.</summary>
    public void BeginRun() => Volatile.Write(ref _room, _limit);

    /// <summary>Takes one of this run's places; false when there is none left.</summary>
    public bool TakeRoom() => Interlocked.Decrement(ref _room) >= 0;

    /// <summary>Whether a project's merged branches have to be gone through: they are others than last time, one of them goes, or that was a while ago.</summary>
    /// <param name="branches">All that says by itself whether they may go, in one text.</param>
    public bool IsDue(string project, string branches) => Mode != HostDutyMode.Off
        && !(_gone.TryGetValue(project, out var last) && last.Branches == branches && _time.GetUtcNow() - last.At < FindingHolds
            && !(Acts && _found.GetValueOrDefault(project)?.Any(f => f.Verdict == MergedVerdict.Due) == true));

    public void WentThrough(string project, string branches) => _gone[project] = (branches, _time.GetUtcNow());

    /// <summary>What a look found in a project. What can't be proven is flagged once: a worktree by its folder, branches without one together.</summary>
    public void Saw(string project, IReadOnlyList<MergedFinding> found)
    {
        if (Mode == HostDutyMode.Off) return;
        _found[project] = found;
        var unproven = found.Where(f => f.Verdict == MergedVerdict.Unproven).ToList();
        foreach (var f in unproven.Where(f => f.Worktree is not null)) Flag(f.Worktree!, $"its branch {f.Branch} is merged, and it stays: {f.Why}");
        foreach (var of in unproven.Where(f => f.Worktree is null).GroupBy(f => f.Repository))
            Flag(of.Key, $"merged branches stay, such as {of.First().Branch}: {of.First().Why}");
    }

    private void Flag(string path, string why)
    {
        if (_flagged.TryGetValue(path, out var said) && said == why) return;
        _flagged[path] = why;
        Unproven?.Invoke(path, why);
    }

    /// <summary>Why a worktree stays though its work is merged: something is half done in it, kept or open, or it holds what no commit has. Null: nothing was found.</summary>
    public async Task<(MergedVerdict Verdict, string Why)?> WhyFolderStaysAsync(string folder, CancellationToken ct)
    {
        var own = await RepositoryGit.ReadAsync(folder, ["rev-parse", "--absolute-git-dir"], ct).ConfigureAwait(false);
        if (own is not { ExitCode: 0, TimedOut: false }) return (MergedVerdict.Unproven, "git can't read its folder");
        var entry = own.Stdout.Trim();
        if (HalfDone.Any(h => Path.Exists(Path.Combine(entry, h)))) return (MergedVerdict.Stays, "a rebase, a merge or the like is half done in it");
        if (File.Exists(Path.Combine(entry, "locked"))) return (MergedVerdict.Stays, "it is locked");
        List<string> named;
        try
        {
            if (HeldOpen?.Invoke(folder) == true) return (MergedVerdict.Stays, "a program has something in its folder open");
            var (nested, open, files) = await Task.Run(() => GoThrough(folder, _keepFiles, ct), ct).ConfigureAwait(false);
            if (nested is not null) return (MergedVerdict.Unproven, $"another repository is in it: {nested}");
            if (open is not null) return (MergedVerdict.Stays, $"a program has {open} open");
            named = files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (MergedVerdict.Unproven, "its files could not be gone through"); }
        if (named.Count > 0 && await NotInGitAsync(folder, named, ct).ConfigureAwait(false) is { } file) return (MergedVerdict.Unproven, $"{file} may hold keys or data, and no commit has it");
        return await OverlookedAsync(folder, ct).ConfigureAwait(false) is { } overlooked ? (MergedVerdict.Unproven, overlooked) : null;
    }

    /// <summary>A file git was told not to look at for changes (assume-unchanged, skip-worktree): its status says nothing of it. A sparse checkout has none of those here.</summary>
    private static async Task<string?> OverlookedAsync(string folder, CancellationToken ct)
    {
        var all = await RepositoryGit.ReadAsync(folder, ["ls-files", "-v", "-z"], ct, RepositoryGit.RunTimeout, most: 64 << 20).ConfigureAwait(false);
        if (all is not { ExitCode: 0, TimedOut: false, Truncated: false }) return "git does not say which of its files it overlooks";
        return all.Stdout.Split('\0').FirstOrDefault(l => l.Length > 2 && (char.IsAsciiLetterLower(l[0]) || l[0] == 'S') && File.Exists(Path.Combine(folder, l[2..]))) is { } file
            ? $"git was told to overlook changes of {file[2..]}" : null;
    }

    /// <summary>
    /// A repository inside the folder, a file a program has open (on Windows, where that would stop the removal halfway), and the files whose
    /// names say that they hold keys or data. Links are not followed.
    /// </summary>
    private static (string? Nested, string? Open, List<string> Named) GoThrough(string folder, IReadOnlyList<string> patterns, CancellationToken ct)
    {
        var named = new List<string>();
        var folders = new Stack<(string Path, bool Package)>([(folder, false)]);
        while (folders.TryPop(out var at))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(at.Path).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                var name = Path.GetRelativePath(folder, entry.FullName).Replace('\\', '/');
                if (entry.Name == ".git")
                {
                    if (at.Path != folder && !at.Package) return (Path.GetRelativePath(folder, at.Path), null, named);
                    continue;
                }
                var isLink = (entry.Attributes & FileAttributes.ReparsePoint) != 0;
                if (entry is DirectoryInfo && !isLink)
                {
                    // On Windows too much would be lost by not looking: a program that runs from a package keeps its file.
                    if (Packages.Contains(entry.Name) && !OperatingSystem.IsWindows()) continue;
                    folders.Push((entry.FullName, at.Package || Packages.Contains(entry.Name)));
                    continue;
                }
                if (!at.Package && patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, entry.Name, ignoreCase: true))) named.Add(name);
                if (OperatingSystem.IsWindows() && !isLink && IsOpen(entry.FullName)) return (null, name, named);
            }
        }
        return (null, null, named);
    }

    private static bool IsOpen(string file)
    {
        try
        {
            using var alone = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None, bufferSize: 0);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (UnauthorizedAccessException) { return false; } // git says whether it can go
        catch (IOException) { return true; }
    }

    /// <summary>The first of the files that is neither one of the repository's nor a copy of what the commit has, as a build makes them.</summary>
    private static async Task<string?> NotInGitAsync(string folder, List<string> files, CancellationToken ct)
    {
        var tracked = await RepositoryGit.ReadAsync(folder, ["ls-files", "-z"], ct).ConfigureAwait(false);
        var blobs = await RepositoryGit.ReadAsync(folder, ["ls-tree", "-r", "-z", "HEAD"], ct).ConfigureAwait(false);
        if (tracked is not { ExitCode: 0, TimedOut: false, Truncated: false } || blobs is not { ExitCode: 0, TimedOut: false, Truncated: false }) return files[0];
        var known = tracked.Stdout.Split('\0').ToHashSet(StringComparer.Ordinal);
        foreach (var file in files.Where(f => !known.Contains(f)))
        {
            if ((File.GetAttributes(Path.Combine(folder, file)) & FileAttributes.ReparsePoint) != 0) return file;
            var hash = await RepositoryGit.ReadAsync(folder, ["hash-object", "--no-filters", "--", file], ct).ConfigureAwait(false);
            if (hash.ExitCode != 0 || hash.Stdout.Trim() is not { Length: > 0 } blob || !blobs.Stdout.Contains($" {blob}\t", StringComparison.Ordinal)) return file;
        }
        return null;
    }

    /// <summary>What has a file or folder open, asked of the host; null where it can't be asked.</summary>
    public static Func<string, bool>? OpenOnThisHost() =>
        LinuxCleanupHost.Create() is { } host ? folder => host.Open().Holds(CleanupSettings.RealPath(folder)) : null;
}

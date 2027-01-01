using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>A branch that goes, on record: one somebody gave up, or one whose work is merged. Which commit it was at, why, and who said so.</summary>
/// <param name="Repository">The repository's git folder on this host.</param>
/// <param name="Bundle">The file with its commits, beside the record; null when it had none of its own.</param>
/// <param name="Pushed">Where its copy on the remote was: an earlier commit of it, when the last ones were never pushed. It goes too.</param>
/// <param name="GoneAt">When it was gone everywhere; null: its folder was in use, or its remote out of reach, and it still goes.</param>
internal sealed record BranchDrop(string Id, string Project, string Repository, string Branch, string Tip, string Reason, string By, DateTime At, string? Bundle, string? Pushed = null, DateTime? GoneAt = null)
{
    /// <summary>The worktree that went with it.</summary>
    public string? Worktree { get; init; }
    /// <summary>The remote <see cref="Pushed"/> was on.</summary>
    public string? Remote { get; init; }
    /// <summary>When a merged one was there again because somebody asked for it: it stays from then on.</summary>
    public DateTime? BroughtBackAt { get; init; }
    /// <summary>It was brought back, and its copy on the remote was not.</summary>
    public bool NotPushedBack { get; init; }
    /// <summary>It was given up and is gone here, and the remote keeps its copy.</summary>
    public bool CopyStays { get; init; }
}

/// <summary>
/// The branches BeagleTerm removed on this host, dropped or merged: for each a small record and a git bundle of its commits, kept for <see cref="Kept"/>. The record is
/// written after the bundle was checked and before anything is removed, so a daemon killed at any moment leaves the work in the
/// repository, in the bundle, or in both. <c>git fetch &lt;bundle&gt; &lt;branch&gt;</c> brings a dropped one back.
/// </summary>
internal sealed class BranchDrops(string directory, TimeProvider? time = null)
{
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(90);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();

    public string BundleFor(string id) => Path.Combine(directory, id + ".bundle");

    private const string Given = "drop_", Finished = "merged_";

    /// <summary>One id for a branch at a commit, so that a drop cut short and asked for again is one drop.</summary>
    public static string IdOf(string repository, string branch, string tip, bool merged = false) =>
        (merged ? Finished : Given) + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository + "\n" + branch + "\n" + tip)))[..20];

    /// <summary>Puts it on record. Throws when the disk does not take it: nothing may be removed then.</summary>
    public void Write(BranchDrop drop)
    {
        lock (_lock)
        {
            MakeFolder();
            var path = Path.Combine(directory, drop.Id + ".json");
            var fresh = path + ".new";
            OwnerOnlyFile.WriteAllText(fresh, JsonSerializer.Serialize(drop), flushToDisk: true);
            File.Move(fresh, path, overwrite: true);
        }
    }

    /// <summary>The folder, for its owner only: a bundle holds the source of whatever was dropped.</summary>
    public void MakeFolder()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>It went because its work is merged, and nobody gave it up.</summary>
    public static bool IsMerged(BranchDrop drop) => drop.Id.StartsWith(Finished, StringComparison.Ordinal);

    /// <summary>What was given up, the latest first. A record that cannot be read is left alone, and logged.</summary>
    public IReadOnlyList<BranchDrop> List() => Read(Given);

    /// <summary>What went because its work is merged, the latest first.</summary>
    public IReadOnlyList<BranchDrop> Merged() => Read(Finished);

    private IReadOnlyList<BranchDrop> Read(string kind)
    {
        if (!Directory.Exists(directory)) return [];
        var drops = new List<BranchDrop>();
        foreach (var path in Directory.EnumerateFiles(directory, kind + "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<BranchDrop>(File.ReadAllText(path)) is { Id: not null, Branch: not null, Tip: not null, Repository: not null } d) drops.Add(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                ServerLog.Log($"branches: the record {Path.GetFileName(path)} can't be read ({ex.GetType().Name})");
            }
        }
        return [.. drops.OrderByDescending(d => d.At)];
    }

    /// <summary>The drops of a repository whose branch still has to go. One that went and was brought back is a branch like any other.</summary>
    public IReadOnlyList<BranchDrop> Pending(string repository) => [.. List().Where(d => d.GoneAt is null && d.Repository == repository)];

    /// <summary>The drops of a repository whose copy the remote did not let go: what it holds was given up, and is nobody's work to finish.</summary>
    public IReadOnlyList<BranchDrop> KeptThere(string repository) => [.. List().Where(d => d.CopyStays && d.Repository == repository)];

    /// <summary>Nothing was removed after all: the record goes, and the copy with it.</summary>
    public void Withdraw(BranchDrop drop)
    {
        lock (_lock)
            try
            {
                // The record first: without it nothing says that the branch is going.
                File.Delete(Path.Combine(directory, drop.Id + ".json"));
                File.Delete(BundleFor(drop.Id));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServerLog.Log($"branches: the record of {drop.Branch}, which stays, could not be removed ({ex.GetType().Name})");
            }
    }

    /// <summary>The branch is gone. Not saved, it stays pending, and the next look finds out again.</summary>
    public BranchDrop Gone(BranchDrop drop)
    {
        var gone = drop with { GoneAt = _time.GetUtcNow().UtcDateTime };
        try { Write(gone); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"branches: that {drop.Branch} is gone could not be saved ({ex.GetType().Name})");
        }
        return gone;
    }

    /// <summary>A project has another key now, and its drops go along. Throws when the disk does not take one; those before it have moved.</summary>
    public void MoveProject(string from, string to)
    {
        lock (_lock)
            foreach (var drop in List().Concat(Merged()).Where(d => d.Project == from)) Write(drop with { Project = to });
    }

    /// <summary>
    /// Removes what is older than <see cref="Kept"/>: the bundle first, so none is left that no record names. A drop whose branch is still
    /// there stays: without its record the branch would be a leftover again, and one that was brought back would go again.
    /// </summary>
    public void Sweep()
    {
        var before = _time.GetUtcNow().UtcDateTime - Kept;
        lock (_lock)
            foreach (var old in List().Concat(Merged()).Where(d => d.At < before && d is { GoneAt: not null, BroughtBackAt: null, CopyStays: false }))
            {
                try
                {
                    File.Delete(BundleFor(old.Id));
                    File.Delete(Path.Combine(directory, old.Id + ".json"));
                    ServerLog.Log($"branches: the copy of {old.Branch} ({old.Id}) was kept as long as it had to be, and is gone now");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ServerLog.Log($"branches: an old drop could not be removed ({ex.GetType().Name})");
                }
            }
    }
}

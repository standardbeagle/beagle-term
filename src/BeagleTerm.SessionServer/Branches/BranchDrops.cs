using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Branches;

/// <summary>A branch somebody gave up, on record: which commit it was at, why, and who said so.</summary>
/// <param name="Repository">The repository's git folder on this host.</param>
/// <param name="Bundle">The file with its commits, beside the record; null when it had none of its own.</param>
internal sealed record BranchDrop(string Id, string Project, string Repository, string Branch, string Tip, string Reason, string By, DateTime At, string? Bundle);

/// <summary>
/// The dropped branches of this host: for each a small record and a git bundle of its commits, kept for <see cref="Kept"/>. The record is
/// written after the bundle was checked and before anything is removed, so a daemon killed at any moment leaves the work in the
/// repository, in the bundle, or in both. <c>git fetch &lt;bundle&gt; &lt;branch&gt;</c> brings a dropped one back.
/// </summary>
internal sealed class BranchDrops(string directory, TimeProvider? time = null)
{
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(90);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();

    public string BundleFor(string id) => Path.Combine(directory, id + ".bundle");

    /// <summary>One id for a branch at a commit, so that a drop cut short and asked for again is one drop.</summary>
    public static string IdOf(string repository, string branch, string tip) =>
        "drop_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(repository + "\n" + branch + "\n" + tip)))[..20];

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

    /// <summary>What is on record, the latest first. A record that cannot be read is left alone, and logged.</summary>
    public IReadOnlyList<BranchDrop> List()
    {
        if (!Directory.Exists(directory)) return [];
        var drops = new List<BranchDrop>();
        foreach (var path in Directory.EnumerateFiles(directory, "drop_*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<BranchDrop>(File.ReadAllText(path)) is { Id: not null, Branch: not null, Tip: not null, Repository: not null } d) drops.Add(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                ServerLog.Log($"branches: the drop record {Path.GetFileName(path)} can't be read ({ex.GetType().Name})");
            }
        }
        return [.. drops.OrderByDescending(d => d.At)];
    }

    public bool IsDropped(string repository, string branch, string tip) => File.Exists(Path.Combine(directory, IdOf(repository, branch, tip) + ".json"));

    /// <summary>Removes what is older than <see cref="Kept"/>: the bundle first, so none is left that no record names.</summary>
    public void Sweep()
    {
        var before = _time.GetUtcNow().UtcDateTime - Kept;
        lock (_lock)
            foreach (var old in List().Where(d => d.At < before))
            {
                try
                {
                    File.Delete(BundleFor(old.Id));
                    File.Delete(Path.Combine(directory, old.Id + ".json"));
                    ServerLog.Log($"branches: the copy of {old.Branch}, dropped {old.At:yyyy-MM-dd}, was kept {Kept.TotalDays:0} days and is gone now");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    ServerLog.Log($"branches: an old drop could not be removed ({ex.GetType().Name})");
                }
            }
    }
}

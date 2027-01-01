using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Lifetimes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Jobs;

/// <summary>The jobs of this instance on this host: a folder each, with its record (<c>job.json</c>) and what is kept of its output (<c>kept</c>).</summary>
internal sealed class JobStore(string directory)
{
    private const string RecordName = "job.json";

    /// <summary>An id comes from a client too, and is part of a path here.</summary>
    private static bool IsId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');

    private string PathOf(string id) => IsId(id) ? Path.Combine(directory, id) : throw new ArgumentException("no id of a process", nameof(id));

    public string KeptOf(string id) => Path.Combine(PathOf(id), "kept");

    /// <exception cref="IOException">The disk does not take it.</exception>
    public void Write(JobRecord job)
    {
        var folder = PathOf(job.ProcessId);
        MakeFolder(folder);
        OwnerOnlyFile.ReplaceAllText(Path.Combine(folder, RecordName), JsonSerializer.Serialize(job));
    }

    /// <summary>A folder for its owner only.</summary>
    public static void MakeFolder(string path)
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(path);
        else Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>A record that does not add up is of no use, and its folder goes after this long. What it names elsewhere is not touched.</summary>
    internal static readonly TimeSpan DamagedFor = TimeSpan.FromDays(7);
    private readonly ConcurrentDictionary<string, byte> _damaged = new(StringComparer.Ordinal);

    /// <summary>Null when there is none, or none that can be read.</summary>
    public JobRecord? Read(string id) => TryRead(id, out var job) ? job : null;

    /// <summary>False when the disk did not say: there may be one. Otherwise null when there is none, or a damaged one.</summary>
    public bool TryRead(string id, out JobRecord? job)
    {
        job = null;
        if (!IsId(id)) return true;
        try
        {
            using var file = new FileStream(Path.Combine(directory, id, RecordName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (JsonSerializer.Deserialize<JobRecord>(file) is { AddsUp: true } read && read.ProcessId == id) job = read;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (JsonException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        if (job is null && _damaged.TryAdd(id, 0)) ServerLog.Log($"jobs: the record of {id} is damaged and is not used", "jobs");
        return true;
    }

    public IReadOnlyList<JobRecord> List() => List(out _);

    /// <param name="all">False when the disk did not answer for some.</param>
    public IReadOnlyList<JobRecord> List(out bool all)
    {
        all = true;
        var jobs = new List<JobRecord>();
        try
        {
            if (!Directory.Exists(directory)) return jobs;
            foreach (var folder in new DirectoryInfo(directory).EnumerateDirectories())
            {
                if (!TryRead(folder.Name, out var job)) all = false;
                else if (job is not null) jobs.Add(job);
                else if (IsId(folder.Name) && folder.LastWriteTimeUtc < DateTime.UtcNow - DamagedFor) Remove(folder.Name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { all = false; }
        return jobs;
    }

    /// <summary>Removes a job with what was kept of it. False when something is left.</summary>
    public bool Remove(string id) => TempFolder.Delete(PathOf(id));
}

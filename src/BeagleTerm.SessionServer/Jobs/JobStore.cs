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

    /// <summary>Null when there is none, or none that can be read.</summary>
    public JobRecord? Read(string id)
    {
        if (!IsId(id)) return null;
        try
        {
            using var file = new FileStream(Path.Combine(directory, id, RecordName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<JobRecord>(file) is { Name: not null, Cwd: not null, Folder: not null, By: not null, Output: { Keep: not null, Remove: not null }, Kept: not null } job
                && job.ProcessId == id ? job : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public IReadOnlyList<JobRecord> List()
    {
        try { return Directory.Exists(directory) ? [.. Directory.EnumerateDirectories(directory).Select(d => Read(Path.GetFileName(d))).OfType<JobRecord>()] : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Removes a job with what was kept of it. False when something is left.</summary>
    public bool Remove(string id) => TempFolder.Delete(PathOf(id));
}

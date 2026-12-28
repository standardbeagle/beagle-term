using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// What a terminal of a displaced daemon did with a lease it holds: ended it, or renewed it at <paramref name="At"/>.
/// <paramref name="Waited"/>: nobody ended it; it still waited in the displaced daemon, which gives out nothing. It stands if its
/// waiter has gone on to the daemon that serves the path.
/// </summary>
internal sealed record FleetLeaseNote(string Id, string Host, string ProcessId, bool Ended, DateTimeOffset At, TimeSpan? Ttl = null, bool? Active = null,
    bool Waited = false);

/// <summary>
/// What a daemon that lost its socket path has to say about leases to the daemon that serves the path now
/// (<c>FleetRpcHandler.Displaced.cs</c>): one small file per lease and holder in <c>fleet-leases.notes/</c> beside the lease
/// file. The lease file itself is the serving daemon's, which reads it only when it starts.
/// <para>
/// A newer note of a lease replaces the older one, so the directory holds no more than one table's leases. The reader takes a note
/// by renaming it first: one that is written meanwhile is a file of its own, and is not deleted with the one that was read. A
/// taken note is deleted once the reader's table is saved; until then it is read again, which changes nothing.
/// </para>
/// </summary>
internal sealed class FleetLeaseNotes(string directory)
{
    internal const long MaxBytes = 8 * 1024;
    private const string Written = ".note", Taken = ".taken", Stage = ".tmp";
    /// <summary>A stage this old was left by a daemon that ended while it wrote.</summary>
    private static readonly TimeSpan StageLeftAfter = TimeSpan.FromMinutes(10);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The notes that belong to a lease file.</summary>
    public static FleetLeaseNotes Beside(FleetLeaseFile leases) => new(Path.ChangeExtension(leases.Path, ".notes"));

    /// <summary>Writes a note down, over an older one of the same lease and holder.</summary>
    /// <exception cref="IOException">It could not be written; nor for <see cref="UnauthorizedAccessException"/>.</exception>
    public void Write(FleetLeaseNote note)
    {
        PrivateDirectory.Ensure(directory);
        var path = Path.Combine(directory, KeyOf(note) + Written);
        var stage = FleetFiles.StagePath(path);
        try
        {
            using (var fs = new FileStream(stage, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(JsonSerializer.SerializeToUtf8Bytes(note, Json));
                fs.Flush(flushToDisk: true);
            }
            SharedFile.Replace(stage, path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(stage); } catch (Exception) { /* Take removes it later */ }
            throw;
        }
    }

    /// <summary>The notes there are, each with the file it is in now, for <see cref="Done"/>.</summary>
    public IReadOnlyList<(string File, FleetLeaseNote Note)> Take()
    {
        var notes = new List<(string, FleetLeaseNote)>();
        if (!Directory.Exists(directory)) return notes;
        foreach (var path in Directory.GetFiles(directory, "*" + Written))
            Try(path, () => SharedFile.Replace(path, Path.ChangeExtension(path, Taken)));
        foreach (var path in Directory.GetFiles(directory, "*" + Taken).Take(FleetLeaseTable.MaxLeases))
            Try(path, () =>
            {
                if (Read(path) is { } note) notes.Add((path, note));
                else
                {
                    ServerLog.Log($"fleet: {path} is not a lease note; removed");
                    SharedFile.Delete(path);
                }
            });
        foreach (var path in Directory.GetFiles(directory, "*" + Stage))
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > StageLeftAfter) Try(path, () => SharedFile.Delete(path));
        return notes;
    }

    /// <summary>What these notes say is saved in the reader's own file.</summary>
    public void Done(IEnumerable<string> files)
    {
        foreach (var file in files) Try(file, () => SharedFile.Delete(file));
    }

    /// <summary>Null when it is not a note. An <see cref="IOException"/> says nothing about what is in it.</summary>
    private static FleetLeaseNote? Read(string path)
    {
        if (new FileInfo(path).Length > MaxBytes) return null;
        try
        {
            var note = JsonSerializer.Deserialize<FleetLeaseNote>(SharedFile.ReadAllText(path), Json);
            return note is { Id: not null, Host: not null, ProcessId: not null } ? note : null;
        }
        catch (JsonException) { return null; }
    }

    private static void Try(string path, Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"fleet: the lease note {path} is left for the next sweep: {ex.GetType().Name}");
        }
    }

    /// <summary>A lease id read from a file is no file name.</summary>
    private static string KeyOf(FleetLeaseNote n) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{n.Id}\n{n.Host}\n{n.ProcessId}")))[..32];
}

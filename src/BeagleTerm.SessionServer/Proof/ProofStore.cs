using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Proof;

/// <summary>
/// The proof of this host's tasks on its disk: a folder for each task, with <c>proof.json</c> and the files it names. The files are the truth
/// and nothing is kept in memory but what was read of an unchanged one, so that two servers of a live upgrade see the same.
/// </summary>
internal sealed class ProofStore(string root)
{
    private const string RecordName = "proof.json", IncomingName = ".incoming";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true, IgnoreReadOnlyProperties = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };
    private static readonly System.Buffers.SearchValues<char> IdChars = System.Buffers.SearchValues.Create("0123456789abcdef");

    private readonly string _root = Path.GetFullPath(root);
    private readonly ConcurrentDictionary<string, (DateTime Written, long Length, ProofRecord Record)> _read = new(StringComparer.Ordinal);

    internal static bool IsItem(string? id) =>
        id is { Length: > 3 and <= 64 } && id.StartsWith("bl_", StringComparison.Ordinal) && id.AsSpan(3).IndexOfAnyExcept(IdChars) < 0;

    private string FolderOf(string id) => IsItem(id) ? Path.Combine(_root, id) : throw new ArgumentException("not an item's id", nameof(id));

    /// <summary>Where a file of the record is. Its name was made here (<see cref="Keep"/>).</summary>
    internal string PathOf(ProofRecord record, ProofPiece piece) => Path.Combine(FolderOf(record.ItemId), Path.GetFileName(piece.File));

    /// <summary>Null: the task has none. A record that can't be read throws: to go on as if there were none would write over it.</summary>
    internal ProofRecord? Get(string id)
    {
        var file = new FileInfo(Path.Combine(FolderOf(id), RecordName));
        if (!file.Exists) return null;
        if (_read.TryGetValue(id, out var was) && was.Written == file.LastWriteTimeUtc && was.Length == file.Length) return was.Record;
        var record = JsonSerializer.Deserialize<ProofRecord>(SharedFile.ReadAllText(file.FullName), Json) ?? throw new JsonException("the record is empty");
        _read[id] = (file.LastWriteTimeUtc, file.Length, record);
        return record;
    }

    /// <summary>Every task's, the last changed first. One that can't be read is left out and named in the log.</summary>
    internal IReadOnlyList<ProofRecord> List()
    {
        if (!Directory.Exists(_root)) return [];
        List<ProofRecord> all = [];
        foreach (var id in Directory.EnumerateDirectories(_root).Select(Path.GetFileName).OfType<string>().Where(IsItem))
        {
            try { if (Get(id) is { } record) all.Add(record); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { ServerLog.Log($"proof: the record of {id} can't be read ({ex.GetType().Name})"); }
        }
        return [.. all.OrderByDescending(r => r.ChangedAt)];
    }

    internal void Save(ProofRecord record)
    {
        PrivateDirectory.Ensure(_root);
        PrivateDirectory.Ensure(FolderOf(record.ItemId));
        OwnerOnlyFile.ReplaceAllText(Path.Combine(FolderOf(record.ItemId), RecordName), JsonSerializer.Serialize(record, Json));
        _read.TryRemove(record.ItemId, out _);
    }

    /// <summary>An empty file for what is on its way here.</summary>
    internal FileStream Incoming()
    {
        var folder = Path.Combine(_root, IncomingName);
        PrivateDirectory.Ensure(_root);
        PrivateDirectory.Ensure(folder);
        return new FileStream(Path.Combine(folder, Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read | FileShare.Delete);
    }

    /// <summary>Takes a whole file into the task's folder, under a name nothing else has: the record still names the one before it.</summary>
    internal string Keep(string id, string incoming, string kind, string extension)
    {
        PrivateDirectory.Ensure(FolderOf(id));
        var name = $"{kind}-{Guid.NewGuid().ToString("N")[..8]}{extension}";
        File.Move(incoming, Path.Combine(FolderOf(id), name));
        return name;
    }

    /// <summary>Deletes files of the task that its record does not name any more.</summary>
    internal void Tidy(ProofRecord record)
    {
        var named = record.Pieces.Where(p => p.GoneAt is null).Select(p => p.File).Append(RecordName).ToHashSet(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(FolderOf(record.ItemId)).Where(f => !named.Contains(Path.GetFileName(f)) && ProofKinds.All.Any(k => Path.GetFileName(f).StartsWith(k + "-", StringComparison.Ordinal))))
            Drop(file);
    }

    /// <summary>Deletes what was on its way here longer ago than <paramref name="older"/>: its sender is gone.</summary>
    internal void SweepIncoming(DateTime older)
    {
        var folder = Path.Combine(_root, IncomingName);
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder).Where(f => File.GetLastWriteTimeUtc(f) < older)) Drop(file);
    }

    internal static void Drop(string file)
    {
        try { File.Delete(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ServerLog.Log($"proof: a file could not be deleted ({ex.GetType().Name})"); }
    }
}

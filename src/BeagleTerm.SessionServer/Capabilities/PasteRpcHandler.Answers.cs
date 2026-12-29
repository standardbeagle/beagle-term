using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Files the user attaches to an answer, or to an item of the backlog as it is added (docs/design/file-transfer.md, sections 5 and 6). Such an upload names its question when it begins
/// (<c>paste.fileBegin {for, type}</c>), and only an answer to that question takes it (<see cref="TakeForAnswer"/>). A draft can be older
/// than <see cref="SavedKept"/> and than this daemon, so what the upload was for is also written beside its file, under a hash of its id:
/// the id itself is never stored.
/// </summary>
internal sealed partial class PasteRpcHandler : IAnswerFileSource
{
    /// <summary>The longest name of a question an upload is for (<see cref="AnswerFiles.PostKey"/>, <see cref="AnswerFiles.SurfaceKey"/>).</summary>
    internal const int MaxForChars = 400;

    private const string RecordName = ".upload.json";

    /// <summary>
    /// The record's name while an answer takes the file. Nothing looks for it: a daemon that dies in between leaves a file its upload id
    /// no longer opens, so what an agent may have been given is never deleted.
    /// </summary>
    private const string TakenName = ".upload.taken.json";

    /// <summary>What is written beside a finished file that is attached to a question.</summary>
    private sealed record AnswerRecord(string Key, string For, string Name, long Bytes, string? Type, string? ForPost = null);

    /// <summary>
    /// The page's post behind a question (<see cref="AnswerFiles.PageKeyOf"/>), so that a file stays on it when its agent goes on in another terminal.
    /// </summary>
    internal Func<string, string?>? PostBehind { get; set; }

    /// <summary>Uploads an answer is taking now: nobody gives one up under it.</summary>
    private readonly HashSet<string> _taking = new(StringComparer.Ordinal);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.+-]{0,60}/[a-z0-9][a-z0-9.+-]{0,90}\z")]
    private static partial Regex MediaType();

    /// <summary>The type the sender gave, without its parameters, when it is one: shown, and compared with the kinds a question asks for.</summary>
    internal static string? CleanType(string? type) => type?.Split(';')[0].Trim().ToLowerInvariant() is { } t && MediaType().IsMatch(t) ? t : null;

    private static string KeyOf(string uploadId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uploadId))).ToLowerInvariant();

    private static void WriteRecord(PendingUpload upload)
    {
        if (upload.For is null) return;
        var json = JsonSerializer.Serialize(new AnswerRecord(KeyOf(upload.Id), upload.For, upload.Name, upload.Size, upload.Type, upload.ForPost));
        File.WriteAllText(Path.Combine(upload.Directory, RecordName), json);
    }

    /// <summary>Makes a finished upload for a question known again after it was forgotten: a day passed, or another daemon took it in.</summary>
    private void Recall(string? uploadId)
    {
        if (uploadId is not { Length: 32 } || !uploadId.All(char.IsAsciiHexDigitLower)) return;
        lock (_uploadsLock)
        {
            if (_uploads.ContainsKey(uploadId) || _saved.ContainsKey(uploadId)) return;
        }
        var key = KeyOf(uploadId);
        try
        {
            if (!Directory.Exists(_filesDirectory)) return;
            foreach (var dir in Directory.EnumerateDirectories(_filesDirectory, $"*-{key[..8]}"))
            {
                var record = Path.Combine(dir, RecordName);
                if (!File.Exists(record) || JsonSerializer.Deserialize<AnswerRecord>(File.ReadAllText(record)) is not { For: not null, Name: not null } r) continue;
                // The folder can be written by the agents of this user: the name is made safe again, never followed as it stands.
                var path = Path.GetFullPath(Path.Combine(dir, SafeName(r.Name)));
                if (r.Key != key || new FileInfo(path) is not { Exists: true, LinkTarget: null } file) continue;
                var saved = new SavedUpload(new(path, file.Length, InsertText(path), SafeName(r.Name)), dir, _time.GetUtcNow(), r.For, CleanType(r.Type), r.ForPost);
                lock (_uploadsLock)
                {
                    // Not one that was given up while this read it.
                    if (File.Exists(record)) _saved.TryAdd(uploadId, saved);
                }
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"attached file: a record could not be read ({ex.GetType().Name})");
        }
    }

    /// <inheritdoc/>
    public AnswerFiles.Taking? TakeForAnswer(IReadOnlyList<AnswerFiles.Reference> references, IReadOnlyCollection<string> questions)
    {
        foreach (var r in references) Recall(r.UploadId);
        var files = new List<AnswerFile>();
        var uploads = new List<(string Id, SavedUpload Saved)>();
        lock (_uploadsLock)
        {
            foreach (var r in references)
            {
                if (_taking.Contains(r.UploadId) || !_saved.TryGetValue(r.UploadId, out var saved) || !IsFor(saved) || !File.Exists(saved.File.Path)) return null;
                files.Add(new(saved.File.Path, saved.File.Name, saved.File.Bytes, saved.Type, r.Question));
                uploads.Add((r.UploadId, saved));
            }
            foreach (var r in references) _taking.Add(r.UploadId);
        }
        // Before the answer is given, not after: from then on the file is the agent's, whatever becomes of this daemon.
        if (uploads.All(u => RenameRecord(u.Saved.Directory, RecordName, TakenName))) return new(files, given => Taken(uploads, given));
        Taken(uploads, given: false);
        return null;

        bool IsFor(SavedUpload saved) =>
            (saved.For is { } question && questions.Contains(question)) || (saved.ForPost is { } post && questions.Contains(post));
    }

    /// <summary>The answer was given, and its files are the agent's; or it was refused, and they are the draft's again.</summary>
    private void Taken(IReadOnlyList<(string Id, SavedUpload Saved)> uploads, bool given)
    {
        foreach (var (_, saved) in uploads)
        {
            if (given)
            {
                DeleteRecord(Path.Combine(saved.Directory, TakenName));
                // An item of the backlog has moved its file to a place of its own (BacklogFiles).
                // Only an empty folder: an agent that was given the file may have put others beside it.
                if (!File.Exists(saved.File.Path))
                {
                    try { Directory.Delete(saved.Directory); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* cleared by age */ }
                }
            }
            else RenameRecord(saved.Directory, TakenName, RecordName);
        }
        lock (_uploadsLock)
        {
            foreach (var (id, saved) in uploads)
            {
                _taking.Remove(id);
                if (given) _saved.Remove(id);
                else _saved.TryAdd(id, saved);   // it may have been forgotten meanwhile
            }
        }
    }

    private static bool RenameRecord(string directory, string from, string to)
    {
        var path = Path.Combine(directory, from);
        if (!File.Exists(path)) return true;
        try { return SharedFile.Retry(() => { File.Move(path, Path.Combine(directory, to), overwrite: true); return true; }, renameOrDelete: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"attached file: its record could not be renamed ({ex.GetType().Name})");
            return false;
        }
    }

    private static void DeleteRecord(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"attached file: its record stays ({ex.GetType().Name})");
        }
    }
}

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>A file the user attached to an answer, where the agent reads it. <see cref="Question"/>: the one it was attached to, when several were asked at once.</summary>
internal sealed record AnswerFile(string Path, string Name, long Size, string? Type, string? Question);

/// <summary>Who keeps the files that were uploaded for answers.</summary>
internal interface IAnswerFileSource
{
    /// <summary>
    /// The files of these uploads, held until the answer was given or refused (<see cref="AnswerFiles.Taking"/>). Null when one of them is not
    /// complete, not known, taken by another answer, or was attached to something else than one of <paramref name="questions"/>.
    /// </summary>
    AnswerFiles.Taking? TakeForAnswer(IReadOnlyList<AnswerFiles.Reference> references, IReadOnlyCollection<string> questions);
}

/// <summary>
/// Files on an answer (docs/design/file-transfer.md, section 5). A window sends upload ids, never paths; here they become files, and
/// travel inside the answer's values under <see cref="ValuesKey"/>, the same for every kind of question. So whatever keeps, mails or
/// returns an answer keeps them too, and an older <c>bctl</c> passes them on. No client may send that key itself.
/// </summary>
internal static class AnswerFiles
{
    internal const string ValuesKey = "attachedFiles";
    internal const int MaxFiles = 32;

    internal const string GoneReason = "files-gone";
    internal const string GoneMessage = "An attached file is no longer on this host. Remove it and attach it again";
    internal const string BadMessage = "files is a list of {uploadId, question}";
    internal const string ReservedMessage = $"'{ValuesKey}' is not a value a window can send";

    /// <param name="Question">The question it was attached to, or null.</param>
    internal sealed record Reference(string UploadId, string? Question);

    /// <summary>Files an answer takes. Disposed without <see cref="Given"/> they are the draft's again.</summary>
    internal sealed class Taking(IReadOnlyList<AnswerFile> files, Action<bool> end) : IDisposable
    {
        private Action<bool>? _end = end;
        internal IReadOnlyList<AnswerFile> Files { get; } = files;
        internal void Given() => Interlocked.Exchange(ref _end, null)?.Invoke(true);
        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke(false);
    }

    /// <summary>What an upload for a post is for.</summary>
    internal static string PostKey(string postId) => "post:" + postId;

    /// <summary>What an upload for a surface is for: an interview's page is one surface, and each of its rounds another question.</summary>
    internal static string SurfaceKey(string ownerId, string surfaceId, int? round) => $"surface:{ownerId}/{surfaceId}#{round}";

    /// <summary>
    /// The same page's question by the post it is shown as: its agent can go on in another terminal, which changes <see cref="SurfaceKey"/>.
    /// </summary>
    internal static string PageKey(string postId, int? round) => $"{PostKey(postId)}#{round}";

    /// <summary><see cref="PageKey"/> for a question named by <see cref="SurfaceKey"/>; null when it is none, or no post shows it.</summary>
    /// <param name="open">The open post of a process's page.</param>
    internal static string? PageKeyOf(string question, Func<string, string, Post?> open)
    {
        const string prefix = "surface:";
        if (!question.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var page = question[prefix.Length..];
        var slash = page.IndexOf('/');
        var hash = page.LastIndexOf('#');
        if (slash <= 0 || hash < slash) return null;
        return open(page[..slash], page[(slash + 1)..hash]) is { } post ? $"{PostKey(post.Id)}#{page[(hash + 1)..]}" : null;
    }

    /// <summary>
    /// What an answer to a page may take files of. Without a round as well: only an interview's uploads name one, and a form can have a
    /// field called <c>round</c>.
    /// </summary>
    internal static IReadOnlyCollection<string> PageKeys(string? ownerId, string surfaceId, Post? post, JsonElement? values)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var round in new[] { RoundOf(values), null })
        {
            if (ownerId is not null) keys.Add(SurfaceKey(ownerId, surfaceId, round));
            if (post is not null) keys.Add(PageKey(post.Id, round));
        }
        if (post is not null) keys.Add(PostKey(post.Id));
        return keys;
    }

    /// <summary>The round an interview's answer is for, from its values.</summary>
    internal static int? RoundOf(JsonElement? values) =>
        values is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty("round", out var r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out var n) ? n : null;

    /// <summary>The <c>files</c> a window sent: empty when there are none, null when it is not a list of them.</summary>
    internal static IReadOnlyList<Reference>? Parse(JsonElement? raw)
    {
        if (raw is null || raw.Value.ValueKind == JsonValueKind.Null) return [];
        if (raw.Value.ValueKind != JsonValueKind.Array || raw.Value.GetArrayLength() > MaxFiles) return null;
        var list = new List<Reference>();
        foreach (var el in raw.Value.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("uploadId", out var id) || id.ValueKind != JsonValueKind.String
                || id.GetString() is not { Length: > 0 and <= 64 } upload || list.Any(r => r.UploadId == upload)) return null;
            string? question = null;
            if (el.TryGetProperty("question", out var q) && q.ValueKind != JsonValueKind.Null)
            {
                if (q.ValueKind != JsonValueKind.String || q.GetString() is not { Length: > 0 and <= 128 } s || s.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return null;
                question = s;
            }
            list.Add(new(upload, question));
        }
        return list;
    }

    /// <summary>Whether a client sent the key only this daemon writes: it would name a path that was never uploaded.</summary>
    internal static bool Forged(JsonElement? values) => values is { ValueKind: JsonValueKind.Object } v && v.TryGetProperty(ValuesKey, out _);

    /// <summary>The values with the files in them.</summary>
    internal static JsonElement? Into(JsonElement? values, IReadOnlyList<AnswerFile> files)
    {
        if (files.Count == 0) return values;
        var all = values is { ValueKind: JsonValueKind.Object } v ? JsonObject.Create(v)! : [];
        all[ValuesKey] = new JsonArray([.. files.Select(f =>
        {
            var one = new JsonObject { ["path"] = f.Path, ["name"] = f.Name, ["size"] = f.Size };
            if (f.Type is not null) one["type"] = f.Type;
            if (f.Question is not null) one["question"] = f.Question;
            return (JsonNode)one;
        })]);
        return JsonSerializer.SerializeToElement(all);
    }

    /// <summary>The files in an answer's values.</summary>
    internal static IReadOnlyList<AnswerFile> In(JsonElement? values)
    {
        if (values is not { ValueKind: JsonValueKind.Object } v || !v.TryGetProperty(ValuesKey, out var list) || list.ValueKind != JsonValueKind.Array) return [];
        var files = new List<AnswerFile>();
        foreach (var el in list.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string? S(string name) => el.TryGetProperty(name, out var x) && x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            if (S("path") is not { } path) continue;
            files.Add(new(path, S("name") ?? "file", el.TryGetProperty("size", out var n) && n.TryGetInt64(out var size) ? size : 0, S("type"), S("question")));
        }
        return files;
    }

    /// <summary>The files as lines of a text an agent reads: a path is one the daemon made, so it holds no line of its own.</summary>
    internal static string Lines(IReadOnlyList<AnswerFile> files)
    {
        if (files.Count == 0) return "";
        var b = new StringBuilder("Attached files:");
        foreach (var f in files)
        {
            b.Append($"\n- {f.Path} ({f.Size} bytes{(f.Type is null ? "" : $", {f.Type}")}");
            b.Append(f.Question is null ? ")" : $", on {f.Question})");
        }
        return b.ToString();
    }
}

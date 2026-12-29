using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// Files attached to an item (<see cref="BacklogFiles"/>). A client sends ids of finished uploads, never paths. <c>backlog.files {id}</c> →
/// <c>{item}</c> with its <c>files: [{name, path, bytes, type}]</c>: what a move to another host has to bring there before it holds the item
/// back. Refused as the move would be when the item can't go.
/// </summary>
internal sealed partial class BacklogRpcHandler
{
    /// <summary>Who has the uploads; null on a daemon wired without them (tests).</summary>
    internal IAnswerFileSource? Uploads { get; set; }

    /// <summary>Said to windows: an older session server would add the item without a word, and without its files.</summary>
    private bool TakesFiles => Uploads is not null && Service.Files is not null;

    private static object FileWire(BacklogFile f) => new { name = f.Name, path = f.Path, bytes = f.Bytes, type = f.Type };

    private async Task HandleFiles(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification || await RequireIdAsync(client, request, "id", ct) is not { } id) return;
        if (Service.WhyNotMove(id) is { } why) await RefuseOutcomeAsync(client, request, why, ct);
        else if (Service.Store.Get(id) is { } item) await client.ReplyAsync(request, new { item = Wire(item) }, ct);
        else await RefuseOutcomeAsync(client, request, BacklogService.Outcome.NotFound, ct);
    }

    /// <summary>Files on their way into an item. Disposed without <see cref="Keep"/> they are uploads again.</summary>
    private sealed class Attaching(string itemId, IReadOnlyList<BacklogFile> files, Action<bool> end) : IDisposable
    {
        private Action<bool>? _end = end;
        public string ItemId { get; } = itemId;
        public IReadOnlyList<BacklogFile> Files { get; } = files;
        public void Keep() => Interlocked.Exchange(ref _end, null)?.Invoke(true);
        public void Dispose() => Interlocked.Exchange(ref _end, null)?.Invoke(false);
    }

    /// <summary>
    /// Moves the uploads to where the item will have them, before it is added: one that is listed has its files. Without <c>Files</c>, why not.
    /// </summary>
    private (Attaching? Files, string? Refusal) Attach(IReadOnlyList<AnswerFiles.Reference> uploads)
    {
        var id = BacklogService.NewId();
        if (uploads.Count == 0) return (new(id, [], _ => { }), null);
        if (Uploads is not { } source || Service.Files is not { } files) return (null, "This host takes no files with an item");
        if (source.TakeForAnswer([.. uploads.Select(u => u with { Question = null })], [BacklogFiles.UploadKey]) is not { } taking) return (null, AnswerFiles.GoneMessage);
        try
        {
            var taken = files.Take(id, taking.Files);
            return (new(id, taken, kept =>
            {
                if (kept) taking.Given();
                else files.PutBack(id, taken, taking.Files);
                taking.Dispose();
            }), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            taking.Dispose();
            ServerLog.Log($"backlog: attached files could not be kept ({ex.GetType().Name})");
            return (null, "The attached files could not be stored on this host. Try again");
        }
    }
}

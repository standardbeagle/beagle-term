using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/file-place.kdl against the daemon's file.place and paste.file* methods, on a real folder.
///
/// Bindings:
///   upload                   paste.fileBegin, fileAppend, fileEnd
///   copy, finish             file.place, held after the first part it copies, then let go
///   again, tooLate           the same request once more
///   edit                     the target is written to
///   cancel, cancelMeanwhile, clear   paste.fileAbort; meanwhile, the held copy is let go after it and must be refused
/// Observed: paste.fileStatus and the pending request for the upload, and the target's folder for the file.
/// </summary>
sealed class FilePlaceDriver : IScenarioDriver
{
    public const string Fixture = "one-uploaded-file";
    private static readonly byte[] Older = "what was there"u8.ToArray();
    private static readonly byte[] Uploaded = "the uploaded file"u8.ToArray();
    private static readonly byte[] Edited = "the uploaded file, edited"u8.ToArray();

    private readonly string _folder;
    private readonly string _target;
    private readonly Peer _window = new();
    private readonly PasteRpcHandler _paste;
    private readonly FileRpcHandler _files;
    private string? _upload;
    private Task<JsonElement>? _copy;
    private TaskCompletionSource? _goOn;
    private bool _placed;
    private bool _edited;

    public FilePlaceDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _folder = Directory.CreateDirectory(Path.Combine(directory, "work")).FullName;
        _target = Path.Combine(_folder, "report.pdf");
        File.WriteAllBytes(_target, Older);
        _paste = new PasteRpcHandler(Path.Combine(directory, "pasted-images"));
        _files = new FileRpcHandler { StagedUploads = _paste.StagedUploadOf };
    }

    public void Dispose() => _goOn?.TrySetResult();

    private Task<JsonElement> PasteAsync(string method, JsonObject args) => Rpc.CallAsync(_paste, _window, method, args);

    private Task<JsonElement> PlaceAsync()
        => Rpc.CallAsync(_files, _window, "file.place", new JsonObject { ["path"] = _target, ["uploadId"] = _upload });

    private Task<JsonElement> GiveUpAsync() => PasteAsync(PasteFileMethods.Abort, new JsonObject { ["uploadId"] = _upload });

    private static string? Code(JsonElement frame) => frame.TryGetProperty("error", out var e)
        ? e.TryGetProperty("data", out var d) && d.TryGetProperty("code", out var c) ? c.GetString() : "error"
        : null;

    /// <summary>Done when the daemon answered as it should: with <paramref name="code"/>, or null for a yes.</summary>
    private static Reply Expect(JsonElement frame, string? code = null)
        => Code(frame) == code ? Reply.Done() : Reply.Fault($"expected {code ?? "a result"}, got {frame}");

    private Reply ExpectPlaced(JsonElement frame)
    {
        if (Code(frame) is not null) return Expect(frame);
        _placed = true;
        var path = frame.GetProperty("result").GetProperty("path").GetString();
        return path == _target ? Reply.Done() : Reply.Fault($"placed at {path}, not {_target}");
    }

    private async Task<JsonElement> LetGoAsync()
    {
        _files.DuringPlaceForTest = null;
        _goOn!.TrySetResult();
        var frame = await _copy!;
        _copy = null;
        return frame;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "upload":
                _upload = (await PasteAsync(PasteFileMethods.Begin, new JsonObject { ["name"] = "report.pdf", ["size"] = Uploaded.Length, ["toPlace"] = true }))
                    .GetProperty("result").GetProperty("uploadId").GetString()!;
                await PasteAsync(PasteFileMethods.Append, new JsonObject { ["uploadId"] = _upload, ["offset"] = 0, ["data"] = Convert.ToBase64String(Uploaded) });
                return Expect(await PasteAsync(PasteFileMethods.End, new JsonObject { ["uploadId"] = _upload }));
            case "copy":
            {
                var copied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var goOn = _goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _files.DuringPlaceForTest = () => { copied.TrySetResult(); return goOn.Task; };
                _copy = PlaceAsync();
                await Task.WhenAny(copied.Task, _copy);
                return copied.Task.IsCompleted ? Reply.Done() : Reply.Fault($"nothing was copied: {await _copy}");
            }
            case "finish": return ExpectPlaced(await LetGoAsync());
            case "again": return ExpectPlaced(await PlaceAsync());
            case "edit":
                await File.WriteAllBytesAsync(_target, Edited);
                _edited = true;
                return Reply.Done();
            case "cancel":
            case "clear": return Expect(await GiveUpAsync());
            case "cancelMeanwhile":
            {
                var given = await GiveUpAsync();
                var copy = await LetGoAsync();
                return Code(given) is null ? Expect(copy, "unknown-upload") : Expect(given);
            }
            case "tooLate": return Expect(await PlaceAsync(), "unknown-upload");
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        if (machine == "Place")
        {
            if (_upload is null) return Reply.Ok("None");
            if (_copy is not null) return Reply.Ok(_copy.IsCompleted ? "Other(answered)" : "Copying");
            var known = Code(await PasteAsync(PasteFileMethods.Status, new JsonObject { ["uploadId"] = _upload })) is null;
            return Reply.Ok((known, _placed) switch
            {
                (true, false) => "Staged",
                (true, true) => "Placed",
                (false, false) => "Cancelled",
                (false, true) => "Cleared",
            });
        }
        var beside = Directory.GetFiles(_folder).Length - (File.Exists(_target) ? 1 : 0);
        if (beside != (_copy is null ? 0 : 1)) return Reply.Ok($"Other({beside} files beside it)");
        if (!File.Exists(_target)) return Reply.Ok("Gone");
        var there = await File.ReadAllBytesAsync(_target);
        if (there.AsSpan().SequenceEqual(Uploaded)) return Reply.Ok(_edited ? "Undone" : "New");
        return Reply.Ok(there.AsSpan().SequenceEqual(Older) ? "Older" : there.AsSpan().SequenceEqual(Edited) ? "Edited" : "Torn");
    }
}

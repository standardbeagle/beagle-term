using System.Formats.Tar;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/folder-place.kdl against the daemon's file.placeTree and paste.file* methods, on a real folder with two files.
///
/// Bindings:
///   upload                   paste.fileBegin, fileAppend, fileEnd
///   begin, goOn              file.placeTree, held when the file it is at has been copied beside its place
///   next, finish             the held copy is let go
///   fault                    the held copy fails as a disk does
///   again, tooLate           the same request once more
///   edit                     the first file is written to
///   cancel, cancelMeanwhile  paste.fileAbort; meanwhile, the held copy is let go after it and must be refused
/// Observed: paste.fileStatus and the pending request for the upload, and the folder for the files.
/// </summary>
sealed class FolderPlaceDriver : IScenarioDriver
{
    public const string Fixture = "two-dropped-files";
    private static readonly string[] Names = ["one", "two"];

    private readonly string _folder;
    private readonly Peer _window = new();
    private readonly PasteRpcHandler _paste;
    private readonly FileRpcHandler _files;
    private readonly SemaphoreSlim _held = new(0);
    private TaskCompletionSource? _goOn;
    private string? _upload;
    private Task<JsonElement>? _request;
    private string _at = "None";
    private bool _edited;

    public FolderPlaceDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _folder = Directory.CreateDirectory(Path.Combine(directory, "work")).FullName;
        foreach (var name in Names) File.WriteAllText(Path.Combine(_folder, name), Older(name));
        _paste = new PasteRpcHandler(Path.Combine(directory, "pasted-images"));
        _files = new FileRpcHandler { StagedUploads = _paste.StagedUploadOf, DuringPlaceForTest = HoldAsync };
    }

    public void Dispose()
    {
        _files.DuringPlaceForTest = null;
        _goOn?.TrySetResult();
    }

    private static string Older(string name) => $"{name}, as it was";
    private static string New(string name) => $"{name}, dropped";
    private static string Edited(string name) => $"{name}, dropped and edited";

    private Task HoldAsync()
    {
        var goOn = _goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _held.Release();
        return goOn.Task;
    }

    private Task<JsonElement> PasteAsync(string method, JsonObject args) => Rpc.CallAsync(_paste, _window, method, args);

    private Task<JsonElement> PlaceAsync()
        => Rpc.CallAsync(_files, _window, "file.placeTree", new JsonObject { ["path"] = _folder, ["uploadId"] = _upload });

    private static string? Code(JsonElement frame) => frame.TryGetProperty("error", out var e)
        ? e.TryGetProperty("data", out var d) && d.TryGetProperty("code", out var c) ? c.GetString() : "error"
        : null;

    private static Reply Expect(JsonElement frame, string? code = null)
        => Code(frame) == code ? Reply.Done() : Reply.Fault($"expected {code ?? "a result"}, got {frame}");

    /// <summary>Waits until the request has copied another file, or was answered, which is a fault here.</summary>
    private async Task<Reply> CopiedAsync(string at)
    {
        var held = _held.WaitAsync();
        await Task.WhenAny(held, _request!);
        if (!held.IsCompleted) return Reply.Fault($"nothing was copied: {await _request!}");
        _at = at;
        return Reply.Done();
    }

    private async Task<JsonElement> AnswerAsync()
    {
        var frame = await _request!;
        _request = null;
        return frame;
    }

    private Reply ExpectBoth(JsonElement frame)
    {
        if (Code(frame) is not null) return Expect(frame);
        _at = "Placed";
        var files = frame.GetProperty("result").GetProperty("files").GetInt32();
        return files == Names.Length ? Reply.Done() : Reply.Fault($"it says {files} files");
    }

    private static byte[] Archive()
    {
        using var into = new MemoryStream();
        using (var writer = new TarWriter(into, leaveOpen: true))
            foreach (var name in Names)
                writer.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(New(name))) });
        return into.ToArray();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "upload":
            {
                var bytes = Archive();
                _upload = (await PasteAsync(PasteFileMethods.Begin, new JsonObject { ["name"] = "dropped.tar", ["size"] = bytes.Length, ["toPlace"] = true }))
                    .GetProperty("result").GetProperty("uploadId").GetString()!;
                await PasteAsync(PasteFileMethods.Append, new JsonObject { ["uploadId"] = _upload, ["offset"] = 0, ["data"] = Convert.ToBase64String(bytes) });
                _at = "Staged";
                return Expect(await PasteAsync(PasteFileMethods.End, new JsonObject { ["uploadId"] = _upload }));
            }
            case "begin":
                _request = PlaceAsync();
                return await CopiedAsync("First");
            case "goOn":
                _request = PlaceAsync();
                return await CopiedAsync("Second");
            case "next":
                _goOn!.TrySetResult();
                return await CopiedAsync("Second");
            case "finish":
                _goOn!.TrySetResult();
                return ExpectBoth(await AnswerAsync());
            case "fault":
                _goOn!.TrySetException(new IOException("the disk failed"));
                _at = "Halted";
                return Code(await AnswerAsync()) is null ? Reply.Fault("a failed copy was answered with a yes") : Reply.Done();
            case "again": return ExpectBoth(await PlaceAsync());
            case "edit":
                await File.WriteAllTextAsync(Path.Combine(_folder, Names[0]), Edited(Names[0]));
                _edited = true;
                return Reply.Done();
            case "cancel":
            case "cancelMeanwhile":
            {
                var given = await PasteAsync(PasteFileMethods.Abort, new JsonObject { ["uploadId"] = _upload });
                _at = "Cancelled";
                if (Code(given) is not null) return Expect(given);
                if (_request is null) return Reply.Done();
                _goOn!.TrySetResult();
                return Expect(await AnswerAsync(), "unknown-upload");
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
            var known = Code(await PasteAsync(PasteFileMethods.Status, new JsonObject { ["uploadId"] = _upload })) is null;
            if (known == (_at == "Cancelled")) return Reply.Ok($"Other({(known ? "still" : "not")} known)");
            if (_request is { IsCompleted: true }) return Reply.Ok("Other(answered)");
            return Reply.Ok(_at);
        }
        var beside = Directory.GetFileSystemEntries(_folder).Length - Names.Length;
        if (beside != (_request is null ? 0 : 1)) return Reply.Ok($"Other({beside} files beside them)");
        var path = Path.Combine(_folder, instance);
        var there = File.Exists(path) ? await File.ReadAllTextAsync(path) : null;
        if (there == New(instance)) return Reply.Ok(_edited && instance == Names[0] ? "Undone" : "New");
        return Reply.Ok(there == Older(instance) ? "Older" : there == Edited(instance) ? "Edited" : "Torn");
    }
}

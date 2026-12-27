using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Files to and from a terminal's host, the same way from the desktop window and from a paired phone
/// (docs/design/web-client/DESIGN.md, "Files"). Each request is routed like every read — to the daemon that owns the
/// terminal, named by <c>sessionManagerId</c> (a session manager's id, or a remote host's route id), else this
/// computer's — and the daemon does the work and makes the decisions: where an attached file goes and what its name
/// becomes, how its path is typed at a prompt, what a relative path means, and whether there is room.
///
/// <list type="bullet">
/// <item><c>files:uploadBegin {name, size}</c> → <c>paste.fileBegin</c>; <c>files:uploadChunk {uploadId, offset,
/// data}</c> → <c>paste.fileAppend</c>; <c>files:uploadStatus {uploadId}</c> → <c>paste.fileStatus</c>, how far it is after a lost
/// connection; <c>files:uploadEnd {uploadId}</c> → <c>paste.fileEnd</c>, answered with
/// <c>{path, bytes, insert, name}</c>; <c>files:uploadAbort {uploadId}</c>. A file dropped or pasted into a terminal,
/// or chosen with the phone's attach button: it lands on the terminal's host and the client types <c>insert</c> at
/// the prompt — through the terminal itself on the desktop, through <c>screen:input</c> (the device's typing rules)
/// on a phone. In chunks, so no hop ever holds a large file as one message.</item>
/// <item><c>files:placeTree {targetDir, size | uploadId}</c> → <c>file.placeTree</c>: unpacks an upload begun with <c>toPlace: true</c>, a
/// tar of what was dropped, into a folder. The desktop window's only: on no list of <c>DeviceGate</c>.</item>
/// <item><c>files:download {path, processId?, offset?}</c> → <c>file.serve {offset, length}</c>: one slice
/// of a file on the host, with its whole length, for the phone's image preview. A path printed in a terminal (with its
/// <c>processId</c>) is first resolved by that host's daemon (<c>process.resolvePath</c>), as a desktop click is; the
/// reply carries the resolved <c>path</c>, which later slices name. Saving is <c>transfer:download</c> on the desktop and an HTTP download on a phone (<c>WebDownloads</c>), neither with a cap.</item>
/// </list>
///
/// <para>
/// On the web host these are the <c>files</c> scope's (<c>DeviceGate</c>), off until the user grants it, and their
/// replies go to the asking socket only (<c>DeviceSocketHub</c>): a file's bytes are never broadcast to another
/// device. Refusals pass on the daemon's allowlisted words and its <c>code</c>.
/// </para>
/// </summary>
internal sealed partial class FileTransferHandler : IMessageHandler
{
    private const int MaxIdChars = 128;
    private const int MaxNameChars = 512;
    private const int MaxForChars = 400;
    private const int MaxTypeChars = 160;
    private const int MaxPathChars = 4096;
    /// <summary>One download slice. Outbound frames are not bounded like a device's inbound ones; this keeps each modest.</summary>
    internal const int DownloadSliceBytes = 1024 * 1024;
    /// <summary>One upload chunk's base64, as the daemon bounds it (<c>PasteRpcHandler.MaxChunkBytes</c>, 192 KB).</summary>
    private const int MaxChunkBase64Chars = 4 * ((192 * 1024 + 2) / 3);

    private readonly MessageSender _sender;
    private readonly BridgeRequestPipeline _pipeline;
    private readonly Func<string?> _defaultSessionManagerId;
    private readonly Func<string> _saveDirectory;

    public FileTransferHandler(MessageSender sender, SessionManagerBridgeResolver routes, Func<string?> defaultSessionManagerId,
        Func<string>? saveDirectory = null)
        : this(sender, new BridgeRequestPipeline(routes, (_, _) => { }, nameof(FileTransferHandler)), defaultSessionManagerId, saveDirectory) { }

    internal FileTransferHandler(MessageSender sender, BridgeRequestPipeline pipeline, Func<string?> defaultSessionManagerId,
        Func<string>? saveDirectory = null)
    {
        _sender = sender;
        _pipeline = pipeline;
        // A host that did not answer is not a refusal: the page asks how far the upload is and goes on.
        _pipeline.NamesUnreachable = true;
        _defaultSessionManagerId = defaultSessionManagerId;
        _saveDirectory = saveDirectory ?? DefaultSaveDirectory;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("files:uploadBegin", HandleBeginAsync);
        register("files:uploadChunk", HandleChunkAsync);
        register("files:uploadStatus", HandleStatusAsync);
        register("files:uploadEnd", HandleEndAsync);
        register("files:uploadAbort", HandleAbortAsync);
        register("files:placeTree", HandlePlaceTreeAsync);
        register("files:download", HandleDownloadAsync);
        register("files:saveLocal", HandleSaveLocalAsync);
        RegisterBrowse(register);
    }

    private (string? SessionManagerId, ReplyScope Scope) Begin(string method, JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var sessionManagerId = ids.RoutingSessionId ?? _defaultSessionManagerId();
        return (sessionManagerId, ReplyScope.ForMethod(_sender, method, ids));
    }

    /// <summary>
    /// One upload step, to the named session's own host or nowhere. An id that is not registered now (its session server was
    /// replaced, this program started again) has this computer's route, which would take the file and call it done.
    /// Refused as not answered: the page waits, and goes on once the session is back.
    /// </summary>
    private Task<BridgeReply> SendUploadAsync(string? sessionManagerId, string rpcMethod, Dictionary<string, object?> args, ReplyScope scope)
    {
        var route = _pipeline.RouteFor(sessionManagerId);
        if (route.IsKnown && route.RetiredWithDaemon is null) return _pipeline.SendHostWorkAsync(sessionManagerId, rpcMethod, args, scope);
        scope.Error("The computer this chat runs on is not connected now.", BridgeRequestPipeline.Unreachable);
        return Task.FromResult(BridgeReply.AnsweredReply);
    }

    private static string? Str(JsonElement payload, string name, int max) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
        && el.GetString() is { Length: > 0 } s && s.Length <= max ? s : null;

    private static long? Long(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
        && el.TryGetInt64(out var v) && v >= 0 ? v : null;

    private async Task HandleBeginAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:uploadBegin", payload);
        if (Str(payload, "name", MaxNameChars) is not { } name || Long(payload, "size") is not { } size)
        {
            scope.Error("Missing 'name' or 'size'", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["name"] = name, ["size"] = size };
        // The question it is attached to, and its type: only a file for an answer has them.
        if (Str(payload, "for", MaxForChars) is { } question) args["for"] = question;
        if (Str(payload, "type", MaxTypeChars) is { } type) args["type"] = type;
        // A copy on its way into a folder (files:placeTree), not a file somebody works with.
        if (payload.TryGetProperty("toPlace", out var toPlace) && toPlace.ValueKind == JsonValueKind.True) args["toPlace"] = true;
        var reply = await SendUploadAsync(sm, PasteFileMethods.Begin, args, scope);
        if (Refused(reply, scope, PasteFileMethods.Begin)) return;
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(PasteFileMethods.Begin));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["uploadId"] = StrOf(result, "uploadId"),
            ["chunkBytes"] = result.TryGetProperty("chunkBytes", out var c) && c.TryGetInt32(out var n) ? n : null,
            ["forAnswer"] = result.TryGetProperty("forAnswer", out var a) && a.ValueKind == JsonValueKind.True,
        });
    }

    private async Task HandleChunkAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:uploadChunk", payload);
        if (Str(payload, "uploadId", MaxIdChars) is not { } id || Long(payload, "offset") is not { } offset
            || Str(payload, "data", MaxChunkBase64Chars) is not { } data)
        {
            scope.Error("Missing 'uploadId', 'offset' or 'data'", "bad-request");
            return;
        }
        var reply = await SendUploadAsync(sm, PasteFileMethods.Append,
            new Dictionary<string, object?> { ["uploadId"] = id, ["offset"] = offset, ["data"] = data }, scope);
        if (Refused(reply, scope, PasteFileMethods.Append)) return;
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult(PasteFileMethods.Append));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["uploadId"] = id,
            ["received"] = result.TryGetProperty("received", out var r) && r.TryGetInt64(out var n) ? n : null,
        });
    }

    private async Task HandleStatusAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:uploadStatus", payload);
        if (Str(payload, "uploadId", MaxIdChars) is not { } id)
        {
            scope.Error("Missing 'uploadId'", "bad-request");
            return;
        }
        var reply = await SendUploadAsync(sm, PasteFileMethods.Status, new Dictionary<string, object?> { ["uploadId"] = id }, scope);
        if (Refused(reply, scope, PasteFileMethods.Status)) return;
        if (!reply.TryGetResult(out var result) || !result.TryGetProperty("received", out var r) || !r.TryGetInt64(out var received))
        {
            scope.Error(BridgeRefusals.NoResult(PasteFileMethods.Status));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal) { ["uploadId"] = id, ["received"] = received });
    }

    private async Task HandleEndAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:uploadEnd", payload);
        if (Str(payload, "uploadId", MaxIdChars) is not { } id)
        {
            scope.Error("Missing 'uploadId'", "bad-request");
            return;
        }
        var reply = await SendUploadAsync(sm, PasteFileMethods.End, new Dictionary<string, object?> { ["uploadId"] = id }, scope);
        if (Refused(reply, scope, PasteFileMethods.End)) return;
        if (!reply.TryGetResult(out var result) || StrOf(result, "path") is not { } path)
        {
            scope.Error(BridgeRefusals.NoResult(PasteFileMethods.End));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["uploadId"] = id,
            ["path"] = path,
            ["insert"] = StrOf(result, "insert") ?? path,
            ["name"] = StrOf(result, "name"),
            ["bytes"] = result.TryGetProperty("bytes", out var b) && b.TryGetInt64(out var n) ? n : null,
        });
    }

    private async Task HandleAbortAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:uploadAbort", payload);
        if (Str(payload, "uploadId", MaxIdChars) is not { } id)
        {
            scope.Error("Missing 'uploadId'", "bad-request");
            return;
        }
        var reply = await SendUploadAsync(sm, PasteFileMethods.Abort, new Dictionary<string, object?> { ["uploadId"] = id }, scope);
        if (Refused(reply, scope, PasteFileMethods.Abort)) return;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["uploadId"] = id,
            ["aborted"] = reply.TryGetResult(out var r) && r.TryGetProperty("aborted", out var a) && a.ValueKind == JsonValueKind.True,
        });
    }

    private async Task HandlePlaceTreeAsync(JsonElement payload)
    {
        const string method = "file.placeTree";
        var (sm, scope) = Begin("files:placeTree", payload);
        var uploadId = Str(payload, "uploadId", MaxIdChars);
        if (Str(payload, "targetDir", MaxPathChars) is not { } targetDir || (uploadId is null && Long(payload, "size") is null))
        {
            scope.Error("Missing 'targetDir', or 'uploadId' or 'size'", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["path"] = targetDir };
        if (uploadId is not null) args["uploadId"] = uploadId;
        else args["size"] = Long(payload, "size");
        // What a relative path is relative to.
        if (sm is not null) args["sessionManagerId"] = sm;
        var reply = await SendUploadAsync(sm, method, args, scope);
        if (Refused(reply, scope, method)) return;
        if (!reply.TryGetResult(out var result) || StrOf(result, "path") is not { } path)
        {
            scope.Error(BridgeRefusals.NoResult(method));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = path,
            ["files"] = result.TryGetProperty("files", out var f) && f.TryGetInt32(out var files) ? files : null,
            ["bytes"] = result.TryGetProperty("bytes", out var b) && b.TryGetInt64(out var bytes) ? bytes : null,
        });
    }

    private async Task HandleDownloadAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:download", payload);
        if (Str(payload, "path", MaxPathChars) is not { } path)
        {
            scope.Error("Missing 'path'", "bad-request");
            return;
        }
        var offset = Long(payload, "offset") ?? 0;
        // A path a terminal printed means what the terminal's host says it means (process.resolvePath: the working
        // directory of each process under the terminal, deepest first) — the same answer a desktop click gets.
        if (Str(payload, "processId", MaxIdChars) is { } processId)
        {
            var resolved = await _pipeline.SendHostWorkAsync(sm, "process.resolvePath",
                new Dictionary<string, object?> { ["path"] = path, ["processId"] = processId }, scope);
            if (Refused(resolved, scope, "process.resolvePath")) return;
            if (!resolved.TryGetResult(out var r) || StrOf(r, "path") is not { } absolute)
            {
                scope.Error(BridgeRefusals.NoResult("process.resolvePath"));
                return;
            }
            if (!(r.TryGetProperty("exists", out var e) && e.ValueKind == JsonValueKind.True))
            {
                scope.Error($"File not found: {path}", "not-found");
                return;
            }
            path = absolute;
        }
        var args = new Dictionary<string, object?>
        {
            ["path"] = path,
            ["offset"] = offset,
            ["length"] = DownloadSliceBytes,
        };
        var reply = await _pipeline.SendHostWorkAsync(sm, "file.serve", args, scope);
        if (Refused(reply, scope, "file.serve")) return;
        if (!reply.TryGetResult(out var result) || StrOf(result, "content") is not { } content)
        {
            scope.Error(BridgeRefusals.NoResult("file.serve"));
            return;
        }
        var name = path.Replace('\\', '/').TrimEnd('/').Split('/').LastOrDefault() is { Length: > 0 } last ? last : "download";
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = path,
            ["name"] = name,
            ["mimeType"] = StrOf(result, "mimeType") ?? "application/octet-stream",
            ["offset"] = offset,
            ["size"] = result.TryGetProperty("size", out var s) && s.TryGetInt64(out var sz) ? sz : 0,
            ["totalSize"] = result.TryGetProperty("totalSize", out var t) && t.TryGetInt64(out var tot) ? tot : 0,
            ["data"] = content,
        });
    }

    /// <summary>A daemon refusal answered with its allowlisted words and its code; true when refused (or already answered).</summary>
    private static bool Refused(BridgeReply reply, ReplyScope scope, string rpcMethod)
    {
        if (reply.Answered) return true;
        if (!reply.IsRefused) return false;
        var refusal = reply.Refusal!;
        if (refusal.Code == BeagleTerm.Terminal.JsonRpcProtocol.MethodNotFound)
        {
            scope.Error("BeagleTerm on that host is too old to transfer files. Update it, then try again.", "too-old");
            return true;
        }
        scope.Error(refusal.Message ?? $"{rpcMethod} failed",
            BridgeRefusals.IsUpgrading(refusal) ? BridgeRefusals.UpgradingCode : BridgeRefusals.DataString(refusal, "code"));
        return true;
    }

    private static string? StrOf(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// A phone's file browser, viewer and editor (docs/design/web-client/DESIGN.md, "Files"): thin relays to the daemon
/// capabilities the desktop's file tree, viewer and editor already use — nothing here lists, reads, decodes or compares
/// a file. Routed like every other <c>files:*</c> request, so a host's route id reaches its daemon and the replies go
/// to the asking socket only.
///
/// <list type="bullet">
/// <item><c>files:locate {processId?, path?}</c> → <c>process.resolvePath</c>: where a terminal stands (its deepest
/// process's working directory), or what a path it printed names. Where the browser opens.</item>
/// <item><c>files:list {path}</c> → <c>filetree.list {depth: 1}</c>: one directory's entries.</item>
/// <item><c>files:read {path, maxBytes?}</c> → <c>file.read</c>: the text, its real byte length, whether it was cut at
/// <c>maxBytes</c> (never silently), and — for a whole file — its content version, encoding and newline, which a save
/// sends back. The daemon says when a file is not text (<c>unsupportedReason</c>).</item>
/// <item><c>files:write {path, content, expectedVersion, textEncoding?, newline?}</c> → <c>file.write</c>: a save
/// that the daemon refuses with a <c>conflict</c> when the file is no longer the version that was read. A phone's
/// save always names that version: an unconditional write is not offered on this road.</item>
/// <item><c>files:complete {cwd, query}</c> → <c>file.complete</c>: the files under an agent's folder that a half-typed
/// name can mean, without what git ignores. The message box of a chat offers them after <c>@</c>.</item>
/// </list>
///
/// <para>
/// On the web host the reads are the <c>files</c> scope's (a download already reads any file the user can); a write
/// is <c>files</c> AND Full terminal, since writing any file the user can is as much power as typing into a shell
/// (<c>DeviceGate.Refuse</c>).
/// </para>
/// </summary>
internal sealed partial class FileTransferHandler
{
    /// <summary>A phone's save: what one 256 KB inbound frame carries with room for JSON escaping (checked again by the gate).</summary>
    internal const int MaxWriteChars = 192 * 1024;

    private void RegisterBrowse(Action<string, Func<JsonElement, Task>> register)
    {
        register("files:locate", HandleLocateAsync);
        register("files:list", HandleListAsync);
        register("files:read", HandleReadAsync);
        register("files:write", HandleWriteAsync);
        register("files:complete", HandleCompleteAsync);
    }

    private async Task HandleLocateAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:locate", payload);
        var processId = Str(payload, "processId", MaxIdChars);
        var asked = Str(payload, "path", MaxPathChars);
        var args = new Dictionary<string, object?> { ["path"] = asked ?? (processId is null ? "~" : ".") };
        if (processId is not null) args["processId"] = processId;
        if (await ResolveAsync(sm, args, scope) is not { } found) return;
        // A terminal that stands nowhere the host can see (a host with no /proc, a process gone): its user's home.
        if (!found.Exists && asked is null && processId is not null
            && await ResolveAsync(sm, new Dictionary<string, object?> { ["path"] = "~" }, scope) is { } home)
            found = home;
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = found.Path,
            ["exists"] = found.Exists,
        });
    }

    /// <summary>The host's answer to <c>process.resolvePath</c>, or null when the request has been answered with a failure.</summary>
    private async Task<(string Path, bool Exists)?> ResolveAsync(string? sm, Dictionary<string, object?> args, ReplyScope scope)
    {
        var reply = await _pipeline.SendHostWorkAsync(sm, "process.resolvePath", args, scope);
        if (Refused(reply, scope, "process.resolvePath")) return null;
        if (!reply.TryGetResult(out var r) || StrOf(r, "path") is not { } path)
        {
            scope.Error(BridgeRefusals.NoResult("process.resolvePath"));
            return null;
        }
        return (path, r.TryGetProperty("exists", out var e) && e.ValueKind == JsonValueKind.True);
    }

    private async Task HandleListAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:list", payload);
        if (Str(payload, "path", MaxPathChars) is not { } path)
        {
            scope.Error("Missing 'path'", "bad-request");
            return;
        }
        var reply = await _pipeline.SendHostWorkAsync(sm, "filetree.list", new Dictionary<string, object?> { ["path"] = path, ["depth"] = 1 }, scope);
        if (Refused(reply, scope, "filetree.list")) return;
        if (!reply.TryGetResult(out var result))
        {
            scope.Error(BridgeRefusals.NoResult("filetree.list"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = path,
            ["entries"] = result.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array ? entries.Clone() : null,
            ["truncated"] = result.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True,
        });
    }

    private async Task HandleCompleteAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:complete", payload);
        if (Str(payload, "cwd", MaxPathChars) is not { } cwd)
        {
            scope.Error("Missing 'cwd'", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["cwd"] = cwd, ["query"] = Str(payload, "query", MaxPathChars) ?? "" };
        var reply = await _pipeline.SendHostWorkAsync(sm, "file.complete", args, scope);
        if (Refused(reply, scope, "file.complete")) return;
        if (!reply.TryGetResult(out var r))
        {
            scope.Error(BridgeRefusals.NoResult("file.complete"));
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["files"] = r.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array ? files.Clone() : null,
            ["truncated"] = r.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True,
        });
    }

    private async Task HandleReadAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:read", payload);
        if (Str(payload, "path", MaxPathChars) is not { } path)
        {
            scope.Error("Missing 'path'", "bad-request");
            return;
        }
        var args = new Dictionary<string, object?> { ["path"] = path };
        if (Long(payload, "maxBytes") is { } maxBytes and > 0) args["maxBytes"] = maxBytes;
        var reply = await _pipeline.SendHostWorkAsync(sm, "file.read", args, scope);
        if (Refused(reply, scope, "file.read")) return;
        if (!reply.TryGetResult(out var r))
        {
            scope.Error(BridgeRefusals.NoResult("file.read"));
            return;
        }
        if (r.TryGetProperty("isNew", out var isNew) && isNew.ValueKind == JsonValueKind.True)
        {
            // file.read answers a missing path as a new, empty file (an editor's "create"); a browser asked for one
            // that is there.
            scope.Error($"File not found: {path}", "not-found");
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = StrOf(r, "path") ?? path,
            ["content"] = StrOf(r, "content") ?? "",
            ["size"] = r.TryGetProperty("size", out var s) && s.TryGetInt64(out var size) ? size : 0,
            ["truncated"] = r.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True,
            ["version"] = StrOf(r, "version"),
            ["textEncoding"] = StrOf(r, "textEncoding"),
            ["newline"] = StrOf(r, "newline"),
            ["mixedNewlines"] = r.TryGetProperty("mixedNewlines", out var m) && m.ValueKind == JsonValueKind.True,
            ["editable"] = r.TryGetProperty("editable", out var ed) && ed.ValueKind == JsonValueKind.True,
            ["unsupportedReason"] = StrOf(r, "unsupportedReason"),
        });
    }

    private async Task HandleWriteAsync(JsonElement payload)
    {
        var (sm, scope) = Begin("files:write", payload);
        if (Str(payload, "path", MaxPathChars) is not { } path
            || Str(payload, "expectedVersion", MaxIdChars) is not { } expectedVersion
            || payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("content", out var c)
            || c.ValueKind != JsonValueKind.String)
        {
            scope.Error("Missing 'path', 'content' or 'expectedVersion'", "bad-request");
            return;
        }
        var content = c.GetString()!;
        if (content.Length > MaxWriteChars)
        {
            scope.Error("It is too large to save from a phone.", "too-large");
            return;
        }
        var args = new Dictionary<string, object?>
        {
            ["path"] = path,
            ["content"] = content,
            ["encoding"] = "utf8",
            ["expectedVersion"] = expectedVersion,
        };
        if (Str(payload, "textEncoding", MaxIdChars) is { } textEncoding) args["textEncoding"] = textEncoding;
        if (Str(payload, "newline", MaxIdChars) is { } newline) args["newline"] = newline;
        var reply = await _pipeline.SendHostWorkAsync(sm, "file.write", args, scope);
        if (Refused(reply, scope, "file.write")) return;
        if (!reply.TryGetResult(out var r))
        {
            scope.Error(BridgeRefusals.NoResult("file.write"));
            return;
        }
        if (r.TryGetProperty("conflict", out var conflict) && conflict.ValueKind == JsonValueKind.Object)
        {
            // Not a failure: nothing was written and the phone keeps its draft. The reply says so, and why.
            scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["path"] = StrOf(r, "path") ?? path,
                ["conflict"] = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["reason"] = StrOf(conflict, "reason"),
                    ["currentVersion"] = StrOf(conflict, "currentVersion"),
                },
            });
            return;
        }
        scope.Result(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["path"] = StrOf(r, "path") ?? path,
            ["success"] = r.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True,
            ["version"] = StrOf(r, "version"),
        });
    }
}

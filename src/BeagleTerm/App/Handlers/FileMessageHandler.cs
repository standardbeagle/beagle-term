using System.Text.Json;
using BeagleTerm.PowerShell;

using BeagleTerm.Sessions;

namespace BeagleTerm.App.Handlers;

internal sealed class FileMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionManager _sessionManager;
    private readonly SessionContextManager _sessionContextManager;
    private readonly Func<string?, ISessionContext> _contextResolver;

    public FileMessageHandler(MessageSender sender, SessionManager sessionManager,
        SessionContextManager sessionContextManager)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = sessionContextManager;
        _contextResolver = GetContext;
    }

    /// <summary>
    /// Test-only constructor that accepts a custom context resolver.
    /// </summary>
    internal FileMessageHandler(
        MessageSender sender,
        SessionManager sessionManager,
        Func<string?, ISessionContext> contextResolver)
    {
        _sender = sender;
        _sessionManager = sessionManager;
        _sessionContextManager = null!;
        _contextResolver = contextResolver;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        // file:openInExplorer / file:open / file:openTerminal are deliberately absent. They were
        // registered but never sent by any frontend, and were wrong by construction: each took a
        // raw path with no sessionId and acted on the GUI's own machine, so the first caller from
        // a remote file tree would have launched explorer.exe on a path that exists only on the
        // session host. Reintroducing "reveal in file manager" means routing it through the
        // session like every other file operation here, not restoring these.
        register("file:read", HandleFileRead);
        register("file:write", HandleFileWrite);
    }

    private async Task HandleFileRead(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        // Every reply echoes every id the request carried (RequestIds.MergeInto): it used to echo
        // `requestId` alone, as "" when absent — an empty id that matches any other empty id.
        var ids = RequestIds.From(payload);
        var sessionId = ids.RoutingSessionId;

        try
        {
            var context = _contextResolver(sessionId);
            var read = await context.Files.ReadFileAsync(path, await ResolveCwdAsync(context, path));

            if (read.Error != null)
                Reply("file:read:result", ids, new() { ["error"] = read.Error });
            else
                Reply("file:read:result", ids, new()
                {
                    ["content"] = read.Content,
                    ["isNew"] = read.IsNew,
                    // The file's identity on the session's host. The editor pins it and addresses
                    // every later read and save by it, so a relative path is resolved exactly once.
                    ["resolvedPath"] = read.ResolvedPath,
                    ["version"] = read.Version,
                    ["textEncoding"] = read.TextEncoding,
                    ["newline"] = read.Newline,
                    ["mixedNewlines"] = read.MixedNewlines,
                    ["editable"] = read.Editable,
                    ["unsupportedReason"] = read.UnsupportedReason,
                });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FileMessageHandler] HandleFileRead failed: {ex}");
            Reply("file:read:result", ids, new() { ["error"] = ErrorSanitizer.ForClient(ex) });
        }
    }

    private async Task HandleFileWrite(JsonElement payload)
    {
        var path = payload.GetProperty("path").GetString()!;
        var content = payload.GetProperty("content").GetString() ?? "";
        // Every reply echoes every id the request carried (RequestIds.MergeInto): it used to echo
        // `requestId` alone, as "" when absent — an empty id that matches any other empty id.
        var ids = RequestIds.From(payload);
        var sessionId = ids.RoutingSessionId;
        var request = new FileEditWriteRequest(content)
        {
            ExpectedVersion = OptionalString(payload, "expectedVersion"),
            TextEncoding = OptionalString(payload, "textEncoding"),
            Newline = OptionalString(payload, "newline"),
        };

        try
        {
            var context = _contextResolver(sessionId);
            var write = await context.Files.WriteFileAsync(path, await ResolveCwdAsync(context, path), request);

            if (write.Conflict is { } conflict)
                // Not an error and not a success: nothing was written and the draft is intact. It
                // carries no `success` field, so the frontend's RPC layer hands it to the editor as
                // a result to branch on rather than as a generic failure string.
                Reply("file:write:result", ids, new()
                {
                    ["conflict"] = new Dictionary<string, object?>
                    {
                        ["reason"] = conflict.Reason,
                        ["currentVersion"] = conflict.CurrentVersion,
                    },
                    ["path"] = write.Path,
                });
            else if (write.Error != null)
                Reply("file:write:result", ids, new() { ["error"] = write.Error });
            else
                Reply("file:write:result", ids, new()
                {
                    ["success"] = write.Success, ["path"] = write.Path, ["version"] = write.Version,
                });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[FileMessageHandler] HandleFileWrite failed: {ex}");
            Reply("file:write:result", ids, new() { ["error"] = ErrorSanitizer.ForClient(ex) });
        }
    }

    private void Reply(string type, RequestIds ids, Dictionary<string, object?> fields)
        => _sender.ReplyAs(type, ids, fields);

    private static string? OptionalString(JsonElement payload, string name)
        => payload.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(el.GetString()) ? el.GetString() : null;

    /// <summary>
    /// Working directory a RELATIVE path should resolve against, asked of the session itself.
    ///
    /// <para>
    /// The client no longer sends one. It used to send its own copy, which is the GUI's cache of
    /// a value the session server owns — stale whenever a <c>cd</c> had not yet round-tripped, and
    /// meaningless on a remote host. The context knows its canonical
    /// <see cref="BridgeSessionContext.SessionManagerId"/>, so it can ask regardless of which
    /// id-space the caller addressed it by.
    /// </para>
    /// <para>
    /// An absolute path needs no cwd, so the round trip is skipped for one. "Absolute" is checked
    /// in BOTH dialects deliberately: this runs before we know the session's platform, and a path
    /// absolute under either convention cannot need a working directory. The rare path that is
    /// absolute in one and relative in the other costs an unnecessary lookup, never a wrong answer.
    /// </para>
    /// </summary>
    private static async Task<string?> ResolveCwdAsync(ISessionContext context, string path)
    {
        if (PathDialect.Posix().IsAbsolute(path) || PathDialect.Windows().IsAbsolute(path))
            return null;

        if (context is not BridgeSessionContext bridge)
            return null;

        var location = await bridge.GetSessionLocationAsync(bridge.SessionManagerId);
        return location?.AbsoluteCwd;
    }

    /// <summary>
    /// Get the session context for the given session ID, or the default local context.
    /// </summary>
    private ISessionContext GetContext(string? sessionId)
    {
        return _sessionContextManager.GetContextForSession(sessionId);
    }
}

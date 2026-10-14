using System.Text.Json;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

internal sealed class EnvironmentHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly SessionContextManager _sessionContextManager;
    private readonly JsonSerializerOptions _jsonOptions;

    public EnvironmentHandler(MessageSender sender, SessionContextManager sessionContextManager, JsonSerializerOptions jsonOptions)
    {
        _sender = sender;
        _sessionContextManager = sessionContextManager;
        _jsonOptions = jsonOptions;
    }

    /// <remarks>
    /// These handlers are dispatched with <c>Task.Run</c> rather than executed inline.
    ///
    /// Every one of them ends in a blocking bridge RPC — <c>ISessionContext</c> exposes
    /// synchronous methods whose bridge implementation is sync-over-async
    /// (<c>...Async().GetAwaiter().GetResult()</c>). An async method runs on its CALLER's
    /// thread until the first genuine await, and returning <c>Task.CompletedTask</c> means
    /// there never is one — so running these inline blocked the transport READ thread for
    /// the full duration of the round trip. Profiling measured <c>getEnvironment</c>
    /// holding that thread for 1.18s against a local session, during which no other
    /// frontend message — including keystrokes — could even be read.
    ///
    /// Offloading to the pool returns to the read loop immediately. The blocking call still
    /// happens, just not where it stalls every other message. The real fix is an async
    /// <c>ISessionContext</c>; this removes the head-of-line blocking without that refactor.
    /// Exception behaviour is unchanged: a throw surfaces through the returned Task into
    /// the dispatcher's existing catch.
    /// </remarks>
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("getEnvironment", p => Task.Run(() => HandleGetEnvironment(p)));
        register("env:list", p => Task.Run(() => HandleEnvList(p)));
        register("env:set", p => Task.Run(() => HandleEnvSet(p)));
        register("env:delete", p => Task.Run(() => HandleEnvDelete(p)));
    }

    /// <summary>
    /// Resolves the session a request named (or the local one when it named none), or answers
    /// the request with <c>{method}:error</c> and returns null. An unknown id is a client error
    /// to report on the request's own correlation id — never a reason to answer for a different
    /// session, which is what the old <c>GetContext(sessionId ?? "default")</c> did (and threw,
    /// since nothing registers "default").
    /// </summary>
    private ISessionContext? ResolveOrReply(string method, RequestIds ids)
    {
        try
        {
            // Either spelling (RoutingSessionId): a request naming its session as
            // `sessionManagerId` used to read and edit the LOCAL session's environment.
            return _sessionContextManager.GetContextForSession(ids.RoutingSessionId);
        }
        catch (UnknownSessionException ex)
        {
            DiagnosticLog.Log($"[EnvironmentHandler] {method}: {ex.Message}");
            _sender.ReplyError(method, ids, ErrorSanitizer.ForClient(ex));
            return null;
        }
        catch (InvalidOperationException ex)
        {
            // No session named and no local one registered yet. environment.svelte.ts asks at
            // startup, ahead of createSession, so this is routine — answer on the request's own
            // error type instead of letting it surface as a generic handler_error.
            DiagnosticLog.Log($"[EnvironmentHandler] {method}: local session not available: {ex.Message}");
            _sender.ReplyError(method, ids, HandlerErrors.NoLocalSessionYet);
            return null;
        }
    }

    private void HandleGetEnvironment(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (ResolveOrReply("getEnvironment", ids) is not { } context) return;
        SendEnvironment(context, ids.RoutingSessionId, ids);
    }

    /// <summary>
    /// Emits <c>environment:info</c> for <paramref name="sessionId"/>. A request passes its ids
    /// so the reply is routable; the unsolicited refresh after an env mutation passes none.
    /// </summary>
    private void SendEnvironment(ISessionContext context, string? sessionId, RequestIds ids)
    {
        var env = context.GetEnvironmentInfo();

        // Serialize env to JsonElement, then merge with sessionId to avoid manual property list.
        // Use the shared camelCase options so keys match the message contract (cwd, home,
        // powerShellVersion, …); the default policy emits PascalCase, which the frontend
        // reads as undefined (status bar stuck on "Loading...").
        var envJson = JsonSerializer.SerializeToElement(env, _jsonOptions);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in envJson.EnumerateObject())
            fields[property.Name] = property.Value;
        // Written as a JSON element so a null session id still lands on the wire as `null`
        // (the frontend scopes env state per session and reads the key either way).
        fields["sessionId"] = JsonSerializer.SerializeToElement(sessionId);

        _sender.ReplyAs("environment:info", ids, fields);
    }

    private void HandleEnvList(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (ResolveOrReply("env:list", ids) is not { } context) return;
        var envVars = context.GetEnvironmentVariables();

        var sortedVars = envVars
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new { name = kv.Key, value = kv.Value })
            .ToList();

        _sender.Reply("env:list", ids, new Dictionary<string, object?> { ["variables"] = sortedVars });
    }

    private void HandleEnvSet(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var name = payload.GetProperty("name").GetString()!;
        var value = payload.GetProperty("value").GetString() ?? "";

        if (ResolveOrReply("env:set", ids) is not { } context) return;
        var success = context.SetEnvironmentVariable(name, value);

        _sender.Reply("env:set", ids, new Dictionary<string, object?>
        {
            ["name"] = name, ["value"] = value, ["success"] = success,
        });

        if (success)
        {
            SendEnvironment(context, ids.RoutingSessionId, default);
        }
    }

    private void HandleEnvDelete(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var name = payload.GetProperty("name").GetString()!;

        if (ResolveOrReply("env:delete", ids) is not { } context) return;
        var success = context.DeleteEnvironmentVariable(name);

        _sender.Reply("env:delete", ids, new Dictionary<string, object?>
        {
            ["name"] = name, ["success"] = success,
        });

        if (success)
        {
            SendEnvironment(context, ids.RoutingSessionId, default);
        }
    }
}

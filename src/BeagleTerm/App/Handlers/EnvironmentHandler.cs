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
    /// Every one of these ends in a bridge RPC, and each one awaits it. They used to call
    /// synchronous <c>ISessionContext</c> methods whose bridge implementation was sync-over-async
    /// (<c>...Async().GetAwaiter().GetResult()</c>): run inline that held the transport READ
    /// thread for the whole round trip (profiling measured <c>getEnvironment</c> at 1.18s against
    /// a local session), and offloaded with <c>Task.Run</c> it parked a pool thread instead — for
    /// the whole of a reconnect (46s observed), long enough that a handful of them starved the
    /// pool and the read loop and request heartbeats stalled behind them.
    ///
    /// <para>
    /// Each handler still begins with <see cref="HandlerYield.OffReadThread"/>, so nothing it does —
    /// session resolution, bridge acquisition, the RPC's synchronous prefix — runs on the read
    /// thread. That is the guarantee <c>Task.Run</c> gave, without holding a thread while the
    /// bridge answers. Exception behaviour is unchanged: a throw surfaces through the returned
    /// Task into the dispatcher's existing catch.
    /// </para>
    /// </remarks>
    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("getEnvironment", HandleGetEnvironmentAsync);
        register("env:list", HandleEnvListAsync);
        register("env:set", HandleEnvSetAsync);
        register("env:delete", HandleEnvDeleteAsync);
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

    private async Task HandleGetEnvironmentAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        if (ResolveOrReply("getEnvironment", ids) is not { } context) return;
        await SendEnvironmentAsync(context, ids.RoutingSessionId, ids);
    }

    /// <summary>
    /// Emits <c>environment:info</c> for <paramref name="sessionId"/>. A request passes its ids
    /// so the reply is routable; the unsolicited refresh after an env mutation passes none.
    /// </summary>
    private async Task SendEnvironmentAsync(ISessionContext context, string? sessionId, RequestIds ids)
    {
        var env = await context.GetEnvironmentInfoAsync();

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

    private async Task HandleEnvListAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        if (ResolveOrReply("env:list", ids) is not { } context) return;
        var envVars = await context.EnvironmentVariables.GetEnvironmentVariablesAsync();

        var sortedVars = envVars
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new { name = kv.Key, value = kv.Value })
            .ToList();

        _sender.Reply("env:list", ids, new Dictionary<string, object?> { ["variables"] = sortedVars });
    }

    private async Task HandleEnvSetAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var name = payload.GetProperty("name").GetString()!;
        var value = payload.GetProperty("value").GetString() ?? "";

        if (ResolveOrReply("env:set", ids) is not { } context) return;
        var success = await context.EnvironmentVariables.SetEnvironmentVariableAsync(name, value);

        _sender.Reply("env:set", ids, new Dictionary<string, object?>
        {
            ["name"] = name, ["value"] = value, ["success"] = success,
        });

        if (success)
        {
            await SendEnvironmentAsync(context, ids.RoutingSessionId, default);
        }
    }

    private async Task HandleEnvDeleteAsync(JsonElement payload)
    {
        await HandlerYield.OffReadThread();
        var ids = RequestIds.From(payload);
        var name = payload.GetProperty("name").GetString()!;

        if (ResolveOrReply("env:delete", ids) is not { } context) return;
        var success = await context.EnvironmentVariables.DeleteEnvironmentVariableAsync(name);

        _sender.Reply("env:delete", ids, new Dictionary<string, object?>
        {
            ["name"] = name, ["success"] = success,
        });

        if (success)
        {
            await SendEnvironmentAsync(context, ids.RoutingSessionId, default);
        }
    }
}

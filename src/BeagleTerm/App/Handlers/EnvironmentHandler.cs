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
        register("getEnvironment", p =>
        {
            var sid = p.TryGetProperty("sessionId", out var e) ? e.GetString() : null;
            return Task.Run(() => SendEnvironment(sid));
        });
        register("env:list", p => Task.Run(() => HandleEnvList(p)));
        register("env:set", p => Task.Run(() => HandleEnvSet(p)));
        register("env:delete", p => Task.Run(() => HandleEnvDelete(p)));
    }

    internal void SendEnvironment(string? sessionId = null)
    {
        var context = _sessionContextManager.GetContext(sessionId ?? "default");
        var env = context.GetEnvironmentInfo();

        // Serialize env to JsonElement, then merge with sessionId to avoid manual property list.
        // Use the shared camelCase options so keys match the message contract (cwd, home,
        // powerShellVersion, …); the default policy emits PascalCase, which the frontend
        // reads as undefined (status bar stuck on "Loading...").
        var envJson = JsonSerializer.SerializeToElement(env, _jsonOptions);
        var envDict = new Dictionary<string, JsonElement>(envJson.EnumerateObject().ToDictionary(p => p.Name, p => p.Value));
        envDict["sessionId"] = JsonSerializer.SerializeToElement(sessionId);

        _sender.Send("environment:info", envDict);
    }

    private void HandleEnvList(JsonElement payload)
    {
        var sessionId = payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("sessionId", out var sidEl)
            ? sidEl.GetString() : null;

        var context = _sessionContextManager.GetContext(sessionId ?? "default");
        var envVars = context.GetEnvironmentVariables();

        var sortedVars = envVars
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new { name = kv.Key, value = kv.Value })
            .ToList();

        _sender.Send("env:list:result", new { variables = sortedVars });
    }

    private void HandleEnvSet(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var value = payload.GetProperty("value").GetString() ?? "";
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl)
            ? sidEl.GetString() : null;

        var context = _sessionContextManager.GetContext(sessionId ?? "default");
        var success = context.SetEnvironmentVariable(name, value);

        _sender.Send("env:set:result", new { name, value, success });

        if (success)
        {
            SendEnvironment(sessionId);
        }
    }

    private void HandleEnvDelete(JsonElement payload)
    {
        var name = payload.GetProperty("name").GetString()!;
        var sessionId = payload.TryGetProperty("sessionId", out var sidEl)
            ? sidEl.GetString() : null;

        var context = _sessionContextManager.GetContext(sessionId ?? "default");
        var success = context.DeleteEnvironmentVariable(name);

        _sender.Send("env:delete:result", new { name, success });

        if (success)
        {
            SendEnvironment(sessionId);
        }
    }
}

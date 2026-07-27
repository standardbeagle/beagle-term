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

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("getEnvironment", p => { var sid = p.TryGetProperty("sessionId", out var e) ? e.GetString() : null; SendEnvironment(sid); return Task.CompletedTask; });
        register("env:list", p => { HandleEnvList(p); return Task.CompletedTask; });
        register("env:set", p => { HandleEnvSet(p); return Task.CompletedTask; });
        register("env:delete", p => { HandleEnvDelete(p); return Task.CompletedTask; });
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

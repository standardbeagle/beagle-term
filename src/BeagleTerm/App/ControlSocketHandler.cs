using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Terminal;

namespace BeagleTerm.App;

/// <summary>
/// Wires control socket handlers. Everything routes through the registered session contexts —
/// the sessions the GUI's tabs use, wherever they run — never a GUI-side runspace.
/// </summary>
internal sealed class ControlSocketHandler
{
    private readonly ServiceContainer _services;
    private readonly Handlers.MessageSender _sender;
    private readonly Browser.BrowserHub? _browser;

    public ControlSocketHandler(
        ServiceContainer services,
        Handlers.MessageSender sender,
        Browser.BrowserHub? browser = null)
    {
        _services = services;
        _sender = sender;
        _browser = browser;
    }

    /// <summary>
    /// The runtime proxy for the session the CLI addressed (the same resolution exec uses), so
    /// every query reads the state exec wrote.
    /// </summary>
    private async Task<SessionRuntimeProxy> RuntimeProxyAsync(string? sessionId)
    {
        var context = _services.SessionContextManager.GetContextForSession(sessionId);
        if (context is not BridgeSessionContext bridge)
            throw new InvalidOperationException("Session is not available");
        return await SessionRuntimeProxy.ForContextAsync(bridge).ConfigureAwait(false);
    }

    public void Wire()
    {
        if (_browser is { } hub)
        {
            _services.ControlSocket.BrowserHandler = (p, ct) =>
            {
                var cmd = p.GetProperty("cmd").GetString()!;
                var panelId = p.TryGetProperty("panelId", out var pid) && pid.ValueKind == JsonValueKind.String ? pid.GetString() : null;
                JsonElement? args = p.TryGetProperty("args", out var a) && a.ValueKind != JsonValueKind.Null ? a.Clone() : null;
                TimeSpan? timeout = p.TryGetProperty("timeoutMs", out var t) && t.TryGetInt32(out var ms) && ms > 0
                    ? TimeSpan.FromMilliseconds(ms) : null;
                return hub.CallAsync(cmd, panelId, args, timeout, ct).ContinueWith(
                    task => (object?)task.GetAwaiter().GetResult(), TaskScheduler.Default);
            };
        }

        _services.ControlSocket.ExecHandler = async (command, sessionId) =>
        {
            var context = _services.SessionContextManager.GetContextForSession(sessionId);
            var result = new ControlExecResult();
            await context.ExecuteAsync(
                command,
                output => result.Outputs.Add(output),
                obj => result.Objects.Add(obj),
                error => result.Errors.Add(error));
            result.Success = result.Errors.Count == 0;
            return result;
        };

        // var / widget / job / status read the SAME session manager exec runs on (the daemon's),
        // not the GUI's companion runspace, so `bt exec '$x=1'; bt var x` agree.
        _services.ControlSocket.VarGetHandler = async (name, sessionId) =>
        {
            var proxy = await RuntimeProxyAsync(sessionId).ConfigureAwait(false);
            var result = await proxy.GetVariableAsync(name).ConfigureAwait(false);
            if (result.Value is not { } v) throw new InvalidOperationException(result.Error ?? "sm.variable.get failed");
            if (!v.TryGetProperty("value", out var val) || val.ValueKind == JsonValueKind.Null) return null;
            return val.ValueKind switch
            {
                JsonValueKind.String => val.GetString(),
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when val.TryGetInt64(out var l) => l,
                JsonValueKind.Number => val.GetDouble(),
                _ => val.GetRawText()
            };
        };

        // The sessions the GUI routes — every tab's, local and remote — with the cwd last reported
        // by the host the session runs on. This used to list the GUI's in-process companion
        // runspaces (local tabs only), whose cwd never moved, since no command ever ran on them.
        _services.ControlSocket.SessionListHandler = () =>
        {
            return _services.SessionContextManager.ListSessions()
                .Select(s => new ControlSessionInfo
                {
                    Id = s.Id,
                    Name = s.ConnectionKey,
                    Cwd = s.CachedLocation.Cwd ?? string.Empty
                })
                .ToList();
        };

        _services.ControlSocket.BgListHandler = () =>
        {
            return _services.BackgroundManager.List()
                .Select(p => (object)new
                {
                    id = p.Id,
                    command = p.Command,
                    isRunning = p.IsRunning,
                    exitCode = p.ExitCode
                })
                .ToList();
        };

        _services.ControlSocket.JobListHandler = async sessionId =>
        {
            var proxy = await RuntimeProxyAsync(sessionId).ConfigureAwait(false);
            var result = await proxy.ListJobsAsync().ConfigureAwait(false);
            if (result.Value is not { } v) throw new InvalidOperationException(result.Error ?? "sm.jobs.list failed");
            return v.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array
                ? jobs.EnumerateArray().Select(j => (object)j.Clone()).ToList()
                : new List<object>();
        };

        _services.ControlSocket.StatusHandler = async (sessionId) =>
        {
            var context = _services.SessionContextManager.GetContextForSession(sessionId);
            var isRunning = false;
            try
            {
                var proxy = await RuntimeProxyAsync(sessionId).ConfigureAwait(false);
                var status = await proxy.GetStatusAsync().ConfigureAwait(false);
                isRunning = status.Value is { } sv && sv.TryGetProperty("isRunning", out var r) && r.ValueKind == JsonValueKind.True;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                DiagnosticLog.Log($"[ControlSocketHandler] status: running state unavailable: {ex.Message}");
            }
            return new ControlStatusResult
            {
                // Empty rather than a local guess when the session cannot answer. `bt status`
                // reporting no directory is honest; reporting the GUI's own would be a path that
                // does not exist on the host the session runs on.
                Cwd = context is BridgeSessionContext bridge
                    ? await SessionCwd.ResolveAsync(bridge).ConfigureAwait(false) ?? string.Empty
                    : string.Empty,
                IsRunning = isRunning,
                SessionCount = _services.SessionContextManager.ListSessions().Count,
                Pid = Environment.ProcessId
            };
        };

        _services.ControlSocket.WidgetGetHandler = async (id, sessionId) =>
        {
            var proxy = await RuntimeProxyAsync(sessionId).ConfigureAwait(false);
            var result = await proxy.GetWidgetAsync(id).ConfigureAwait(false);
            if (result.Value is not { } v) throw new InvalidOperationException(result.Error ?? "sm.widget.get failed");
            return v.TryGetProperty("widget", out var w) && w.ValueKind == JsonValueKind.Object
                ? w.Deserialize<ObjectData>(new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                : null;
        };

        // Route through MessageSender (the single synchronized writer) rather than writing to
        // the transport directly — avoids a second unsynchronized writer racing the dispatcher.
        _services.ControlSocket.SendHandler = (type, data) => _sender.Send(type, data);
    }
}

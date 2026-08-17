using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.Terminal;

namespace BeagleTerm.App;

/// <summary>
/// Wires control socket handlers. Routes execution through ISessionContext
/// where possible, falling back to SessionManager for list operations.
/// </summary>
internal sealed class ControlSocketHandler
{
    private readonly ServiceContainer _services;
    private readonly Handlers.MessageSender _sender;

    public ControlSocketHandler(
        ServiceContainer services,
        Handlers.MessageSender sender)
    {
        _services = services;
        _sender = sender;
    }

    public void Wire()
    {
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

        _services.ControlSocket.VarGetHandler = (name, sessionId) =>
        {
            var session = sessionId != null
                ? _services.SessionManager.GetSession(sessionId)
                : _services.SessionManager.GetOrCreateDefaultSession();
            return session?.GetVariable(name);
        };

        _services.ControlSocket.SessionListHandler = () =>
        {
            return _services.SessionManager.ListSessions()
                .Select(s => new ControlSessionInfo
                {
                    Id = s.Id,
                    Name = s.Name,
                    Cwd = s.GetCurrentDirectory()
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

        _services.ControlSocket.JobListHandler = () =>
        {
            return _services.SessionManager.JobManager.GetJobs()
                .Select(j => (object)new
                {
                    id = j.Id,
                    instanceId = j.InstanceId.ToString(),
                    name = j.Name,
                    state = j.State.ToString(),
                    command = j.Command
                })
                .ToList();
        };

        _services.ControlSocket.StatusHandler = async (sessionId) =>
        {
            var context = _services.SessionContextManager.GetContextForSession(sessionId);
            return new ControlStatusResult
            {
                // Empty rather than a local guess when the session cannot answer. `bt status`
                // reporting no directory is honest; reporting the GUI's own would be a path that
                // does not exist on the host the session runs on.
                Cwd = context is BridgeSessionContext bridge
                    ? await SessionCwd.ResolveAsync(bridge).ConfigureAwait(false) ?? string.Empty
                    : string.Empty,
                IsRunning = false,
                SessionCount = _services.SessionManager.ListSessions().Count,
                Pid = Environment.ProcessId
            };
        };

        _services.ControlSocket.WidgetGetHandler = (id, sessionId) =>
        {
            var session = sessionId != null
                ? _services.SessionManager.GetSession(sessionId)
                : _services.SessionManager.GetOrCreateDefaultSession();

            if (session == null) return null;

            var screenObjects = session.GetScreenObjects();
            return screenObjects.TryGetValue(id, out var widget) ? widget : null;
        };

        // Route through MessageSender (the single synchronized writer) rather than writing to
        // the transport directly — avoids a second unsynchronized writer racing the dispatcher.
        _services.ControlSocket.SendHandler = (type, data) => _sender.Send(type, data);
    }
}

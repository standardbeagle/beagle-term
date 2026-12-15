using System.Text.Json;
using BeagleTerm.SessionServer.WindowsShells;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// <c>shell.list</c> → the Windows shells this host can open (<see cref="WindowsShellHost"/>):
/// <c>{windows: {computer, user, elevated, reason?, message?, fix?, shells: [{command, name, title, available,
/// reason?, message?, fix?}]}}</c>; <c>windows</c> is absent off WSL. A shell is started by its <c>command</c>
/// wherever a command goes.
/// </summary>
internal sealed partial class ProcessRpcHandler
{
    /// <summary>This host's Windows side; a test points it at fakes.</summary>
    internal WindowsShellHost WindowsHost { get; set; } = WindowsShellHost.Current;

    private void RegisterWindowsShellMethods() => Register("shell.list", RpcWork.Plumbing, HandleShellList);

    private async Task HandleShellList(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        try
        {
            var l = await WindowsHost.ListAsync(ct);
            await client.ReplyAsync(request, new
            {
                windows = !l.IsWsl ? null : new
                {
                    computer = l.Computer,
                    user = l.User,
                    elevated = l.Elevated,
                    reason = l.Unavailable?.Reason,
                    message = l.Unavailable?.Message,
                    fix = l.Unavailable?.Fix,
                    shells = l.Shells.Select(s => new
                    {
                        command = s.Command,
                        name = s.Name,
                        title = s.Title,
                        available = s.Unavailable is null,
                        reason = s.Unavailable?.Reason,
                        message = s.Unavailable?.Message,
                        fix = s.Unavailable?.Fix,
                    }),
                },
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "shell.list", ex, ct);
        }
    }
}

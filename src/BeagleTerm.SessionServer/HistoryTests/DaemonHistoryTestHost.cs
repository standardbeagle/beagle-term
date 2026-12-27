using System.Text.Json;
using BeagleTerm.SessionServer.StatusItems;

namespace BeagleTerm.SessionServer.HistoryTests;

/// <summary>
/// Runs the tests in terminals of this daemon, as the operations everybody starts (<c>launch: "operation"</c>), so whatever decides
/// about this machine decides about them too. Waiting for one and ending it is what the add-ons' host does already.
/// </summary>
internal sealed class DaemonHistoryTestHost(
    Func<Func<Func<string, object, Task<JsonElement>>, Task<string>>, Task<string>> withSelfClient, Addons.DaemonAddonHost terminals) : IHistoryTestHost
{
    internal static readonly Addons.SupervisedKind Kind = new("history-test", ProcessRpcHandler.HistoryTestTagPrefix, "test", "Test", "", _ => "", "", 1);

    public Task<string> StartAsync(string command, string folder, string title, CancellationToken ct) => withSelfClient(async call =>
    {
        ct.ThrowIfCancellationRequested();
        var connected = await call("sm.connect", new { connectionKind = "local", sessionKey = "history-tests" }).ConfigureAwait(false);
        var (program, args) = StatusCommandRunner.ShellArgv(command);
        var spawned = await call("process.spawn", new
        {
            sessionManagerId = connected.GetProperty("sessionManagerId").GetString(),
            command = program, args, cwd = folder, title, cols = 120, rows = 40, jobControl = false,
            // Its folder is gone after a restart of the daemon, so it is never run again by itself.
            launch = "operation", once = true,
            tags = new[] { Kind.TagPrefix + Guid.NewGuid().ToString("N") },
        }).ConfigureAwait(false);
        return spawned.GetProperty("processId").GetString() ?? throw new InvalidOperationException("no process id");
    });

    public async Task<(int? ExitCode, string? Tail)> WaitForExitAsync(string processId, CancellationToken ct)
    {
        var exit = await terminals.WaitForExitAsync(processId, ct).ConfigureAwait(false);
        return (exit.ExitCode, exit.Tail);
    }

    public Task<bool> StopAsync(string processId) => terminals.StopAsync(processId);

    /// <summary>The tests that run now. At the start of a daemon they are of one before it, and nobody waits for them any more.</summary>
    public IReadOnlyList<string> Running() => [.. terminals.AllTagged().Select(t => t.ProcessId)];
}

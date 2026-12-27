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

    private const string CommandVariable = "BEAGLE_TEST_COMMAND";
    /// <summary>What cmd.exe says of a command that is not there.</summary>
    private const int WindowsNotFound = 9009;
    /// <summary>
    /// The command by way of a variable: cmd.exe does not read the <c>\"</c> that a quote becomes in an argument. And its exit code by hand,
    /// because <c>cmd /c</c> says 1, as a failed test does, for a command that is not there. <c>%^errorlevel%</c> is read by
    /// <c>call</c>, after the command. Not with <c>&amp;&amp;</c>: that takes a <c>.cmd</c> that ended with an error, as npm is one, for a success.
    /// </summary>
    private const string WindowsLine = $"%{CommandVariable}%&call exit %^errorlevel%";

    public Task<string> StartAsync(string command, string folder, string title, CancellationToken ct) => withSelfClient(async call =>
    {
        ct.ThrowIfCancellationRequested();
        var connected = await call("sm.connect", new { connectionKind = "local", sessionKey = "history-tests" }).ConfigureAwait(false);
        var (program, args) = OperatingSystem.IsWindows() ? StatusCommandRunner.ShellArgv(WindowsLine) : StatusCommandRunner.ShellArgv(command);
        object env = OperatingSystem.IsWindows() ? new Dictionary<string, string> { [CommandVariable] = Environment.ExpandEnvironmentVariables(command) } : new { };
        var spawned = await call("process.spawn", new
        {
            sessionManagerId = connected.GetProperty("sessionManagerId").GetString(),
            command = program, args, env, cwd = folder, title, cols = 120, rows = 40, jobControl = false,
            // Its folder is gone after a restart of the daemon, so it is never run again by itself.
            launch = "operation", once = true,
            tags = new[] { Kind.TagPrefix + Guid.NewGuid().ToString("N") },
        }).ConfigureAwait(false);
        return spawned.GetProperty("processId").GetString() ?? throw new InvalidOperationException("no process id");
    });

    public async Task<(int? ExitCode, string? Tail)> WaitForExitAsync(string processId, CancellationToken ct)
    {
        var exit = await terminals.WaitForExitAsync(processId, ct).ConfigureAwait(false);
        return (exit.ExitCode == WindowsNotFound && OperatingSystem.IsWindows() ? 127 : exit.ExitCode, exit.Tail);
    }

    public Task<bool> StopAsync(string processId) => terminals.StopAsync(processId);

    /// <summary>The tests that run now. At the start of a daemon they are of one before it, and nobody waits for them any more.</summary>
    public IReadOnlyList<string> Running() => [.. terminals.AllTagged().Select(t => t.ProcessId)];
}

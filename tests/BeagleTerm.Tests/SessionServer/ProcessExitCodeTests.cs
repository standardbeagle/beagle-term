using System.Text;
using Porta.Pty;
using BeagleTerm.Sessions;
using BeagleTerm.SessionServer;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.ProcessExit;

/// <summary>
/// A command that exits immediately must report the code it exited with. Porta.Pty watches the
/// child from its own constructor, so such a command raises ProcessExited before ManagedProcess can
/// subscribe; the code is still on the connection and has to be read from there.
/// </summary>
public class ProcessExitCodeTests
{
    /// <summary>A connection whose child is already gone and whose exit event nobody saw.</summary>
    private sealed class AlreadyExitedPty(int exitCode) : IPtyConnection
    {
        private readonly MemoryStream _empty = new();
        public Stream ReaderStream => _empty;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4243;
        public int ExitCode => exitCode;
#pragma warning disable CS0067 // The point: the event fired before anyone subscribed, so it never fires again.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => true;
        public void Kill() { }
        public void Resize(int cols, int rows) { }
        public void Dispose() { }
    }

    private static ProcessModel Model() => new()
    {
        Id = "p-fast",
        SessionManagerId = "sm",
        Kind = ProcessKind.Pty,
        Command = "sh",
        Name = "sh",
        StartedAt = DateTime.UtcNow,
    };

    [Theory]
    [InlineData(4)]
    [InlineData(0)]
    [InlineData(127)]
    public async Task AChildThatExitedBeforeSubscription_ReportsItsOwnExitCode_PromptlyAndNotZero(int code)
    {
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var process = new ManagedProcess(Model(), new AlreadyExitedPty(code),
            (_, _, c) => exited.TrySetResult(c));

        process.AttachAndStartReading(null);

        // Well inside the five seconds the read loop used to wait for an event that was not coming.
        // How soon is a budget (reported, never failed); the code is the verdict.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(code, await exited.Task.WaitAsync(TestTimeouts.Hang));
        PerfBudget.Check("exit reported for a child that exited before subscription", sw.Elapsed, TimeSpan.FromSeconds(3));
        Assert.Equal(code, process.Model.ExitCode);
        Assert.Equal(ProcessModelState.Exited, process.Model.State);
    }
}

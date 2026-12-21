using BeagleTerm.Core.Utilities;
using System.Net.Sockets;

namespace BeagleTerm.Terminal;

/// <summary>
/// The accept loop the terminal and control sockets share.
///
/// <para>
/// Both loops caught every accept failure, wrote it to <c>Debug.WriteLine</c> (nothing, in a release
/// build) and accepted again at once. A failure that persists — the process out of file descriptors
/// (EMFILE), the listener in a bad state — then spun a core at 100% with no trace anywhere. A failure
/// now backs off (<see cref="FirstBackoff"/>, doubling to <see cref="MaxBackoff"/>, reset by the next
/// success) and is reported on stderr once per streak, with the streak's length when it ends.
/// </para>
/// </summary>
internal static class SocketAcceptLoop
{
    internal static readonly TimeSpan FirstBackoff = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(2);

    /// <param name="accept">Waits for the next connection.</param>
    /// <param name="accepted">Takes ownership of an accepted socket; must not block on the client.</param>
    /// <param name="label">Names the listener in the log.</param>
    /// <param name="delay">How a backoff waits (tests); <see cref="Task.Delay(TimeSpan, CancellationToken)"/> by default.</param>
    /// <param name="log">Where a failure is reported; stderr by default.</param>
    internal static async Task RunAsync(Func<CancellationToken, ValueTask<Socket>> accept,
        Func<Socket, ValueTask> accepted, string label, CancellationToken cancellationToken,
        Func<TimeSpan, CancellationToken, Task>? delay = null, Action<string>? log = null)
    {
        delay ??= Task.Delay;
        log ??= message => Console.Error.WriteLine(message);
        var backoff = TimeSpan.Zero;
        var failures = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            Socket socket;
            try
            {
                socket = await accept(cancellationToken);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                if (failures++ == 0)
                    log($"[beagle] {label} accept failed, backing off: {ex.GetType().Name}: {ex.Message}");
                backoff = backoff == TimeSpan.Zero ? FirstBackoff
                    : TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
                try { await delay(backoff, cancellationToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            if (failures > 0)
            {
                log($"[beagle] {label} accepting again after {failures} failed attempt(s)");
                failures = 0;
                backoff = TimeSpan.Zero;
            }
            try { await accepted(socket); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                CoreLog.Note("SocketAcceptLoop", $"{label} client setup failed: {ex.Message}");
                socket.Dispose();
            }
        }
    }
}

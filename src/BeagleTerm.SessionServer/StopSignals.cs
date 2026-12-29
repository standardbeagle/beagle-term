using System.Runtime.InteropServices;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The signals that ask a session server to stop (SIGTERM, SIGINT; Ctrl+C where there are none), from
/// <see cref="Handle"/> to its dispose.
///
/// <para>
/// Each is marked as handled. Without that .NET ends the process as soon as the handler returns, when the teardown has
/// only begun: the terminals lost their PTY under them instead of being hung up first (PowerShell aborts when its key
/// reader meets that), and the socket stayed behind.
/// </para>
/// </summary>
internal sealed class StopSignals : IDisposable
{
    /// <summary>
    /// How long after a signal's save the process ends, finished or not: also when a teardown already under way is stuck.
    /// Most senders never follow with a kill, and the remote restart starts the next server after 2 s. The save before it
    /// has no part in this: cut short, it would lose what the next server is to bring back. Terminals are hung up one after
    /// the other; those not reached yet lose their PTY with the process.
    /// </summary>
    private static readonly TimeSpan TeardownBound =
        int.TryParse(Environment.GetEnvironmentVariable(BoundEnvVar), out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : TimeSpan.FromSeconds(1.5);

    /// <summary>Replaces <see cref="TeardownBound"/>, in milliseconds: a test of the whole teardown must not depend on the machine's load.</summary>
    internal const string BoundEnvVar = "BEAGLE_STOP_BOUND_MS";

    /// <summary>Logged once a signal is handled here; before it, one ends the process at once.</summary>
    internal const string ReadyLine = "stop signals: handled from here";

    private readonly List<PosixSignalRegistration> _registrations = [];
    private int _received;

    /// <summary>From here a stop signal saves what the server knows and then cancels <paramref name="shutdown"/>.</summary>
    public static StopSignals Handle(SessionServer server, CancellationTokenSource shutdown)
    {
        var signals = new StopSignals();
        void Stop(string name)
        {
            // Once: a second save would find what the teardown has already emptied.
            if (Interlocked.Exchange(ref signals._received, 1) == 1) return;
            Console.Error.WriteLine($"Received {name}, saving state...");
            // In the daemon's own log, with what memory looked like: a signal names no sender, and
            // the next boot line otherwise follows the last request with nothing to say why.
            ServerLog.Log($"received {name} (not a server.shutdown request); {ProcessTitle.MemoryAtSignal() ?? ""}");
            // The ledger first: the sender may not wait for dispose (RecordAndSaveOnSignal).
            server.RecordAndSaveOnSignal();
            EndWithin(TeardownBound);
            shutdown.Cancel();
        }
        try
        {
            foreach (var signal in new[] { PosixSignal.SIGTERM, PosixSignal.SIGINT })
                signals._registrations.Add(PosixSignalRegistration.Create(signal, context =>
                {
                    context.Cancel = true;
                    Stop(signal.ToString());
                }));
        }
        catch (PlatformNotSupportedException)
        {
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                Stop("Ctrl+C");
            };
        }
        ServerLog.Log(ReadyLine);
        return signals;
    }

    /// <summary>On a thread of its own: a teardown that is stuck may hold the pool's threads.</summary>
    private static void EndWithin(TimeSpan bound) => new Thread(() =>
    {
        Thread.Sleep(bound);
        ServerLog.Log($"stop signal: the teardown is not done after {bound.TotalSeconds:0.#}s; exiting anyway");
        Environment.Exit(0);
    }) { IsBackground = true, Name = "stop-signal-bound" }.Start();

    public void Dispose()
    {
        foreach (var registration in _registrations) registration.Dispose();
    }
}

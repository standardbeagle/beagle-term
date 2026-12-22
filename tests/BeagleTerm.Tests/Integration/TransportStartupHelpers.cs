using System.Text;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Shared stream helpers for transport startup tests.
/// </summary>
internal static class TransportStartupHelpers
{
    /// <summary>
    /// Reads from <paramref name="stream"/> until <paramref name="stopWhen"/> returns true
    /// or <paramref name="timeout"/> elapses. Returns all accumulated bytes decoded as UTF-8.
    /// Never throws; returns whatever was accumulated on timeout or EOF.
    /// </summary>
    public static async Task<string> ReadUntilAsync(
        Stream stream, Func<string, bool> stopWhen, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var accumulated = new StringBuilder();
        var buffer = new byte[4096];

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                // CancellablePtyRead honors the timeout token even on Porta.Pty's
                // blocking FileStream, so the test fails fast instead of hanging.
                var n = await BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(stream, buffer, cts.Token);
                if (n == 0) break; // EOF: pipe completed or process exited
                accumulated.Append(Encoding.UTF8.GetString(buffer, 0, n));
                if (stopWhen(accumulated.ToString())) break;
            }
        }
        catch (OperationCanceledException) { }

        return accumulated.ToString();
    }

    /// <summary>
    /// Drains <paramref name="stream"/> until EOF or timeout, discarding data.
    /// Used to prevent pipe backpressure from blocking exit.
    /// </summary>
    public static async Task DrainAsync(Stream stream, TimeSpan timeout, CancellationToken stop = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        cts.CancelAfter(timeout);
        var buffer = new byte[4096];
        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var n = await BeagleTerm.Utilities.CancellablePtyRead.ReadAsync(stream, buffer, cts.Token);
                if (n == 0) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { }
    }
}

using System.IO.Pipes;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Reads lines from a <see cref="RemoteProcess"/> by piping stdout through an
/// internal stream. Works around a Tmds.Ssh 0.19.0 bug where <c>ReadAsStream</c>
/// and <c>ReadAsync</c> throw <c>CheckReadMode</c> errors after writes to
/// <c>StandardInputStream</c> on the same process.
///
/// Uses <c>ReadToEndAsync(Stream, Stream)</c> which owns the full read lifecycle
/// and doesn't conflict with stdin writes.
/// </summary>
internal sealed class SshProcessLineReader : IDisposable
{
    private readonly StreamReader _reader;
    private readonly BoundedLineReader _lines;
    private readonly AnonymousPipeServerStream _pipe;
    private Task? _pumpTask;
    private int _disposed;

    public SshProcessLineReader(RemoteProcess process)
    {
        // Create a pipe: ReadToEndAsync writes stdout into it, we read lines out the other end.
        _pipe = new AnonymousPipeServerStream(PipeDirection.Out);
        var pipeClient = new AnonymousPipeClientStream(PipeDirection.In, _pipe.ClientSafePipeHandle);

        _reader = new StreamReader(pipeClient, bufferSize: 65536);
        // Bounded framing, as the daemon reads its clients: an SSH relay that never sends a
        // newline must end the bridge, not grow one string until the GUI runs out of memory.
        _lines = new BoundedLineReader(_reader);

        // Pump stdout from SSH channel into the pipe in background.
        // Stderr is discarded (Stream.Null).
        _pumpTask = Task.Run(async () =>
        {
            try
            {
                await process.ReadToEndAsync(_pipe, Stream.Null);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                App.DiagnosticLog.Log($"SshProcessLineReader pump error: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                // Close the write end so the reader sees EOF
                try { await _pipe.DisposeAsync(); } catch { }
            }
        });
    }

    /// <summary>
    /// Reads the next line from stdout.
    /// Returns null on EOF.
    /// </summary>
    public Task<string?> ReadLineAsync(CancellationToken ct) => _lines.ReadLineAsync(ct);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Dispose the SERVER (write) end first: if the pump's ReadToEndAsync is blocked
        // writing into a full pipe (reader not draining), closing the write end unblocks it
        // so the pump completes promptly. Closing only the reader/client end would not, and
        // the 2s wait would expire leaking the pump task + channel handles.
        try { _pipe.Dispose(); } catch { }
        _reader.Dispose();
        try { _pumpTask?.Wait(TimeSpan.FromSeconds(2)); }
        catch { }
    }
}

using System.Diagnostics;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// Shared utility for running external processes and capturing their output.
/// Replaces duplicated RunCommandAsync implementations across services.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// Outcome of a bounded process run. <see cref="Truncated"/> means stdout hit the
    /// requested cap (the tail was drained and discarded so the process could still exit);
    /// <see cref="TimedOut"/> means the process was killed at the deadline.
    /// </summary>
    public readonly record struct BoundedResult(
        string Stdout, string Stderr, int ExitCode, bool Truncated, bool TimedOut);

    /// <summary>Options for <see cref="RunCappedAsync"/>.</summary>
    public sealed record Options
    {
        public string? WorkingDirectory { get; init; }
        public TimeSpan? Timeout { get; init; }
        public Encoding? OutputEncoding { get; init; }
        /// <summary>Approximate character cap on captured stdout and stderr (UTF-8 bytes are never fewer than characters, so memory stays bounded).</summary>
        public long? MaxOutputBytes { get; init; }
        public IReadOnlyDictionary<string, string>? Environment { get; init; }
        /// <summary>Redirect stdin and close it immediately, so a child that reads stdin sees EOF instead of inheriting the daemon's.</summary>
        public bool NullStandardInput { get; init; }
    }

    /// <summary>
    /// Runs an external process and returns its captured stdout, stderr, and exit code.
    /// Reads stdout and stderr concurrently via Task.WhenAll to avoid deadlocks.
    /// </summary>
    /// <param name="command">The executable to run.</param>
    /// <param name="arguments">Command-line arguments.</param>
    /// <param name="ct">Cancellation token for the caller.</param>
    /// <param name="workingDirectory">Optional working directory for the process.</param>
    /// <param name="timeout">Optional timeout. Process is killed if exceeded.</param>
    /// <param name="outputEncoding">Optional encoding for stdout/stderr (defaults to system default).</param>
    public static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(
        string command,
        string arguments,
        CancellationToken ct,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        Encoding? outputEncoding = null)
    {
        var outcome = await RunCoreAsync(command, arguments, null, ct, new Options
        {
            WorkingDirectory = workingDirectory,
            Timeout = timeout,
            OutputEncoding = outputEncoding,
        }).ConfigureAwait(false);
        return Legacy(outcome, command, timeout);
    }

    /// <summary>Runs a process with already-separated argument tokens.</summary>
    public static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(
        string command,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        Encoding? outputEncoding = null)
    {
        var outcome = await RunCoreAsync(command, null, arguments, ct, new Options
        {
            WorkingDirectory = workingDirectory,
            Timeout = timeout,
            OutputEncoding = outputEncoding,
        }).ConfigureAwait(false);
        return Legacy(outcome, command, timeout);
    }

    /// <summary>
    /// Runs a process with bounded capture, a timeout reported as a flag rather than thrown
    /// (callers keep the partial output), a controlled environment, and optional stdin EOF.
    /// </summary>
    public static Task<BoundedResult> RunCappedAsync(
        string command,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RunCoreAsync(command, null, arguments, ct, options);
    }

    private static (string Stdout, string Stderr, int ExitCode) Legacy(
        BoundedResult outcome, string command, TimeSpan? timeout)
    {
        if (outcome.TimedOut)
            throw new TimeoutException(
                $"Process '{command}' exceeded timeout of {timeout!.Value.TotalSeconds:F0}s");
        return (outcome.Stdout, outcome.Stderr, outcome.ExitCode);
    }

    private static async Task<BoundedResult> RunCoreAsync(
        string command,
        string? argumentsString,
        IReadOnlyList<string>? arguments,
        CancellationToken ct,
        Options options)
    {
        var psi = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = options.NullStandardInput,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (arguments is not null)
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);
        else if (argumentsString is not null)
            psi.Arguments = argumentsString;

        if (options.WorkingDirectory is not null)
            psi.WorkingDirectory = options.WorkingDirectory;

        if (options.OutputEncoding is not null)
        {
            psi.StandardOutputEncoding = options.OutputEncoding;
            psi.StandardErrorEncoding = options.OutputEncoding;
        }

        if (options.Environment is not null)
            foreach (var (key, value) in options.Environment)
                psi.Environment[key] = value;

        using var process = new Process { StartInfo = psi };
        process.Start();

        if (options.NullStandardInput)
            process.StandardInput.Close();

        using var linkedCts = options.Timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (options.Timeout.HasValue)
            linkedCts!.CancelAfter(options.Timeout.Value);
        var effectiveCt = linkedCts?.Token ?? ct;

        // Readers are NOT given the deadline token: on a timeout we still want whatever the
        // process already wrote. The kill closes the pipes and the reads hit EOF.
        var stdoutTask = ReadCappedAsync(process.StandardOutput, options.MaxOutputBytes);
        var stderrTask = ReadCappedAsync(process.StandardError, options.MaxOutputBytes);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && options.Timeout.HasValue)
        {
            timedOut = true;
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort; preserve cancellation */ }
            try { await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false); } catch { /* drained */ }
            throw;
        }

        if (timedOut)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* best effort */ }
        }

        var (stdout, truncated) = await stdoutTask.ConfigureAwait(false);
        var (stderr, _) = await stderrTask.ConfigureAwait(false);

        return new BoundedResult(stdout, stderr, timedOut ? -1 : process.ExitCode, truncated, timedOut);
    }

    /// <summary>
    /// Reads to end, keeping at most <paramref name="maxChars"/> characters. Once the cap is
    /// reached the remainder is still read and discarded, never accumulated: the pipe must keep
    /// draining or a process producing more output than the buffer would block forever.
    /// </summary>
    private static async Task<(string Text, bool Truncated)> ReadCappedAsync(
        StreamReader reader, long? maxChars)
    {
        if (maxChars is null)
            return (await reader.ReadToEndAsync().ConfigureAwait(false), false);

        var cap = maxChars.Value;
        var builder = new StringBuilder((int)Math.Min(cap, 256 * 1024));
        var buffer = new char[16 * 1024];
        long kept = 0;
        var truncated = false;

        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false);
            if (read == 0)
                break;

            if (kept >= cap)
            {
                truncated = true;
                continue;
            }

            var take = (int)Math.Min(read, cap - kept);
            builder.Append(buffer, 0, take);
            kept += take;
            if (take < read)
                truncated = true;
        }

        return (builder.ToString(), truncated);
    }
}

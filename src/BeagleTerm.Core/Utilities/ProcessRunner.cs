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
        var psi = new ProcessStartInfo
        {
            FileName = command,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (workingDirectory is not null)
            psi.WorkingDirectory = workingDirectory;

        if (outputEncoding is not null)
        {
            psi.StandardOutputEncoding = outputEncoding;
            psi.StandardErrorEncoding = outputEncoding;
        }

        using var process = new Process { StartInfo = psi };

        process.Start();

        using var linkedCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;

        if (timeout.HasValue)
            linkedCts!.CancelAfter(timeout.Value);

        var effectiveCt = linkedCts?.Token ?? ct;

        var stdoutTask = process.StandardOutput.ReadToEndAsync(effectiveCt);
        var stderrTask = process.StandardError.ReadToEndAsync(effectiveCt);

        try
        {
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.HasValue)
        {
            // Timeout expired (not caller cancellation) -- kill the process
            try { process.Kill(entireProcessTree: true); }
            catch { /* best effort */ }
            throw new TimeoutException(
                $"Process '{command}' exceeded timeout of {timeout.Value.TotalSeconds:F0}s");
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* best effort; preserve cancellation */ }
            throw;
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        return (stdout, stderr, process.ExitCode);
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
        var psi = new ProcessStartInfo
        {
            FileName = command,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        if (workingDirectory is not null)
            psi.WorkingDirectory = workingDirectory;
        if (outputEncoding is not null)
        {
            psi.StandardOutputEncoding = outputEncoding;
            psi.StandardErrorEncoding = outputEncoding;
        }

        using var process = new Process { StartInfo = psi };
        process.Start();
        using var linkedCts = timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (timeout.HasValue)
            linkedCts!.CancelAfter(timeout.Value);
        var effectiveCt = linkedCts?.Token ?? ct;
        var stdoutTask = process.StandardOutput.ReadToEndAsync(effectiveCt);
        var stderrTask = process.StandardError.ReadToEndAsync(effectiveCt);
        try
        {
            await process.WaitForExitAsync(effectiveCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.HasValue)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException(
                $"Process '{command}' exceeded timeout of {timeout.Value.TotalSeconds:F0}s");
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch { /* best effort; preserve cancellation */ }
            throw;
        }
        return (await stdoutTask.ConfigureAwait(false),
            await stderrTask.ConfigureAwait(false), process.ExitCode);
    }
}

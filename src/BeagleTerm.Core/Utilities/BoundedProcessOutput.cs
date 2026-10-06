using System.Diagnostics;

namespace BeagleTerm.Utilities;

/// <summary>
/// Reads a child's stdout under a deadline. <c>ReadToEnd()</c> followed by a timed
/// <c>WaitForExit</c> bounds nothing: the read blocks until the child closes stdout, so a
/// hung probe hangs the caller and the timeout is never reached.
/// </summary>
public static class BoundedProcessOutput
{
    /// <summary>
    /// Returns stdout once the child exits within <paramref name="timeout"/>; otherwise kills
    /// the process tree and returns null. The read runs asynchronously so the deadline covers it.
    /// </summary>
    public static string? ReadStdoutOrKill(Process process, TimeSpan timeout)
    {
        var read = process.StandardOutput.ReadToEndAsync();
        try
        {
            if (read.Wait(timeout) && process.WaitForExit(timeout))
                return read.Result;
        }
        catch (AggregateException)
        {
            // Read faulted (pipe closed under us): treat as no output.
        }

        try { process.Kill(entireProcessTree: true); } catch { /* already exited */ }
        return null;
    }
}

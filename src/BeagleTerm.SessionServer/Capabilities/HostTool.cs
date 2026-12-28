using System.Diagnostics;
using System.Text;
using BeagleTerm.Acp;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>What a command printed, and how it ended.</summary>
internal sealed record HostToolOutput(string Text, int ExitCode);

/// <summary>Runs a command-line tool of the host for its output, bounded in time and size.</summary>
internal static class HostTool
{
    private const int MaxOutputChars = 512 * 1024;

    /// <summary>E2E: a folder holding a stand-in claude and ai-usage. Ignored by the installed app (the default instance).</summary>
    private const string TestToolsVariable = "BEAGLE_E2E_CLAUDE_TOOLS";

    /// <summary>The tool's full path; null when this host has none.</summary>
    internal static string? Find(string name)
    {
        if (!BeagleTermPaths.IsDefaultInstance && Environment.GetEnvironmentVariable(TestToolsVariable) is { Length: > 0 } tools)
        {
            var fake = Path.Combine(tools, OperatingSystem.IsWindows() ? name + ".cmd" : name);
            return File.Exists(fake) ? fake : null;
        }
        var found = AgentExecutableResolver.Resolve(name);
        return Path.IsPathFullyQualified(found) && File.Exists(found) ? found : null;
    }

    internal static ProcessStartInfo StartInfo(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(LaunchDirectory.Program(file))
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = LaunchDirectory.ForChildren(),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>What it printed, or null when it could not start, printed too much or did not end in time.</summary>
    internal static async Task<HostToolOutput?> RunAsync(ProcessStartInfo psi, TimeSpan budget, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(budget);
        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null) return null;
            process.StandardInput.Close();
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, stop.Token);
            var text = new StringBuilder();
            var buffer = new char[8192];
            int n;
            while ((n = await process.StandardOutput.ReadAsync(buffer, stop.Token).ConfigureAwait(false)) > 0)
            {
                if (text.Length + n > MaxOutputChars) return null;
                text.Append(buffer, 0, n);
            }
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            return new HostToolOutput(text.ToString(), process.ExitCode);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { return null; }
        finally
        {
            if (process is not null) { KillTree(process); process.Dispose(); }
        }
    }

    internal static void KillTree(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
    }
}

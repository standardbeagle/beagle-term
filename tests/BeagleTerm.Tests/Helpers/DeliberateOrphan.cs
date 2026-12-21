using System.Diagnostics;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A process a test orphans on purpose — a background grandchild that keeps a pipe open after the program under test
/// has gone — is out of reach of <c>Kill(entireProcessTree: true)</c> and of the test's own cleanup: it was reparented
/// to init. Left alone it outlives the test run, and a supervisor reports the run as leaving processes behind. The
/// script records the orphan's pid (<c>sleep 30 &amp; echo $! &gt;'file'</c>) and the test ends it in its
/// <c>finally</c> with <see cref="End"/>.
/// </summary>
internal static class DeliberateOrphan
{
    /// <summary>A fresh path for the script to write the orphan's pid to.</summary>
    public static string NewPidFile() => Path.Combine(Path.GetTempPath(), $"bt-orphan-{Guid.NewGuid():N}.pid");

    /// <summary>
    /// Ends the process whose pid <paramref name="pidFile"/> holds, if it is still <paramref name="program"/> (a pid can
    /// be reused once its process has gone, and a stranger is never killed), and deletes the file. A file that never
    /// appears means the script was stopped before it started the orphan. Never throws.
    /// </summary>
    public static void End(string pidFile, string program = "sleep")
    {
        try
        {
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            string? text = null;
            while (DateTime.UtcNow < until && string.IsNullOrWhiteSpace(text = TryRead(pidFile)))
                Thread.Sleep(20);
            if (!int.TryParse(text?.Trim(), System.Globalization.CultureInfo.InvariantCulture, out var pid)) return;

            using var process = Process.GetProcessById(pid);
            if (process.ProcessName != program) return;
            process.Kill();
            process.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds);
        }
        catch (ArgumentException) { } // already gone
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        finally
        {
            try { File.Delete(pidFile); } catch (IOException) { }
        }
    }

    private static string? TryRead(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (IOException) { return null; }
    }
}

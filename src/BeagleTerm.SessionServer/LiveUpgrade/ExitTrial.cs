using System.Diagnostics;

namespace BeagleTerm.SessionServer.LiveUpgrade;

/// <summary>
/// Whether this system tells a session server how a program it did not start ended
/// (<see cref="UnixHandles.PidfdExitStatus"/>): what decides whether a run under way at a live upgrade keeps its result.
/// Tried once, on a short-lived child of this process, and not read off the kernel's version: a distribution may carry
/// the call back, a sandbox may refuse it, and some kernels take the call without ever giving the exit.
/// </summary>
internal static class ExitTrial
{
    private const int Expected = 7;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    private static readonly Lazy<Task<bool?>> Trial = new(() => Task.Run(TryAsync));

    /// <summary>The trial's answer, null when it could not be tried; the first to ask starts it (the daemon does, as it starts).</summary>
    internal static Task<bool?> Answer => Trial.Value;

    /// <summary>The trial is over and this system tells only a program's parent. False while nobody knows yet, or could try.</summary>
    internal static bool SystemCannotTell => Trial.IsValueCreated && Trial.Value is { IsCompletedSuccessfully: true, Result: false };

    private static async Task<bool?> TryAsync()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            // It waits for a line, so that it still runs when its pidfd is opened.
            using var child = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", $"read _; exit {Expected}"])
                {
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
                });
            if (child is null) return null;
            var pidfd = UnixHandles.PidfdOpen(child.Id);
            if (pidfd < 0) return null;
            try
            {
                child.StandardInput.Close();
                using var limit = new CancellationTokenSource(Limit);
                await child.WaitForExitAsync(limit.Token).ConfigureAwait(false); // collects it: only then is there an answer
                var tells = UnixHandles.PidfdExitStatus(pidfd, out var status) == UnixHandles.ExitWord.Told
                    && UnixHandles.FromWaitStatus(status).Code == Expected;
                ServerLog.Log($"live-upgrade: this system {(tells ? "tells" : "does not tell")} how a run ended after an update");
                return tells;
            }
            finally { UnixHandles.close(pidfd); }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or OperationCanceledException or InvalidOperationException)
        {
            ServerLog.Log($"live-upgrade: could not try whether a run's end is told after an update: {ex.GetType().Name}");
            return null;
        }
    }
}

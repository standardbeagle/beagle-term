using System.Runtime.InteropServices;

namespace BeagleTerm.Utilities;

/// <summary>
/// Whether a Unix PTY should be spawned with Porta.Pty's <c>UseAsyncIo</c> — the non-blocking
/// controller whose reads, writes and close all go through one reference-counted descriptor.
///
/// <para>
/// The default (blocking) Unix path closes the master on dispose since Porta.Pty 2.0, but its
/// streams wrap the raw number in non-owning handles, so a read parked in the kernel is not woken
/// by that close: when the shell has exited and a background job still holds the slave, the read
/// (and the thread under it) waits for the job, and a read that had not yet reached the kernel can
/// land on whatever reused the number. With <c>UseAsyncIo</c> a pending read is a poller
/// registration, the stream's dispose completes it, and the close waits for any transfer in flight
/// (<c>PtyDescriptor</c>) — the master is released when the terminal is, and no thread is held per
/// idle terminal.
/// </para>
/// <para>
/// It needs a kernel that can watch a child exit: <c>pidfd_open</c> on Linux (5.3+; RHEL 8's 4.18
/// cannot), kqueue on macOS. Porta refuses an unsupported spawn only AFTER forking the child (and
/// kills it), so this asks first, with the same probe Porta's native shim makes
/// (<c>pty_exit_queue</c>: a <c>pidfd_open</c> of our own pid). Windows keeps its own path (ConPTY's
/// overlapped pipes are a different trade, not taken here). <c>BEAGLE_PTY_ASYNC_IO=off</c> turns it
/// off.
/// </para>
/// </summary>
public static class PtyAsyncIo
{
    public const string EnvVar = "BEAGLE_PTY_ASYNC_IO";

    private static readonly Lazy<bool> s_supported = new(Probe);

    /// <summary>True when a Unix PTY spawn should ask for <c>UseAsyncIo</c>.</summary>
    public static bool Enabled =>
        !string.Equals(Environment.GetEnvironmentVariable(EnvVar), "off", StringComparison.OrdinalIgnoreCase)
        && s_supported.Value;

    private static bool Probe()
    {
        if (OperatingSystem.IsMacOS()) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var fd = syscall(SysPidfdOpen, Environment.ProcessId, 0);
            if (fd < 0) return false;
            close((int)fd);
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    // pidfd_open is 434 in the unified syscall table, on x86_64 and arm64 alike. syscall(2) is variadic,
    // but on Linux (x86_64 SysV, AAPCS64) variadic integer arguments travel exactly as named ones.
    private const long SysPidfdOpen = 434;

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long number, int pid, uint flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}

using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Porta.Pty;

namespace BeagleTerm.PtyHost;

/// <summary>What a terminal is started with, its size in pixels too (0: not known).</summary>
internal sealed class SizedPtyOptions : PtyOptions
{
    public ushort XPixels { get; init; }
    public ushort YPixels { get; init; }
}

/// <summary>A terminal that is no Porta.Pty connection and can be given its size in pixels.</summary>
internal interface IPixelSizedPty
{
    void Resize(int cols, int rows, ushort xPixels, ushort yPixels);
}

/// <summary>
/// A PTY's size, in pixels too (<c>ws_xpixel</c> / <c>ws_ypixel</c>): how a program finds out how big a cell is
/// before it sizes a picture (<c>TIOCGWINSZ</c>). Compiled into the session server and the PTY host.
/// </summary>
/// <remarks>
/// On Unix a Porta.Pty connection is resized by our own <c>TIOCSWINSZ</c> on its master (the single ioctl Porta
/// issues, so the program still gets exactly one SIGWINCH), for two reasons: Porta's <c>Resize(cols, rows)</c>
/// sets the pixel fields to zero, and up to 2.2.6 it uses the raw descriptor number even after the connection is
/// disposed, so a late resize lands on whatever terminal reused that number (it measured EBADF here, and resized
/// the next terminal upstream: tomlm/Porta.Pty#38, open). Ours runs only while holding a reference on Porta's own
/// descriptor (<see cref="PortaDescriptor"/>), which its close waits for, and throws
/// <see cref="ObjectDisposedException"/> once it is closed. Windows' ConPTY has no pixel size and owns its
/// handles: there it is Porta's resize.
/// </remarks>
internal static class PtyWinsize
{
    /// <summary>
    /// Starts the program, on Linux with the pixel size of <see cref="SizedPtyOptions"/> in place before it runs:
    /// timg reads it once, at once, and draws block characters without it. Porta.Pty takes no pixel size, so it is
    /// set while its child waits to be let go. Elsewhere, and if that fails, the caller's next resize brings it.
    /// </summary>
    public static async Task<IPtyConnection> SpawnAsync(PtyOptions options, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || options is not SizedPtyOptions { XPixels: > 0, YPixels: > 0 } sized)
            return await PtyProvider.SpawnAsync(options, ct).ConfigureAwait(false);

        var ws = Size(options.Cols, options.Rows, sized.XPixels, sized.YPixels);
        options.BeforeLinuxExecAsync = (pid, token) => SetBeforeExecAsync(pid, ws, token);
        try { return await PtyProvider.SpawnAsync(options, ct).ConfigureAwait(false); }
        // Porta ends the waiting child before it throws, so nothing has run. A host where a child cannot be held
        // (no close_range and no /proc) still gets its terminal; a real refusal is refused again.
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
        {
            options.BeforeLinuxExecAsync = null;
            return await PtyProvider.SpawnAsync(options, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Resizes a terminal; 0 pixels when they are not known.</summary>
    public static void Apply(IPtyConnection connection, int cols, int rows, ushort xPixels, ushort yPixels)
    {
        if (connection is IPixelSizedPty sized)
        {
            sized.Resize(cols, rows, xPixels, yPixels);
            return;
        }

        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && PortaDescriptor.Of(connection) is { } descriptor)
        {
            var ws = Size(cols, rows, xPixels, yPixels);
            if (!descriptor.With(fd => SetWinSize(fd, ref ws) == 0))
                throw new InvalidOperationException($"Resizing terminal failed with error {Marshal.GetLastPInvokeError()}");
            return;
        }

        connection.Resize(cols, rows);
    }

    /// <summary>
    /// Porta calls this right after the fork, so the child may not have its terminal yet, and its descriptors may
    /// still be ours. Its controlling terminal can only be the new one: that is waited for, a moment at most.
    /// </summary>
    private static async Task SetBeforeExecAsync(int pid, WinSize ws, CancellationToken ct)
    {
        for (var tries = 0; tries < 200; tries++)
        {
            if (ControllingPts(pid) is { } path)
            {
                var fd = open(path, OReadWrite | ONoCtty | OCloseOnExec);
                if (fd < 0) return;
                _ = SetWinSize(fd, ref ws);
                _ = close(fd);
                return;
            }
            await Task.Delay(1, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The <c>/dev/pts/N</c> of a process that leads a session of its own, or null.</summary>
    private static string? ControllingPts(int pid)
    {
        string stat;
        try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        // pid (comm) state ppid pgrp session tty_nr …; comm may hold anything.
        var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 5 || fields[3] != pid.ToString(CultureInfo.InvariantCulture)
            || !int.TryParse(fields[4], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var signed)) return null;
        var device = (uint)signed;
        const uint unix98Slave = 136;
        return ((device >> 8) & 0xFFF) == unix98Slave ? $"/dev/pts/{(device & 0xFF) | ((device >> 12) & 0xFFF00)}" : null;
    }

    internal static WinSize Size(int cols, int rows, ushort xPixels, ushort yPixels) =>
        new() { Rows = ClampCells(rows), Cols = ClampCells(cols), XPixel = xPixels, YPixel = yPixels };

    private static ushort ClampCells(int value) => (ushort)Math.Clamp(value, 1, ushort.MaxValue);

    [StructLayout(LayoutKind.Sequential)]
    internal struct WinSize { public ushort Rows, Cols, XPixel, YPixel; }

    private const ulong TiocswinszLinux = 0x5414;
    private const ulong TiocswinszMac = 0x80087467;

    /// <summary>
    /// <c>ioctl(fd, TIOCSWINSZ, &amp;ws)</c>. ioctl is variadic, and on Apple arm64 variadic arguments
    /// go on the STACK while a P/Invoke's fixed ones go in registers: a plain three-argument
    /// declaration put the pointer in x2, the kernel read garbage from the stack, and the resize failed
    /// (EFAULT) or set a stranger's memory. Six padding arguments fill x2-x7 so the pointer is the
    /// first stack slot, exactly where the callee looks. Linux (x86_64, AAPCS64) and Intel macOS pass a
    /// variadic integer as a named one.
    /// </summary>
    internal static int SetWinSize(int fd, ref WinSize ws)
    {
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return ioctl_darwin_arm64(fd, TiocswinszMac, 0, 0, 0, 0, 0, 0, ref ws);
        return ioctl(fd, OperatingSystem.IsMacOS() ? TiocswinszMac : TiocswinszLinux, ref ws);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, ulong request, ref WinSize size);

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_darwin_arm64(int fd, ulong request,
        nint x2, nint x3, nint x4, nint x5, nint x6, nint x7, ref WinSize size);

    // Linux's values; only SetBeforeExecAsync opens anything.
    private const int OReadWrite = 0x2, ONoCtty = 0x100, OCloseOnExec = 0x80000;

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}

/// <summary>
/// Porta.Pty's Unix controller descriptor (<c>Porta.Pty.Unix.PtyDescriptor</c>, internal): the
/// reference count its reads, writes and close already go through, so an operation holding a
/// reference can never run on a closed — and possibly reused — number. Reached by reflection because
/// Porta offers no pixel-size resize and no guarded fd; <c>PtyWinsizeTests</c> fails loudly if an
/// upgrade renames what this binds to, rather than letting resizes degrade silently.
/// </summary>
internal sealed class PortaDescriptor
{
    private static readonly FieldInfo? DescriptorField =
        typeof(IPtyConnection).Assembly.GetType("Porta.Pty.Unix.PtyConnection")
            ?.GetField("descriptor", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly Type? DescriptorType = DescriptorField?.FieldType;
    private static readonly MethodInfo? TryAcquireMethod = DescriptorType?.GetMethod("TryAcquire", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo? ReleaseMethod = DescriptorType?.GetMethod("Release", BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly PropertyInfo? RawProperty = DescriptorType?.GetProperty("Raw", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>Everything this binds to was found in the loaded Porta.Pty.</summary>
    internal static bool IsBound =>
        DescriptorField is not null && TryAcquireMethod is not null && ReleaseMethod is not null && RawProperty is not null;

    private readonly object _descriptor;

    private PortaDescriptor(object descriptor) => _descriptor = descriptor;

    /// <summary>The descriptor of a Porta.Pty Unix connection; null for anything else (or if unbound).</summary>
    public static PortaDescriptor? Of(IPtyConnection connection)
    {
        if (!IsBound || !DescriptorField!.DeclaringType!.IsInstanceOfType(connection)) return null;
        return DescriptorField.GetValue(connection) is { } d ? new PortaDescriptor(d) : null;
    }

    /// <summary>
    /// Runs <paramref name="action"/> on the fd while holding a reference. Throws
    /// <see cref="ObjectDisposedException"/> once the descriptor is closed.
    /// </summary>
    public bool With(Func<int, bool> action)
    {
        if (TryAcquireMethod!.Invoke(_descriptor, null) is not true)
            throw new ObjectDisposedException(nameof(IPtyConnection), "the terminal's PTY master is closed");
        try
        {
            return action((int)RawProperty!.GetValue(_descriptor)!);
        }
        finally
        {
            ReleaseMethod!.Invoke(_descriptor, null);
        }
    }
}

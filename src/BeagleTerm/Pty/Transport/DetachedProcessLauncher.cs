using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Starts a child process that inherits EXACTLY the handles we hand it, and nothing else.
///
/// <para>
/// <b>Why this exists.</b> <see cref="Process.Start(ProcessStartInfo)"/> on Windows calls
/// <c>CreateProcess</c> with <c>bInheritHandles: TRUE</c> — hardcoded, regardless of what is
/// redirected. The child therefore receives a duplicate of EVERY inheritable handle this process
/// owns, not just the std streams it was given. For a child that is waited on and reaped that is
/// merely untidy; for the local SessionServer daemon it is a defect, because the daemon
/// deliberately OUTLIVES its creator (the tmux contract: Dispose detaches, it never kills). Those
/// duplicates then sit open in a process nobody is waiting on:
/// </para>
/// <list type="bullet">
///   <item><description>a <c>dotnet test</c> run that spawned a daemon appeared to hang for
///   minutes after the tests had passed, because the daemon held the test host's inheritable
///   handles;</description></item>
///   <item><description>in the dev loop a supervisor (tman) that hands the backend its stdout
///   pipe never sees EOF when the backend exits, because the daemon holds a duplicate of the
///   write end.</description></item>
/// </list>
///
/// <para>
/// <b>The fix.</b> <c>STARTUPINFOEX</c> + <c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c>. With an
/// attribute list present, only the handles named in the list are inherited — <c>bInheritHandles</c>
/// must still be TRUE (it is what enables the list at all), but it stops meaning "everything".
/// We create the three pipes ourselves so we can name their child ends and no others, and we clear
/// <c>HANDLE_FLAG_INHERIT</c> on our own ends so a LATER unrelated spawn cannot leak them either.
/// </para>
///
/// <para>
/// <b>Windows only.</b> On Unix .NET's child-spawn closes descriptors above stderr, so the problem
/// does not exist there and <see cref="Process.Start(ProcessStartInfo)"/> stays the path. A second
/// hand-rolled mechanism to maintain would buy nothing.
/// </para>
///
/// <para>
/// <b>Creation flags.</b> <c>CREATE_NO_WINDOW</c> is load-bearing and stays: a console allocated
/// under it is born hidden, which is what keeps the daemon's PTY-driven console allocation from
/// flashing a <c>ConsoleWindowClass</c> window on screen (AGENTS.md, "The GUI takes a hidden
/// console at startup on purpose"). <c>DETACHED_PROCESS</c> is deliberately NOT used: it is
/// mutually exclusive with <c>CREATE_NO_WINDOW</c>, and it gives the child NO console — the daemon
/// then allocates one itself on its first PTY, at which point it is no longer born under
/// <c>CREATE_NO_WINDOW</c> and we are back to a visible window. Detachment from our console is not
/// what we needed anyway; not leaking handles is, and the attribute list is what delivers that.
/// </para>
/// </summary>
internal static class DetachedProcessLauncher
{
    /// <summary>
    /// Starts <paramref name="psi"/> with stdin/stdout/stderr on private pipes, inheriting nothing
    /// else. The returned process's stdin is already at EOF (we close our write end immediately);
    /// callers that need to write to the child must not use this launcher.
    /// </summary>
    public static DetachedProcess Start(ProcessStartInfo psi)
    {
        if (!OperatingSystem.IsWindows())
            return DetachedProcess.FromManaged(psi);

        return WindowsLauncher.Start(psi);
    }

    // ---------------------------------------------------------------- Windows implementation

    /// <summary>Internal (not private) so the pure argument-quoting can be tested anywhere.</summary>
    internal static class WindowsLauncher
    {
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;

        private const int STARTF_USESTDHANDLES = 0x00000100;
        private const int HANDLE_FLAG_INHERIT = 0x00000001;
        private static readonly IntPtr PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;

        public static DetachedProcess Start(ProcessStartInfo psi)
        {
            SafeFileHandle? childStdIn = null, parentStdInWrite = null;
            SafeFileHandle? childStdOut = null, parentStdOutRead = null;
            SafeFileHandle? childStdErr = null, parentStdErrRead = null;
            var attributeList = IntPtr.Zero;
            var handleArray = IntPtr.Zero;
            var environmentBlock = IntPtr.Zero;
            var succeeded = false;

            try
            {
                // stdin: the CHILD gets the read end. We drop our write end as soon as the child
                // exists, so its stdin is at EOF forever. That is correct for the daemon: --local
                // never reads stdin (only --attach's StdioBridge does), so an EOF stdin is
                // unobservable to it, and it means we hold no pipe on its behalf for the whole of
                // its deliberately unbounded life.
                (childStdIn, parentStdInWrite) = CreatePipePair(inheritableEnd: PipeEnd.Read);
                // stdout/stderr: the CHILD gets the write ends. We read the socket-path handshake
                // from stdout and drain stderr for diagnostics.
                (parentStdOutRead, childStdOut) = CreatePipePair(inheritableEnd: PipeEnd.Write);
                (parentStdErrRead, childStdErr) = CreatePipePair(inheritableEnd: PipeEnd.Write);

                attributeList = BuildHandleListAttributeList(
                    [childStdIn, childStdOut, childStdErr], out handleArray);

                var startupInfo = new STARTUPINFOEX
                {
                    StartupInfo =
                    {
                        cb = Marshal.SizeOf<STARTUPINFOEX>(),
                        dwFlags = STARTF_USESTDHANDLES,
                        hStdInput = childStdIn.DangerousGetHandle(),
                        hStdOutput = childStdOut.DangerousGetHandle(),
                        hStdError = childStdErr.DangerousGetHandle(),
                    },
                    lpAttributeList = attributeList,
                };

                environmentBlock = BuildEnvironmentBlock(psi);

                // Mutable buffer: CreateProcessW writes into lpCommandLine.
                var commandLine = (BuildCommandLine(psi) + '\0').ToCharArray();
                var workingDirectory = string.IsNullOrEmpty(psi.WorkingDirectory)
                    ? null
                    : psi.WorkingDirectory;

                var created = CreateProcessW(
                    lpApplicationName: null, // let CreateProcess resolve "dotnet" through PATH
                    lpCommandLine: commandLine,
                    lpProcessAttributes: IntPtr.Zero,
                    lpThreadAttributes: IntPtr.Zero,
                    // TRUE is mandatory for the handle list to mean anything. It no longer means
                    // "inherit everything" — the attribute list above narrows it to three handles.
                    bInheritHandles: true,
                    dwCreationFlags: EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW
                                     | CREATE_UNICODE_ENVIRONMENT,
                    lpEnvironment: environmentBlock,
                    lpCurrentDirectory: workingDirectory,
                    lpStartupInfo: ref startupInfo,
                    lpProcessInformation: out var processInfo);

                if (!created)
                    throw new Win32Exception(Marshal.GetLastWin32Error(),
                        $"Failed to start '{psi.FileName}'");

                // The thread handle is of no use to us and would keep the primary thread's kernel
                // object alive; close it at once (the process handle is what we keep).
                if (processInfo.hThread != IntPtr.Zero)
                    CloseHandle(processInfo.hThread);

                var processHandle = new SafeProcessHandle(processInfo.hProcess, ownsHandle: true);

                // Our copies of the CHILD's ends must go now. Holding the stdout/stderr write ends
                // would mean our own reader never sees EOF when the daemon exits — the same class
                // of bug this launcher exists to fix, just with the roles reversed.
                childStdIn.Dispose();
                childStdOut.Dispose();
                childStdErr.Dispose();
                childStdIn = childStdOut = childStdErr = null;

                // And our write end of stdin: this is what puts the child's stdin at EOF.
                parentStdInWrite.Dispose();
                parentStdInWrite = null;

                var process = DetachedProcess.FromNative(
                    processHandle, processInfo.dwProcessId, parentStdOutRead, parentStdErrRead);
                succeeded = true;
                return process;
            }
            finally
            {
                if (attributeList != IntPtr.Zero)
                {
                    DeleteProcThreadAttributeList(attributeList);
                    Marshal.FreeHGlobal(attributeList);
                }
                if (handleArray != IntPtr.Zero)
                    Marshal.FreeHGlobal(handleArray);
                if (environmentBlock != IntPtr.Zero)
                    Marshal.FreeHGlobal(environmentBlock);

                childStdIn?.Dispose();
                childStdOut?.Dispose();
                childStdErr?.Dispose();
                parentStdInWrite?.Dispose();

                // On any failure path the reader ends are ours to release too; on success they
                // belong to the DetachedProcess we just handed back.
                if (!succeeded)
                {
                    parentStdOutRead?.Dispose();
                    parentStdErrRead?.Dispose();
                }
            }
        }

        private enum PipeEnd { Read, Write }

        /// <summary>
        /// Creates an anonymous pipe whose <paramref name="inheritableEnd"/> is inheritable and
        /// whose other end explicitly is NOT. Returns (read, write).
        /// </summary>
        /// <remarks>
        /// <c>CreatePipe</c> can only make BOTH ends inheritable or neither, so the parent's end is
        /// stripped of <c>HANDLE_FLAG_INHERIT</c> immediately afterwards. Leaving it set would put
        /// the parent's own end into the inheritable pool for any unrelated child spawned later —
        /// exactly the leak this class exists to close.
        /// </remarks>
        private static (SafeFileHandle Read, SafeFileHandle Write) CreatePipePair(PipeEnd inheritableEnd)
        {
            var attributes = new SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(),
                lpSecurityDescriptor = IntPtr.Zero,
                bInheritHandle = 1,
            };

            if (!CreatePipe(out var read, out var write, ref attributes, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe failed");

            try
            {
                var parentEnd = inheritableEnd == PipeEnd.Read ? write : read;
                if (!SetHandleInformation(parentEnd.DangerousGetHandle(), HANDLE_FLAG_INHERIT, 0))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "SetHandleInformation failed");
            }
            catch
            {
                read.Dispose();
                write.Dispose();
                throw;
            }

            return (read, write);
        }

        /// <summary>
        /// Allocates and initializes a proc-thread attribute list holding exactly
        /// <paramref name="handles"/> as the child's inheritable set. The caller owns both returned
        /// allocations: the list must be passed to <c>DeleteProcThreadAttributeList</c> and freed,
        /// and <paramref name="handleArray"/> must stay alive until <c>CreateProcess</c> returns
        /// (<c>UpdateProcThreadAttribute</c> stores the pointer, it does not copy).
        /// </summary>
        private static IntPtr BuildHandleListAttributeList(
            IReadOnlyList<SafeFileHandle> handles, out IntPtr handleArray)
        {
            handleArray = IntPtr.Zero;

            // Two-call sizing: the first call is EXPECTED to fail with ERROR_INSUFFICIENT_BUFFER
            // and exists only to fill in the size.
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
            if (size == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(),
                    "InitializeProcThreadAttributeList could not report a size");

            var list = Marshal.AllocHGlobal(size);
            try
            {
                if (!InitializeProcThreadAttributeList(list, 1, 0, ref size))
                    throw new Win32Exception(Marshal.GetLastWin32Error(),
                        "InitializeProcThreadAttributeList failed");

                handleArray = Marshal.AllocHGlobal(IntPtr.Size * handles.Count);
                for (var i = 0; i < handles.Count; i++)
                    Marshal.WriteIntPtr(handleArray, i * IntPtr.Size, handles[i].DangerousGetHandle());

                if (!UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                        handleArray, IntPtr.Size * handles.Count, IntPtr.Zero, IntPtr.Zero))
                {
                    var error = Marshal.GetLastWin32Error();
                    DeleteProcThreadAttributeList(list);
                    throw new Win32Exception(error, "UpdateProcThreadAttribute failed");
                }
            }
            catch
            {
                Marshal.FreeHGlobal(list);
                if (handleArray != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(handleArray);
                    handleArray = IntPtr.Zero;
                }
                throw;
            }

            return list;
        }

        /// <summary>
        /// Builds the UTF-16 <c>name=value\0...\0\0</c> block from
        /// <see cref="ProcessStartInfo.Environment"/>. That dictionary is seeded with this
        /// process's environment, so the child inherits everything the old <c>Process.Start</c>
        /// path gave it — including <c>BEAGLETERM_INSTANCE</c> and
        /// <c>BEAGLE_LOCAL_IDLE_SHUTDOWN_SECONDS</c>, which tests depend on reaching the daemon —
        /// plus the explicit <c>PSHOME</c> override.
        /// </summary>
        internal static IntPtr BuildEnvironmentBlock(ProcessStartInfo psi)
        {
            var builder = new StringBuilder();
            foreach (var entry in psi.Environment
                         .Where(e => e.Key.Length > 0)
                         .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                builder.Append(entry.Key).Append('=').Append(entry.Value).Append('\0');
            }
            builder.Append('\0');

            return Marshal.StringToHGlobalUni(builder.ToString());
        }

        /// <summary>
        /// Joins FileName + ArgumentList into a command line using the Windows argv quoting rules,
        /// which is what <see cref="ProcessStartInfo.ArgumentList"/> means. The executable is always
        /// quoted so <c>CreateProcess</c>'s space-ambiguity search never applies to it.
        /// </summary>
        internal static string BuildCommandLine(ProcessStartInfo psi)
        {
            var builder = new StringBuilder();
            AppendQuoted(builder, psi.FileName);
            foreach (var argument in psi.ArgumentList)
            {
                builder.Append(' ');
                AppendArgument(builder, argument);
            }
            return builder.ToString();
        }

        private static void AppendQuoted(StringBuilder builder, string value)
        {
            builder.Append('"').Append(value).Append('"');
        }

        private static void AppendArgument(StringBuilder builder, string argument)
        {
            if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
            {
                builder.Append(argument);
                return;
            }

            builder.Append('"');
            for (var i = 0; i < argument.Length; i++)
            {
                var backslashes = 0;
                while (i < argument.Length && argument[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i == argument.Length)
                {
                    // Trailing backslashes precede the closing quote, so they must be doubled.
                    builder.Append('\\', backslashes * 2);
                    break;
                }

                if (argument[i] == '"')
                    builder.Append('\\', backslashes * 2 + 1).Append('"');
                else
                    builder.Append('\\', backslashes).Append(argument[i]);
            }
            builder.Append('"');
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            public int bInheritHandle;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public IntPtr lpReserved;
            public IntPtr lpDesktop;
            public IntPtr lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct STARTUPINFOEX
        {
            public STARTUPINFO StartupInfo;
            public IntPtr lpAttributeList;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode,
            EntryPoint = "CreateProcessW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            [In, Out] char[] lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string? lpCurrentDirectory,
            ref STARTUPINFOEX lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CreatePipe(
            out SafeFileHandle hReadPipe,
            out SafeFileHandle hWritePipe,
            ref SECURITY_ATTRIBUTES lpPipeAttributes,
            int nSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetHandleInformation(IntPtr hObject, int dwMask, int dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool InitializeProcThreadAttributeList(
            IntPtr lpAttributeList, int dwAttributeCount, int dwFlags, ref IntPtr lpSize);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UpdateProcThreadAttribute(
            IntPtr lpAttributeList,
            uint dwFlags,
            IntPtr attribute,
            IntPtr lpValue,
            IntPtr cbSize,
            IntPtr lpPreviousValue,
            IntPtr lpReturnSize);

        [DllImport("kernel32.dll")]
        private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);
    }
}

/// <summary>
/// A started child process, in the shape <see cref="LocalSessionBridge"/> needs: the two reader
/// streams, an id, and an exit state that is safe to ask about the instant after the spawn.
///
/// <para>
/// Two backings, one surface. On Windows it wraps the raw <c>PROCESS_INFORMATION.hProcess</c> from
/// <see cref="DetachedProcessLauncher"/>; elsewhere it wraps a plain <see cref="Process"/>. The
/// exit state is read from the process HANDLE, not from a <see cref="Process"/> object looked up by
/// id, because a daemon that loses the spawn race exits in milliseconds — a
/// <c>Process.GetProcessById</c> lookup can miss it entirely and lose the exit code 3 that the
/// bridge's retry-onto-the-incumbent path is keyed on. A handle we already hold cannot be recycled
/// out from under us.
/// </para>
/// </summary>
internal sealed class DetachedProcess : IDisposable
{
    private const int WAIT_OBJECT_0 = 0;

    private readonly Process? _managed;
    private readonly SafeProcessHandle? _handle;
    private int _disposed;

    public int Id { get; }
    public StreamReader StandardOutput { get; }
    public StreamReader StandardError { get; }

    private DetachedProcess(Process? managed, SafeProcessHandle? handle, int id,
        StreamReader standardOutput, StreamReader standardError)
    {
        _managed = managed;
        _handle = handle;
        Id = id;
        StandardOutput = standardOutput;
        StandardError = standardError;
    }

    /// <summary>Unix/macOS path: .NET's own spawn, which closes descriptors above stderr.</summary>
    internal static DetachedProcess FromManaged(ProcessStartInfo psi)
    {
        var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{psi.FileName}'");

        // Drop our end of the child's stdin pipe at once: nothing writes to it, and holding it open
        // would keep a handle alive on both sides for the daemon's whole unbounded life.
        try { process.StandardInput.Close(); } catch { }

        return new DetachedProcess(process, handle: null, process.Id,
            process.StandardOutput, process.StandardError);
    }

    /// <summary>Windows path: handles from our own <c>CreateProcess</c>.</summary>
    internal static DetachedProcess FromNative(SafeProcessHandle handle, int id,
        SafeFileHandle standardOutput, SafeFileHandle standardError)
    {
        // Encoding: the daemon prints an ASCII socket path and ASCII diagnostics, and UTF-8 is what
        // .NET writes for a redirected Console on every platform we ship.
        var stdout = new StreamReader(new FileStream(standardOutput, FileAccess.Read), Encoding.UTF8);
        var stderr = new StreamReader(new FileStream(standardError, FileAccess.Read), Encoding.UTF8);
        return new DetachedProcess(managed: null, handle, id, stdout, stderr);
    }

    public bool HasExited
    {
        get
        {
            if (_managed is not null)
                return _managed.HasExited;

            // A zero-timeout wait is the race-free question. Reading the exit code and comparing it
            // to STILL_ACTIVE is not: a process that genuinely exits with 259 would be reported as
            // running forever.
            return WaitForSingleObject(_handle!, 0) == WAIT_OBJECT_0;
        }
    }

    public int ExitCode
    {
        get
        {
            if (_managed is not null)
                return _managed.ExitCode;

            if (!GetExitCodeProcess(_handle!, out var code))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "GetExitCodeProcess failed");
            return code;
        }
    }

    /// <summary>
    /// Waits up to <paramref name="milliseconds"/> for the child to exit; returns whether it has.
    ///
    /// <para>
    /// Needed because "the child's stdout reached EOF" and "the child has exited" are not the same
    /// instant. The daemon that loses the socket-bind race prints its refusal and exits with code
    /// 3, and the spawner reads EOF a few microseconds BEFORE the exit is observable — so a bare
    /// <see cref="HasExited"/> check at that moment says "still running", the exit code is never
    /// read, and losing the race is reported as the generic "did not report a socket path"
    /// instead of retrying onto the incumbent daemon. Giving the exit a bounded moment to land
    /// makes that detection deterministic rather than a race the fast path usually loses.
    /// </para>
    /// </summary>
    public bool WaitForExit(int milliseconds)
    {
        if (_managed is not null) return _managed.WaitForExit(milliseconds);
        return WaitForSingleObject(_handle!, (uint)milliseconds) == WAIT_OBJECT_0;
    }

    public void Kill()
    {
        if (_managed is not null)
        {
            _managed.Kill();
            return;
        }

        TerminateProcess(_handle!, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        // Streams first: they own the parent ends of the pipes. Releasing the process handle does
        // NOT release those, and a leaked pipe handle here is the same class of bug as the one this
        // whole file exists to fix.
        //
        // Note this is a DELIBERATE difference from Process.Dispose, which leaves the standard
        // streams open once they have been read synchronously ("the user may hold a reference") —
        // i.e. it leaks them, in exactly the direction we are closing. Closing is right: the daemon
        // outlives us, so nobody will ever read these again, and a detached daemon writing to a
        // pipe with no reader gets ERROR_BROKEN_PIPE, which .NET's console stream maps to success
        // rather than an exception. The visible consequence is that the "[LocalSessionServer]"
        // stderr drain stops at detach — by design; the daemon's own ServerLog is the record after
        // that point.
        try { StandardOutput.Dispose(); } catch { }
        try { StandardError.Dispose(); } catch { }

        _managed?.Dispose();
        _handle?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle handle, out int exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);
}

using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using BeagleTerm.PowerShell;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Launcher mode (Windows): this executable started under a ticket path
/// (<c>…\beagle-ticket-&lt;token&gt;\..\BeagleTerm.SessionServer.exe</c>) by a session runspace,
/// standing in for a native command so that command starts with the SESSION's environment. See
/// <see cref="SessionEnvironmentCommandBinder"/> for why, and
/// <see cref="SessionEnvironmentTickets"/> for the hand-off.
/// </summary>
/// <remarks>
/// <para>
/// It starts the target with the command line PowerShell built (the arguments after the program
/// token, verbatim), the session's environment, the inherited standard handles and the inherited
/// working directory; waits; and exits with the target's exit code — so <c>$?</c>,
/// <c>$LASTEXITCODE</c>, <c>&amp;&amp;</c> and pipes behave as if the target had been started
/// directly. Checked before anything else in <c>Program</c>: it must not set PSHOME, start a
/// logger or touch the PowerShell SDK.
/// </para>
/// <para>
/// The target is held in a job that kills it if this process is killed: stopping a pipeline
/// (Ctrl+C in the shell) kills the process PowerShell started, which is this one, and the target
/// must go with it as it would have when it was that process. Only the target is in the job
/// (<c>JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK</c>): its own children were never killed with it and
/// still are not. A GUI target is started and left, as PowerShell leaves one.
/// </para>
/// </remarks>
internal static class SessionEnvironmentLauncher
{
    /// <summary>
    /// When this process was started as a launcher, runs the ticket's command and returns true
    /// with its exit code. False for every ordinary start.
    /// </summary>
    internal static bool TryRun(string[] args, out int exitCode)
    {
        exitCode = 0;
        if (!OperatingSystem.IsWindows()) return false;

        var commandLine = Marshal.PtrToStringUni(GetCommandLineW()) ?? "";
        var (program, rest) = SplitProgram(commandLine);
        if (SessionEnvironmentTickets.TokenFromProgramPath(program) is not { } token) return false;

        try
        {
            exitCode = Run(token, rest, args);
        }
        finally
        {
            SessionEnvironmentTickets.ReleaseWindowsTicket(token);
        }
        return true;
    }

    /// <summary>
    /// Splits a Windows command line into its program token and the rest, the way
    /// <c>CreateProcess</c> reads the program: a quoted token runs to the next quote, an unquoted
    /// one to the first blank.
    /// </summary>
    internal static (string Program, string Arguments) SplitProgram(string commandLine)
    {
        if (commandLine.StartsWith('"'))
        {
            var close = commandLine.IndexOf('"', 1);
            return close < 0
                ? (commandLine[1..], "")
                : (commandLine[1..close], commandLine[(close + 1)..]);
        }
        var blank = commandLine.IndexOfAny([' ', '\t']);
        return blank < 0 ? (commandLine, "") : (commandLine[..blank], commandLine[blank..]);
    }

    /// <summary>
    /// The arguments as PowerShell's legacy passing style would have written them for a
    /// <c>.cmd</c>/<c>.bat</c>/<c>cmd.exe</c>-family target (<c>NativeCommandParameterBinder</c>):
    /// an argument with whitespace is wrapped in quotes with its trailing backslashes doubled,
    /// anything else goes as is, and an empty argument is dropped. PowerShell applied the standard
    /// style to the ticket path (an .exe); <paramref name="args"/> is that command line parsed
    /// back, so this restores what the target would have received from PowerShell directly.
    /// </summary>
    internal static string LegacyArguments(IEnumerable<string> args)
    {
        var builder = new StringBuilder();
        foreach (var arg in args)
        {
            if (string.IsNullOrEmpty(arg)) continue;
            if (builder.Length > 0) builder.Append(' ');
            if (!NeedQuotes(arg))
            {
                builder.Append(arg);
                continue;
            }
            builder.Append('"').Append(arg);
            for (var i = arg.Length - 1; i >= 0 && arg[i] == '\\'; i--) builder.Append('\\');
            builder.Append('"');
        }
        return builder.ToString();
    }

    // NativeCommandParameterBinder.NeedQuotes: whitespace outside a quoted region.
    private static bool NeedQuotes(string value)
    {
        var quotes = 0;
        var escaped = false;
        var result = false;
        foreach (var c in value)
        {
            if (c == '"' && !escaped) quotes++;
            else if (char.IsWhiteSpace(c) && quotes % 2 == 0) result = true;
            escaped = c == '\\';
        }
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static int Run(string token, string rest, string[] args)
    {
        var ticket = SessionEnvironmentTickets.TakeWindowsTicket(token);
        if (ticket is null)
        {
            Console.Error.WriteLine("beagle-term: this command's session environment could not be read; it was not run");
            return 1;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ticket.Target,
            Arguments = ticket.Legacy ? LegacyArguments(args) : rest.TrimStart(' ', '\t'),
            UseShellExecute = false,
        };
        foreach (var name in ticket.Unset) startInfo.Environment.Remove(name);
        foreach (var (name, value) in ticket.Set) startInfo.Environment[name] = value;

        // The console's Ctrl+C reaches the target too; this process only waits for it and must not
        // die first and orphan it. (A registration, not an event: it lives exactly as long as Run.)
        using var ignoreInterrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context => context.Cancel = true);
        using var ignoreBreak = PosixSignalRegistration.Create(PosixSignal.SIGQUIT, context => context.Cancel = true);

        var gui = IsGuiExecutable(ticket.Target);
        using var job = gui ? null : CreateKillOnCloseJob();
        Process process;
        try
        {
            process = Process.Start(startInfo)!;
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine($"beagle-term: could not start '{Path.GetFileName(ticket.Target)}': {ex.Message}");
            return 1;
        }

        using (process)
        {
            if (gui) return 0;
            if (job is not null) AssignProcessToJobObject(job, process.Handle);
            process.WaitForExit();
            return process.ExitCode;
        }
    }

    /// <summary>Whether <paramref name="path"/> is a PE image for the Windows GUI subsystem.</summary>
    internal static bool IsGuiExecutable(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var reader = new BinaryReader(stream);
            if (stream.Length < 0x40 || reader.ReadUInt16() != 0x5A4D) return false; // "MZ"
            stream.Position = 0x3C;
            var peOffset = reader.ReadInt32();
            // Signature (4) + COFF header (20), then the optional header; Subsystem is at +68 in
            // both the PE32 and PE32+ layouts.
            if (peOffset <= 0 || peOffset + 24 + 70 > stream.Length) return false;
            stream.Position = peOffset;
            if (reader.ReadUInt32() != 0x00004550) return false; // "PE\0\0"
            stream.Position = peOffset + 24 + 68;
            return reader.ReadUInt16() == 2; // IMAGE_SUBSYSTEM_WINDOWS_GUI
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- job object -----------------------------------------------------------------------

    private const uint JobObjectLimitSilentBreakawayOk = 0x00001000;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectExtendedLimitInformationClass = 9;

    [SupportedOSPlatform("windows")]
    private static SafeJobHandle? CreateKillOnCloseJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job.IsInvalid)
        {
            job.Dispose();
            return null;
        }
        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose | JobObjectLimitSilentBreakawayOk,
            },
        };
        if (!SetInformationJobObject(job, JobObjectExtendedLimitInformationClass, ref info,
                (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
        {
            job.Dispose();
            return null;
        }
        return job;
    }

    internal sealed class SafeJobHandle() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCommandLineW();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeJobHandle CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeJobHandle job, int infoClass,
        ref JobObjectExtendedLimitInformation info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}

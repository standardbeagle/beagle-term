using System.Globalization;
using System.Runtime.InteropServices;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.Utilities;
using Porta.Pty;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whether a terminal's program was ever started. A process is made in two steps: a copy of its parent (fork), which then
/// becomes the program (exec). A copy that never gets there has a pid, prints nothing and never ends, and its window said
/// "Waiting for claude to draw" for good; a program that runs and prints nothing looks the same from outside. The known
/// cause is fixed (Porta.Pty 2.2.6); what is left is a folder or a program file on a drive that does not answer.
/// <para>
/// Linux keeps the difference: a flag on each process, set by fork and cleared by exec. Under the job-control parent the
/// flag is not enough: bash runs a script that has no <c>#!</c> line itself, in the copy, which never becomes anything else.
/// There the copy must be inside exec at that moment, too (<see cref="IsInExec(int)"/>). What cannot be read is not judged, so a
/// program that runs is never taken for one that did not start, however quiet it is. macOS and Windows are not asked.
/// </para>
/// </summary>
internal static class ProgramNeverRan
{
    /// <summary>How long a program may take to start. Starting takes milliseconds; a busy host or a disk that spins up, seconds.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>The outcome's cause, and what the window goes by.</summary>
    internal const string Cause = "never-ran";

    private const uint ForkedNotExecuted = 0x40; // PF_FORKNOEXEC, include/linux/sched.h

    /// <summary>Whether <paramref name="connection"/>'s program, or the job-control parent it runs under, is still a copy.</summary>
    internal static bool Is(IPtyConnection connection)
    {
        // Only a terminal this daemon started: its own child, or its PTY host's.
        if (!OperatingSystem.IsLinux() || connection is LiveUpgrade.AdoptedPtyConnection) return false;
        int pid;
        try { pid = connection.Pid; }
        catch (Exception) { return false; }
        var parent = connection is HostPtyConnection hosted ? hosted.Client.HostPid : Environment.ProcessId;
        return IsCopyOf(pid, parent) || (JobControlParent.ProgramOf(pid) is { } job && IsStuckJob(job, pid));
    }

    /// <summary>Whether <paramref name="job"/>, which the job-control parent <paramref name="parent"/> made, is still waiting to become its program.</summary>
    internal static bool IsStuckJob(int job, int parent) => IsCopyOf(job, parent) && IsInExec(job);

    /// <summary>
    /// Whether <paramref name="pid"/> is inside exec now, by the kernel's word (<c>/proc/pid/syscall</c>). False when that may
    /// not be read: a host that restricts tracing lets a process read it of what it started only.
    /// </summary>
    private static bool IsInExec(int pid)
    {
        try { return IsInExec(File.ReadAllText($"/proc/{pid}/syscall"), RuntimeInformation.ProcessArchitecture); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary><paramref name="syscall"/>: the call's number and its arguments, or <c>running</c>.</summary>
    internal static bool IsInExec(string syscall, Architecture architecture) => (architecture, syscall.Split(' ')[0].Trim()) is
        (Architecture.X64, "59" or "322") or (Architecture.Arm64, "221" or "281"); // execve, execveat

    /// <summary>Whether <paramref name="pid"/> is a child of <paramref name="parent"/> that has not become its program.</summary>
    internal static bool IsCopyOf(int pid, int parent) => JobControlParent.ReadStat(pid) is { } stat && IsCopyOf(stat, parent);

    internal static bool IsCopyOf(string stat, int parent)
    {
        var fields = JobControlParent.AfterComm(stat); // state, ppid, pgrp, session, tty, tpgid, flags
        return fields.Length > 6 && fields[0] is not ("Z" or "X")
            && int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var ppid) && ppid == parent
            && uint.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var flags)
            && (flags & ForkedNotExecuted) != 0;
    }

    /// <summary>What the user is told.</summary>
    internal static string Message(string? command) =>
        $"{(CommandLog.Program(command) is { Length: > 0 } p ? p : "The program")} did not start within {Limit.TotalSeconds:0} seconds, so BeagleTerm " +
        "ended it. The folder it starts in, or the program itself, may be on a drive that does not answer.";
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>How a tman command ended. <see cref="Verdict"/> is the one word the machine state is made of.</summary>
internal sealed record TmanResult(int ExitCode, string Stdout, string Stderr, bool TimedOut, bool StartFailed, bool TooLarge = false)
{
    /// <summary><c>ok</c>, <c>no-tman</c> (no tman on that machine) or <c>unreachable</c> (the machine did not answer).</summary>
    public string Verdict(bool viaSsh)
    {
        if (TimedOut) return "unreachable";
        if (StartFailed) return viaSsh ? "unreachable" : "no-tman";
        if (viaSsh && ExitCode == 255) return "unreachable";
        if (TmanExec.SaysNoTman(ExitCode, Stderr)) return "no-tman";
        return "ok";
    }

    /// <summary>Whether it was the machine that ended it: tman failed there, or its ssh turned the sign-in away. One that is off says neither.</summary>
    public bool IsFromTheMachine(bool viaSsh) => Verdict(viaSsh) != "unreachable"
        || !TimedOut && !StartFailed && TurnedAway.Any(t => Stderr.Contains(t, StringComparison.Ordinal));

    private static readonly string[] TurnedAway = ["Permission denied", "Host key verification failed", "Connection refused"];
}

/// <summary>A way to start a program on a machine: locally, over ssh, or in a WSL distro of this host.</summary>
internal interface ITmanTransport
{
    string Machine { get; }
    bool ViaSsh { get; }

    /// <summary>The program and argument list that runs <c>tman &lt;args&gt;</c> on the machine.</summary>
    (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs);

    /// <summary>
    /// The program and arguments that run <c>sh &lt;shArgs&gt;</c> on the machine (a script then goes on its stdin), or
    /// null where there is no POSIX shell to run (a Windows machine). Every argument must be a plain word.
    /// </summary>
    (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs) => null;

    /// <summary>
    /// The program and arguments that run another fleet tool on the machine (<c>fleet-run</c> beside tman), or null where
    /// this transport cannot: same rules as tman's own command line (plain words or safely quotable text only).
    /// </summary>
    (string File, IReadOnlyList<string> Args)? ProgramFor(string program, IReadOnlyList<string> args) => null;

    /// <summary>The connection kept open for reads, on a machine where each start would be a login; null elsewhere.</summary>
    HeldSshShell? Shell => null;
}

/// <summary>
/// Runs tman on a machine with a hard deadline, and builds the command lines that do it.
/// <para>
/// <b>SSH:</b> the OpenSSH client (<c>ssh</c>, on Linux, macOS and Windows 10+), so the user's own
/// <c>~/.ssh/config</c> aliases and agent work as they do in a terminal. <c>BatchMode</c> (never a
/// prompt), a connect timeout, and host keys checked against what the user already trusts and NEVER
/// written: <c>StrictHostKeyChecking=yes</c> + <c>UpdateHostKeys=no</c> (an unknown host is
/// <c>unreachable</c>, not learned). <c>BEAGLETERM_SSH_KNOWN_HOSTS</c> points it at another file, the
/// same switch the app's own SSH honours (AGENTS.md security rule 4).
/// </para>
/// <para>
/// <b>The remote command is one bare line valid in sh, cmd and PowerShell</b> — a Windows OpenSSH
/// server's default shell may be either of the last two. So: no <c>&amp;&amp;</c>, no redirection,
/// no variables, and every argument either a plain word or double-quoted text free of anything a
/// shell expands (<see cref="RemoteCommandLine"/> refuses the rest rather than escaping it).
/// </para>
/// </summary>
/// <summary>What a <c>tman kill &lt;id&gt;</c> did, read from its exit.</summary>
internal enum TmanKillOutcome
{
    /// <summary>Exit 0: the run was killed (an older tman also answers 0 when there was nothing to kill).</summary>
    Killed,
    /// <summary>Exit 3: no live run matched — it had already ended, or never existed. Nothing was done.</summary>
    NotLive,
    /// <summary>Anything else: part of the run's tree survived, or tman refused the command.</summary>
    Failed,
}

internal static class TmanExec
{
    internal const int ConnectTimeoutSeconds = 5;

    /// <summary>
    /// <c>tman kill &lt;id&gt;</c>'s exit when the id matched no live run. Before it, tman printed "no matching
    /// live runs" and exited 0, so an older tman's 0 still covers that case; 1 is a tree that survived.
    /// </summary>
    internal const int KillNotLive = 3;

    /// <summary><c>tman start-now</c>'s "refused: it would delay a run that is protected"; its <c>refused</c> list names that run.</summary>
    internal const int StartNowRefused = 5;

    internal static TmanKillOutcome KillOutcome(int exitCode) => exitCode switch
    {
        0 => TmanKillOutcome.Killed,
        KillNotLive => TmanKillOutcome.NotLive,
        _ => TmanKillOutcome.Failed,
    };
    /// <summary>The most kept of one answer (a machine with thousands of runs answers megabytes). Past it the answer is no answer, and says so.</summary>
    internal const int MaxOutputChars = 32 * 1024 * 1024;

    /// <summary>The executable name of tman on this host.</summary>
    internal static string LocalTman => Environment.GetEnvironmentVariable("BEAGLE_TMAN") is { Length: > 0 } t ? t : "tman";

    /// <summary>The OpenSSH client.</summary>
    internal static string SshClient => Environment.GetEnvironmentVariable("BEAGLE_FLEET_SSH") is { Length: > 0 } s ? s : "ssh";

    /// <summary>Whether a plain argument passes to every shell unchanged.</summary>
    internal static bool IsPlainWord(string arg) =>
        arg.Length is > 0 and <= 256 && arg.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '=' or ':' or '/' or '@' or '+' or ',');

    /// <summary>
    /// Text that may be double-quoted for sh, cmd and PowerShell alike: nothing any of them expands
    /// or ends a quote on (<c>" $ ` % ! ^ \</c>, newlines) and nothing cmd treats specially even
    /// inside quotes.
    /// </summary>
    internal static bool IsQuotableText(string arg) =>
        arg.Length is > 0 and <= 256 && arg.All(c => c >= ' ' && c < 127 && c is not ('"' or '$' or '`' or '%' or '!' or '^' or '\\'));

    /// <summary>
    /// <c>tman &lt;args&gt;</c> as one line every remote shell runs the same way, or null when an
    /// argument cannot be written so (the caller refuses the action rather than risk an injection).
    /// </summary>
    internal static string? RemoteCommandLine(IReadOnlyList<string> tmanArgs) => RemoteCommandLine("tman", tmanArgs);

    /// <summary><c>&lt;program&gt; &lt;args&gt;</c> under the same rules (the program itself must be a plain word).</summary>
    internal static string? RemoteCommandLine(string program, IReadOnlyList<string> args)
    {
        if (!IsPlainWord(program)) return null;
        var sb = new StringBuilder(program);
        foreach (var a in args)
        {
            sb.Append(' ');
            if (IsPlainWord(a)) sb.Append(a);
            else if (IsQuotableText(a)) sb.Append('"').Append(a).Append('"');
            else return null;
        }
        return sb.ToString();
    }

    /// <summary>The ssh options every fleet call uses; the destination and command follow.</summary>
    internal static List<string> SshOptions(string? knownHostsOverride = null)
    {
        var opts = new List<string>
        {
            "-o", "BatchMode=yes",
            "-o", $"ConnectTimeout={ConnectTimeoutSeconds}",
            "-o", "StrictHostKeyChecking=yes",
            "-o", "UpdateHostKeys=no",
            "-o", "LogLevel=ERROR",
            // Answers are JSON, a busy machine's run listing tens of megabytes of it, read again every few minutes.
            "-o", "Compression=yes",
            "-T",
        };
        var known = knownHostsOverride ?? Environment.GetEnvironmentVariable("BEAGLETERM_SSH_KNOWN_HOSTS");
        if (!string.IsNullOrEmpty(known)) { opts.Add("-o"); opts.Add("UserKnownHostsFile=" + known); }
        return opts;
    }

    /// <summary>
    /// Whether a failed command means "there is no tman here": sh (127, "not found"), cmd (9009, "is
    /// not recognized as an internal or external command") and PowerShell ("is not recognized as … the
    /// name of a cmdlet", <c>CommandNotFoundException</c>).
    /// </summary>
    internal static bool SaysNoTman(int exitCode, string stderr)
    {
        if (exitCode == 0) return false;
        if (exitCode is 127 or 9009) return true;
        return stderr.Contains("is not recognized", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("CommandNotFoundException", StringComparison.Ordinal)
            || stderr.Contains("tman: not found", StringComparison.Ordinal)
            || stderr.Contains("tman: command not found", StringComparison.Ordinal)
            || stderr.Contains("No such file or directory", StringComparison.Ordinal) && stderr.Contains("tman", StringComparison.Ordinal);
    }

    /// <summary>Runs <c>tman &lt;args&gt;</c> through <paramref name="transport"/>; never throws for the program's own failure.</summary>
    public static Task<TmanResult> RunAsync(ITmanTransport transport, IReadOnlyList<string> tmanArgs, TimeSpan timeout, CancellationToken ct)
        => RunWithInputAsync(transport, tmanArgs, null, timeout, ct);

    /// <summary>
    /// <see cref="RunAsync"/> with <paramref name="stdin"/> written to the command: for what may not be an argument, which
    /// every user of that machine can read in its process list.
    /// </summary>
    public static async Task<TmanResult> RunWithInputAsync(ITmanTransport transport, IReadOnlyList<string> tmanArgs, string? stdin, TimeSpan timeout,
        CancellationToken ct)
    {
        (string File, IReadOnlyList<string> Args) cmd;
        try { cmd = transport.CommandFor(tmanArgs); }
        catch (ArgumentException) { return new TmanResult(-1, "", "argument refused", false, true); }
        if (stdin is null && transport.Shell is { } shell && IsRead(tmanArgs)
            && await shell.RunAsync(RemoteCommandLine(tmanArgs)!, null, timeout, ct).ConfigureAwait(false) is { } read) return read;
        return await RunProcessAsync(cmd.File, cmd.Args, timeout, ct, stdin).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs another fleet tool (<c>fleet-run</c>) through <paramref name="transport"/>; a transport that cannot is answered as
    /// that tool missing there (exit 127), never thrown.
    /// </summary>
    public static async Task<TmanResult> RunProgramAsync(ITmanTransport transport, string program, IReadOnlyList<string> args, TimeSpan timeout,
        CancellationToken ct)
    {
        (string File, IReadOnlyList<string> Args)? cmd;
        try { cmd = transport.ProgramFor(program, args); }
        catch (ArgumentException) { cmd = null; }
        if (cmd is not { } c) return new TmanResult(127, "", program + ": not found", false, false);
        // The mode file of a two-mode host, read on every poll of a machine that is away.
        if (program == "cat" && transport.Shell is { } shell
            && await shell.RunAsync(RemoteCommandLine(program, args)!, null, timeout, ct).ConfigureAwait(false) is { } read) return read;
        return await RunProcessAsync(c.File, c.Args, timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether a tman command only reads, so it may go over the kept connection and be asked twice. Everything that starts, stops or books
    /// something has a connection of its own: it runs once, and may take its time.
    /// </summary>
    private static bool IsRead(IReadOnlyList<string> tmanArgs) => FleetHostRead.WhatOf(tmanArgs) is not null || tmanArgs is ["status", _, "--json"];

    /// <summary>
    /// Runs <c>sh &lt;shArgs&gt;</c> on the machine with <paramref name="script"/> as its input, a script that only reads: its stdout, or null
    /// when it failed or there is no shell there.
    /// </summary>
    public static async Task<string?> RunScriptAsync(ITmanTransport transport, IReadOnlyList<string> shArgs, string script, TimeSpan timeout, CancellationToken ct)
    {
        if (transport.ShellFor(shArgs) is not { } cmd) return null;
        if (transport.Shell is { } shell
            && await shell.RunAsync("sh " + string.Join(' ', shArgs), script, timeout, ct).ConfigureAwait(false) is { } read)
            return read.TimedOut || read.StartFailed || read.TooLarge || read.ExitCode == 255 ? null : read.Stdout;
        return await Provenance.ProcChain.RunShAsync(cmd.File, cmd.Args, script, timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs <c>tman &lt;args&gt;</c> and hands its output to <paramref name="read"/> as it arrives, so an answer of any size can be
    /// read. The result's <c>Stdout</c> is empty. The deadline is on silence (<paramref name="silence"/> without a byte), with
    /// <paramref name="atMost"/> over the whole: a long answer over a slow line is not a machine that does not answer.
    /// </summary>
    public static async Task<TmanResult> StreamAsync(ITmanTransport transport, IReadOnlyList<string> tmanArgs, Func<Stream, CancellationToken, Task> read,
        TimeSpan silence, TimeSpan atMost, CancellationToken ct)
    {
        (string File, IReadOnlyList<string> Args) cmd;
        try { cmd = transport.CommandFor(tmanArgs); }
        catch (ArgumentException) { return new TmanResult(-1, "", "argument refused", false, true); }
        if (!FleetToolGate.Allows(cmd.File, cmd.Args)) return new TmanResult(-1, "", FleetToolGate.Refused, false, true);
        if (Start(cmd.File, cmd.Args) is not { } process) return new TmanResult(-1, "", "", false, true);
        return await ReadWithinAsync(process, read, silence, atMost, ct).ConfigureAwait(false);
    }

    /// <summary><see cref="StreamAsync"/> of a program already started: read, ended when a deadline passes, and disposed.</summary>
    internal static async Task<TmanResult> ReadWithinAsync(Process process, Func<Stream, CancellationToken, Task> read,
        TimeSpan silence, TimeSpan atMost, CancellationToken ct)
    {
        using (process)
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            var stderr = ReadBoundedAsync(process.StandardError, MaxOutputChars);
            using var whole = CancellationTokenSource.CreateLinkedTokenSource(ct);
            whole.CancelAfter(atMost);
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(whole.Token);
            quiet.CancelAfter(silence);
            var timedOut = false;
            try
            {
                using var stdout = new HeardStream(process.StandardOutput.BaseStream, () => quiet.CancelAfter(silence));
                var reading = ReadAllAsync(stdout, quiet.Token);
                // On Windows a read of a pipe that has begun does not hear its token: waiting for the read itself would wait
                // for ever on a program that says nothing, and never reach the kill that ends it.
                _ = reading.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                await reading.WaitAsync(quiet.Token).ConfigureAwait(false);
                await process.WaitForExitAsync(quiet.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); } catch (Exception kx) when (kx is InvalidOperationException or Win32Exception or AggregateException) { }
            }
            var e = "";
            try
            {
                if (await Task.WhenAny(stderr, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false) == stderr)
                    e = await stderr.ConfigureAwait(false);
            }
            catch (IOException) { }
            ct.ThrowIfCancellationRequested();
            return new TmanResult(timedOut ? -1 : process.ExitCode, "", e, timedOut, false);
        }

        async Task ReadAllAsync(Stream stdout, CancellationToken token)
        {
            await read(stdout, token).ConfigureAwait(false);
            // Whatever the reader left: a program whose output nobody takes never exits.
            await stdout.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
        }
    }

    /// <summary>A read-only stream that says each time bytes arrive.</summary>
    internal sealed class HeardStream(Stream inner, Action heard) : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n > 0) heard();
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            if (n > 0) heard();
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal static async Task<TmanResult> RunProcessAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct,
        string? stdin = null)
    {
        if (!FleetToolGate.Allows(file, args)) return new TmanResult(-1, "", FleetToolGate.Refused, false, true);
        if (Start(file, args) is not { } process) return new TmanResult(-1, "", "", false, true);
        using (process)
        {
            try
            {
                // One short line (a grant): it fits the pipe, so this cannot wait for the program to read.
                if (stdin is not null) process.StandardInput.Write(stdin);
                process.StandardInput.Close();
            }
            catch (IOException) { }
            var stdout = ReadBoundedAsync(process.StandardOutput, MaxOutputChars + 1);
            var stderr = ReadBoundedAsync(process.StandardError, MaxOutputChars);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var timedOut = false;
            try { await process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { process.Kill(entireProcessTree: true); } catch (Exception kx) when (kx is InvalidOperationException or Win32Exception or AggregateException) { }
            }
            string o = "", e = "";
            try
            {
                var both = Task.WhenAll(stdout, stderr);
                if (await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false) == both)
                {
                    o = await stdout.ConfigureAwait(false);
                    e = await stderr.ConfigureAwait(false);
                }
            }
            catch (IOException) { }
            ct.ThrowIfCancellationRequested();
            return new TmanResult(timedOut ? -1 : process.ExitCode, o, e, timedOut, false, TooLarge: o.Length > MaxOutputChars);
        }
    }

    /// <summary>The program started with its streams redirected, or null when it could not be.</summary>
    internal static Process? Start(string file, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(file))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // Home, where tman ran when the daemon did: the daemon's own directory is / (LaunchDirectory.ForDaemon).
            WorkingDirectory = BeagleTerm.Utilities.LaunchDirectory.ForChildren(),
            StandardInputEncoding = BeagleTerm.Utilities.ProcessRunner.StdinEncoding,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try { return Process.Start(psi); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException) { return null; }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new StringBuilder();
        var buf = new char[8192];
        int n;
        while ((n = await reader.ReadAsync(buf.AsMemory()).ConfigureAwait(false)) > 0)
            if (sb.Length < maxChars) sb.Append(buf, 0, Math.Min(n, maxChars - sb.Length));
        return sb.ToString();
    }
}

/// <summary>tman on this daemon's own host.</summary>
internal sealed class LocalTmanTransport(string machine) : ITmanTransport
{
    public string Machine { get; } = machine;
    public bool ViaSsh => false;
    public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) => (TmanExec.LocalTman, tmanArgs);

    public (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs) =>
        OperatingSystem.IsWindows() || !shArgs.All(TmanExec.IsPlainWord) ? null : ("sh", shArgs);

    public (string File, IReadOnlyList<string> Args)? ProgramFor(string program, IReadOnlyList<string> args) =>
        TmanExec.IsPlainWord(program) ? (program, args) : null;
}

/// <summary>tman on a machine reached with the OpenSSH client.</summary>
internal sealed class SshTmanTransport : ITmanTransport
{
    private readonly string _target;

    public SshTmanTransport(string machine, string target, bool windows = false)
    {
        if (!FleetInventory.IsSshTarget(target)) throw new ArgumentException("not an ssh destination", nameof(target));
        Machine = machine;
        _target = target;
        Shell = new HeldSshShell(() =>
        {
            var args = TmanExec.SshOptions();
            // A connection nobody uses for a minute must still notice that its machine is gone.
            args.AddRange(["-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3"]);
            // Held for days, it must not hold what the user's config forwards for this host: a port of theirs, or their agent.
            args.AddRange(["-o", "ClearAllForwardings=yes", "-o", "ForwardAgent=no", "-o", "ForwardX11=no", "--", _target, HeldSshShell.ShellCommand(windows)]);
            return FleetToolGate.Allows(TmanExec.SshClient, args) ? TmanExec.Start(TmanExec.SshClient, args) : null;
        }, windows);
    }

    public HeldSshShell? Shell { get; }

    public string Machine { get; }
    public bool ViaSsh => true;

    public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs)
    {
        var line = TmanExec.RemoteCommandLine(tmanArgs) ?? throw new ArgumentException("an argument cannot be sent to a remote shell safely");
        var args = TmanExec.SshOptions();
        args.Add("--");
        args.Add(_target);
        args.Add(line);
        return (TmanExec.SshClient, args);
    }

    /// <summary>
    /// The output of one fixed read-only line, over a connection of its own; null when it could not be run. Not over the held one:
    /// a line that does not answer in time would cost the polls theirs. The line goes to the remote shell as it is: a constant of
    /// ours, never anything a caller or a machine said.
    /// </summary>
    internal async Task<string?> RunLineAsync(string line, TimeSpan timeout, CancellationToken ct)
    {
        var args = TmanExec.SshOptions();
        args.AddRange(["--", _target, line]);
        return await Provenance.ProcChain.RunShAsync(TmanExec.SshClient, args, "", timeout, ct).ConfigureAwait(false);
    }

    /// <summary>One bare line, <c>sh &lt;words&gt;</c>: a POSIX host's login shell runs it as is.</summary>
    public (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs)
    {
        if (!shArgs.All(TmanExec.IsPlainWord)) return null;
        var args = TmanExec.SshOptions();
        args.Add("--");
        args.Add(_target);
        args.Add("sh " + string.Join(' ', shArgs));
        return (TmanExec.SshClient, args);
    }

    public (string File, IReadOnlyList<string> Args)? ProgramFor(string program, IReadOnlyList<string> programArgs)
    {
        if (TmanExec.RemoteCommandLine(program, programArgs) is not { } line) return null;
        var args = TmanExec.SshOptions();
        args.Add("--");
        args.Add(_target);
        args.Add(line);
        return (TmanExec.SshClient, args);
    }
}

/// <summary>tman in a WSL distro of this Windows host (<c>wsl.exe -d &lt;distro&gt; -- tman …</c>; no shell in between).</summary>
internal sealed class WslTmanTransport : ITmanTransport
{
    private readonly string _distro;

    public WslTmanTransport(string machine, string distro)
    {
        if (!FleetInventory.IsName(distro)) throw new ArgumentException("not a distro name", nameof(distro));
        Machine = machine;
        _distro = distro;
    }

    public string Machine { get; }
    public bool ViaSsh => true; // a wsl.exe failure is the distro not answering, like ssh's 255
    public (string File, IReadOnlyList<string> Args) CommandFor(IReadOnlyList<string> tmanArgs) =>
        (BeagleTerm.Utilities.WslCli.Executable, ["-d", _distro, "--", "tman", .. tmanArgs]);

    public (string File, IReadOnlyList<string> Args)? ShellFor(IReadOnlyList<string> shArgs) =>
        shArgs.All(TmanExec.IsPlainWord) ? (BeagleTerm.Utilities.WslCli.Executable, ["-d", _distro, "--", "sh", .. shArgs]) : null;

    public (string File, IReadOnlyList<string> Args)? ProgramFor(string program, IReadOnlyList<string> args) =>
        TmanExec.IsPlainWord(program) ? (BeagleTerm.Utilities.WslCli.Executable, ["-d", _distro, "--", program, .. args]) : null;
}

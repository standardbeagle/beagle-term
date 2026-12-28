using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// One ssh connection to a machine, kept open for the reads its polls are made of. Each read used to be an ssh start: two logins a poll on
/// every machine no window is connected to, ten thousand and more a day in its login log. OpenSSH shares a connection between clients only
/// on Unix (ControlMaster), so the connection is held the way both systems can: one ssh client whose remote end is a shell (<c>sh</c>, or
/// <c>cmd</c> on Windows) that reads the commands from its stdin, one at a time.
/// <para>
/// An answer is framed by a word made up for it: printed on a line of its own before the command runs, and after it with the exit code, on
/// both streams. What a shell says besides (cmd's banner and prompts) falls outside, or is blank lines.
/// </para>
/// <para>
/// Only reads go through it, because a read whose connection drops is asked again on a new one. A connection that dropped is noticed by the
/// next read, which opens another: that costs a login, never an answer. A command that does not answer in time ends the connection with it.
/// A machine that lets nobody hold a shell (a forced command, a shell that is neither) is read as before for <see cref="PlainFor"/>; one whose
/// new connections keep timing out, for <see cref="PlainAfterTimeouts"/>. One slow login is only that: every machine looks so when this
/// computer wakes, and reading them all with an ssh a read would be the flood of logins this ends.
/// Model: tests/Statewalk/models/checked/fleet-held-shell.kdl.
/// </para>
/// </summary>
/// <param name="start">Starts the ssh client with its streams redirected; null when it could not be.</param>
/// <param name="windows">Whether the shell is <c>cmd</c>.</param>
internal sealed class HeldSshShell(Func<Process?> start, bool windows, TimeProvider? time = null) : IDisposable
{
    internal static readonly TimeSpan PlainFor = TimeSpan.FromHours(1);

    internal static readonly TimeSpan PlainAfterTimeouts = TimeSpan.FromMinutes(10);

    /// <summary>A connection that timed out before it had given this many answers counts against the machine; two in a row, and it is read the other way.</summary>
    internal const int ProvenAfter = 5;

    /// <summary>From this age on a shell that finds no tman is given up: tman may have been installed since it logged in, in a directory its PATH lacks.</summary>
    internal static readonly TimeSpan StaleEnvironment = TimeSpan.FromMinutes(10);

    /// <summary>How long an ssh client whose streams have ended may take to exit, for its exit code.</summary>
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(2);

    /// <summary>The most a shell may say before the first command's answer begins (a login banner).</summary>
    private const int MaxPreamble = 64 * 1024;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private Process? _ssh;
    private DateTimeOffset _plainUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _openedAt;
    private int _answers;   // of the connection held now
    private int _timeouts;  // connections in a row that timed out before they had proven themselves
    private volatile bool _disposed;

    /// <summary>The remote command that is the shell.</summary>
    internal static string ShellCommand(bool windows) => windows ? "cmd /q /d" : "sh";

    /// <summary>
    /// Runs one line, or <c>sh</c> with <paramref name="script"/> on its stdin. Null means "ask it the other way": this machine lets no
    /// shell be held, or other reads had the connection for all of <paramref name="timeout"/>, which else counts from when the command is sent.
    /// </summary>
    public async Task<TmanResult?> RunAsync(string line, string? script, TimeSpan timeout, CancellationToken ct)
    {
        if (script is not null && windows) return null;
        if (!await TakeTurnAsync(timeout, ct).ConfigureAwait(false)) return null;
        try
        {
            if (_disposed || _time.GetUtcNow() < _plainUntil) return null;
            if (_ssh is { } open)
            {
                // One that says nothing at all is a connection that died without a word (this computer slept): as good as dropped.
                if (await AskAsync(open, line, script, timeout, ct).ConfigureAwait(false) is { Result: { } answer } asked && (asked.Begun || !answer.TimedOut))
                    return Heard(answer);
                Drop();
                if (_disposed) return null;
            }
            if (start() is not { } ssh) return new TmanResult(-1, "", FleetToolGate.IsClosed ? FleetToolGate.Refused : "", false, true);
            _ssh = ssh;
            _openedAt = _time.GetUtcNow();
            _answers = 0;
            if (_disposed) { Drop(); return null; }
            if (windows) await SendAsync(ssh, "prompt $_\r\n").ConfigureAwait(false); // a line of its own for each answer, where the prompt would share it
            var first = await AskAsync(ssh, line, script, timeout, ct).ConfigureAwait(false);
            if (first.Result is { } r) return Heard(r);
            var exit = await ExitOfAsync(ssh, ct).ConfigureAwait(false);
            Drop();
            // ssh's own word that it did not get there. Any other end is a machine that was reached and has no such shell for us.
            if (exit == 255) return new TmanResult(255, "", first.Stderr, false, false);
            if (exit is not null && !_disposed) _plainUntil = _time.GetUtcNow() + PlainFor;
            return null;
        }
        catch (OperationCanceledException) { Drop(); throw; } // its answer may still come, and would be read as the next one's
        finally { _turn.Release(); }
    }

    /// <summary>Counts an answer, or a timeout (which has ended the connection). Null once the machine is to be asked the other way.</summary>
    private TmanResult? Heard(TmanResult answer)
    {
        if (!answer.TimedOut)
        {
            if (++_answers >= ProvenAfter) _timeouts = 0;
            if (answer.Verdict(viaSsh: true) == "no-tman" && _time.GetUtcNow() - _openedAt >= StaleEnvironment) Drop();
            return answer;
        }
        if (_answers >= ProvenAfter || ++_timeouts < 2) return answer;
        _timeouts = 1; // tried again after the pause, one more is enough
        _plainUntil = _time.GetUtcNow() + PlainAfterTimeouts;
        return null;
    }

    private async Task<bool> TakeTurnAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var late = new CancellationTokenSource(timeout, _time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        try { await _turn.WaitAsync(either.Token).ConfigureAwait(false); return true; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    /// <summary>What came of one command: its result, or none when the connection ended first.</summary>
    private readonly record struct Answer(TmanResult? Result, bool Begun, string Stderr);

    private async Task<Answer> AskAsync(Process ssh, string line, string? script, TimeSpan timeout, CancellationToken ct)
    {
        var mark = "bt" + Guid.NewGuid().ToString("N");
        using var late = new CancellationTokenSource(timeout, _time);
        using var within = CancellationTokenSource.CreateLinkedTokenSource(ct, late.Token);
        var said = ReadErrorAsync(ssh.StandardError, mark);
        var answer = new Framed();
        var read = ReadAnswerAsync(ssh.StandardOutput, mark, answer);
        try
        {
            await SendAsync(ssh, Framing(mark, line, script)).WaitAsync(within.Token).ConfigureAwait(false);
            var whole = await read.WaitAsync(within.Token).ConfigureAwait(false);
            var stderr = await said.WaitAsync(within.Token).ConfigureAwait(false);
            return whole
                ? new(new TmanResult(answer.Exit, answer.Text, stderr, false, false, answer.TooLarge), true, stderr)
                : new(null, answer.Begun, stderr);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Drop();
            return new(new TmanResult(-1, "", "", true, false), answer.Begun, "");
        }
    }

    private string Framing(string mark, string line, string? script) => windows
        ? $"echo {mark}\r\n{line} <nul\r\necho.\r\necho {mark} %errorlevel%\r\n>&2 echo {mark}\r\n"
        : $"echo {mark}\n{line} {(script is null ? "</dev/null" : $"<<'{mark}'\n{script.ReplaceLineEndings("\n").TrimEnd('\n')}\n{mark}")}\n"
          + $"c=$?; echo; echo \"{mark} $c\"; echo {mark} >&2\n";

    private static async Task SendAsync(Process ssh, string text)
    {
        try
        {
            await ssh.StandardInput.WriteAsync(text).ConfigureAwait(false);
            await ssh.StandardInput.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException) { } // it has ended: the streams say so too
    }

    private sealed class Framed
    {
        public volatile bool Begun;
        public string Text = "";
        public int Exit;
        public bool TooLarge;
    }

    /// <summary>Reads up to the answer's last line. False when the stream ended before it.</summary>
    private static async Task<bool> ReadAnswerAsync(StreamReader from, string mark, Framed into)
    {
        var kept = new StringBuilder();
        var buffer = new char[8192];
        var tail = mark.Length + 32; // the last line: a newline, the word, an exit code, a newline
        while (await ReadSomeAsync(from, buffer).ConfigureAwait(false) is > 0 and var n)
        {
            var from0 = Math.Max(0, kept.Length - tail);
            kept.Append(buffer, 0, n);
            if (!into.Begun)
            {
                var sofar = kept.ToString();
                var at = sofar.IndexOf(mark, StringComparison.Ordinal);
                var end = at < 0 ? -1 : sofar.IndexOf('\n', at);
                if (end < 0)
                {
                    if (kept.Length > MaxPreamble) return false;
                    continue;
                }
                into.Begun = true;
                kept.Remove(0, end); // the newline stays: a command that prints nothing ends right after it
                from0 = 0;
            }
            var seen = kept.ToString(from0, kept.Length - from0);
            var last = seen.IndexOf("\n" + mark + " ", StringComparison.Ordinal);
            var over = last < 0 ? -1 : seen.IndexOf('\n', last + 1);
            if (over >= 0)
            {
                into.Exit = int.TryParse(seen.AsSpan(last + mark.Length + 2, over - last - mark.Length - 2).Trim(), NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var code) ? code : -1;
                into.Text = into.TooLarge ? "" : kept.ToString(0, from0 + last).Trim('\r', '\n');
                return true;
            }
            if (kept.Length <= TmanExec.MaxOutputChars) continue;
            into.TooLarge = true;
            kept.Remove(0, kept.Length - tail);
        }
        return false;
    }

    /// <summary>What the command wrote to stderr, up to the answer's word or the stream's end.</summary>
    private static async Task<string> ReadErrorAsync(StreamReader from, string mark)
    {
        var kept = new StringBuilder();
        var buffer = new char[4096];
        while (await ReadSomeAsync(from, buffer).ConfigureAwait(false) is > 0 and var n)
        {
            kept.Append(buffer, 0, n);
            var sofar = kept.ToString();
            var at = sofar.IndexOf(mark, StringComparison.Ordinal);
            if (at >= 0 && sofar.IndexOf('\n', at) >= 0) return sofar[..at].Trim('\r', '\n');
            if (kept.Length > MaxPreamble) kept.Remove(0, kept.Length - MaxPreamble / 2);
        }
        return kept.ToString().Trim('\r', '\n');
    }

    private static async Task<int> ReadSomeAsync(StreamReader from, char[] buffer)
    {
        try { return await from.ReadAsync(buffer.AsMemory()).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return 0; }
    }

    private async Task<int?> ExitOfAsync(Process ssh, CancellationToken ct)
    {
        try
        {
            await ssh.WaitForExitAsync(ct).WaitAsync(ExitWait, _time, ct).ConfigureAwait(false);
            return ssh.ExitCode;
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException) { return null; }
    }

    private void Drop()
    {
        if (Interlocked.Exchange(ref _ssh, null) is not { } ssh) return;
        try { ssh.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        ssh.Dispose();
    }

    public void Dispose()
    {
        _disposed = true;
        Drop();
    }
}

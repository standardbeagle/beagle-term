using System.Diagnostics;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// Shared utility for running external processes and capturing their output.
/// Replaces duplicated RunCommandAsync implementations across services.
/// </summary>
public static class ProcessRunner
{
    /// <summary>
    /// UTF-8 without a byte order mark, for every program that is written text on stdin. Left unset, .NET takes the
    /// console's code page on Windows and what that does not have is lost; a mark would be read as part of the text.
    /// </summary>
    public static readonly Encoding StdinEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Outcome of a bounded process run. <see cref="Truncated"/> means stdout hit the
    /// requested cap (the tail was drained and discarded so the process could still exit);
    /// <see cref="TimedOut"/> means the process was ended at a deadline.
    /// </summary>
    public readonly record struct BoundedResult(
        string Stdout, string Stderr, int ExitCode, bool Truncated, bool TimedOut);

    /// <summary>Options for <see cref="RunCappedAsync"/>.</summary>
    public sealed record Options
    {
        public string? WorkingDirectory { get; init; }
        public TimeSpan? Timeout { get; init; }
        /// <summary>The process is ended once it has written nothing for this long, however long it may run in all. Not with <see cref="StandardInput"/>.</summary>
        public TimeSpan? QuietTimeout { get; init; }
        /// <summary>
        /// Before it is killed, the process is asked to stop (SIGTERM, its children too) and has <see cref="StopGrace"/> for it: git then removes
        /// its lock files and a worktree it had only begun. Not on Windows: git there cleans nothing up on a console's break event, and a
        /// process with a console of its own is not reached by one.
        /// </summary>
        public bool AskToStop { get; init; }
        /// <summary>Told once when a deadline has passed, before the process is ended.</summary>
        public Action? Ending { get; init; }
        public Encoding? OutputEncoding { get; init; }
        /// <summary>Approximate character cap on captured stdout and stderr (UTF-8 bytes are never fewer than characters, so memory stays bounded).</summary>
        public long? MaxOutputBytes { get; init; }
        public IReadOnlyDictionary<string, string>? Environment { get; init; }
        /// <summary>Variables of this process that the child does not get.</summary>
        public IReadOnlyList<string>? WithoutEnvironment { get; init; }
        /// <summary>Redirect stdin and close it immediately, so a child that reads stdin sees EOF instead of inheriting the daemon's.</summary>
        public bool NullStandardInput { get; init; }
        /// <summary>Text written to stdin as UTF-8, which is then closed. Takes precedence over <see cref="NullStandardInput"/>.</summary>
        public string? StandardInput { get; init; }
        /// <summary>What <see cref="QuietTimeout"/> and <see cref="StopGrace"/> are measured with. <see cref="Timeout"/> is always real time.</summary>
        internal TimeProvider Clock { get; init; } = TimeProvider.System;
        /// <summary>Told each time the process has written something, once that counts for <see cref="QuietTimeout"/>.</summary>
        internal Action? Heard { get; init; }
    }

    /// <summary>
    /// Runs an external process and returns its captured stdout, stderr, and exit code.
    /// Reads stdout and stderr concurrently via Task.WhenAll to avoid deadlocks.
    /// </summary>
    /// <param name="command">The executable to run.</param>
    /// <param name="arguments">Command-line arguments.</param>
    /// <param name="ct">Cancellation token for the caller.</param>
    /// <param name="workingDirectory">Optional working directory for the process.</param>
    /// <param name="timeout">Optional timeout. Process is killed if exceeded.</param>
    /// <param name="outputEncoding">Optional encoding for stdout/stderr (defaults to system default).</param>
    public static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(
        string command,
        string arguments,
        CancellationToken ct,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        Encoding? outputEncoding = null)
    {
        var outcome = await RunCoreAsync(command, arguments, null, ct, new Options
        {
            WorkingDirectory = workingDirectory,
            Timeout = timeout,
            OutputEncoding = outputEncoding,
        }).ConfigureAwait(false);
        return Legacy(outcome, command, timeout);
    }

    /// <summary>Runs a process with already-separated argument tokens.</summary>
    public static async Task<(string Stdout, string Stderr, int ExitCode)> RunAsync(
        string command,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        string? workingDirectory = null,
        TimeSpan? timeout = null,
        Encoding? outputEncoding = null)
    {
        var outcome = await RunCoreAsync(command, null, arguments, ct, new Options
        {
            WorkingDirectory = workingDirectory,
            Timeout = timeout,
            OutputEncoding = outputEncoding,
        }).ConfigureAwait(false);
        return Legacy(outcome, command, timeout);
    }

    /// <summary>
    /// Runs a process with bounded capture, a timeout reported as a flag rather than thrown
    /// (callers keep the partial output), a controlled environment, and optional stdin EOF.
    /// </summary>
    public static Task<BoundedResult> RunCappedAsync(
        string command,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        Options options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return RunCoreAsync(command, null, arguments, ct, options);
    }

    private static (string Stdout, string Stderr, int ExitCode) Legacy(
        BoundedResult outcome, string command, TimeSpan? timeout)
    {
        if (outcome.TimedOut)
            throw new TimeoutException(
                $"Process '{command}' exceeded timeout of {timeout!.Value.TotalSeconds:F0}s");
        return (outcome.Stdout, outcome.Stderr, outcome.ExitCode);
    }

    private static async Task<BoundedResult> RunCoreAsync(
        string command,
        string? argumentsString,
        IReadOnlyList<string>? arguments,
        CancellationToken ct,
        Options options)
    {
        var psi = new ProcessStartInfo
        {
            FileName = LaunchDirectory.Program(command),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = options.NullStandardInput || options.StandardInput is not null,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (arguments is not null)
            foreach (var argument in arguments)
                psi.ArgumentList.Add(argument);
        else if (argumentsString is not null)
            psi.Arguments = argumentsString;

        // Never this process's own: the session server moves with its sessions, and that folder may be gone.
        psi.WorkingDirectory = string.IsNullOrEmpty(options.WorkingDirectory) ? LaunchDirectory.ForChildren() : options.WorkingDirectory;

        if (psi.RedirectStandardInput)
            psi.StandardInputEncoding = StdinEncoding;

        if (options.OutputEncoding is not null)
        {
            psi.StandardOutputEncoding = options.OutputEncoding;
            psi.StandardErrorEncoding = options.OutputEncoding;
        }

        // Windows would use the console's code page, which drops or replaces what it has no character for.
        if (options.StandardInput is not null)
            psi.StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        foreach (var name in options.WithoutEnvironment ?? [])
            psi.Environment.Remove(name);
        if (options.Environment is not null)
            foreach (var (key, value) in options.Environment)
                psi.Environment[key] = value;

        using var process = new Process { StartInfo = psi };
        process.Start();

        if (options.NullStandardInput && options.StandardInput is null)
            process.StandardInput.Close();

        using var linkedCts = options.Timeout.HasValue
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        if (options.Timeout.HasValue)
            linkedCts!.CancelAfter(options.Timeout.Value);
        var effectiveCt = linkedCts?.Token ?? ct;

        // Readers are NOT given the deadline token: on a timeout we still want whatever the
        // process already wrote. They fill a shared capture so partial output exists even if the
        // reader has not observed EOF when the drain deadline passes.
        var stdoutCapture = new CappedCapture(options.MaxOutputBytes);
        var stderrCapture = new CappedCapture(options.MaxOutputBytes);
        var clock = options.Clock;
        var lastOutput = clock.GetTimestamp();
        void Heard()
        {
            Volatile.Write(ref lastOutput, clock.GetTimestamp());
            options.Heard?.Invoke();
        }
        var stdoutTask = StartReader(process.StandardOutput, stdoutCapture, Heard);
        var stderrTask = StartReader(process.StandardError, stderrCapture, Heard);

        var timedOut = false;
        try
        {
            // Written after the readers start, so a child that answers while still reading cannot
            // fill its stdout pipe and stall against this write.
            if (options.StandardInput is { } input)
                await WriteStandardInputAsync(process, input, effectiveCt).ConfigureAwait(false);
            var exit = process.WaitForExitAsync(effectiveCt);
            if (options.QuietTimeout is { } quiet)
                timedOut = !await ExitsBeforeQuietAsync(exit, quiet, clock, () => clock.GetElapsedTime(Volatile.Read(ref lastOutput))).ConfigureAwait(false);
            else
                await exit.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && options.Timeout.HasValue)
        {
            timedOut = true;
        }
        catch (OperationCanceledException)
        {
            await EndAsync(process, options.AskToStop, clock).ConfigureAwait(false);
            await DrainAsync(stdoutTask, stderrTask, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (timedOut)
        {
            options.Ending?.Invoke();
            await EndAsync(process, options.AskToStop, clock).ConfigureAwait(false);
        }

        // A killed tree does not guarantee EOF. A descendant that escaped the kill — or an
        // orphan that inherited the pipe and outlived its parent — keeps the write end open, so
        // awaiting the readers unconditionally would hang the caller past its own deadline.
        await DrainAsync(stdoutTask, stderrTask, ct).ConfigureAwait(false);

        return new BoundedResult(
            stdoutCapture.Text, stderrCapture.Text, timedOut ? -1 : process.ExitCode,
            stdoutCapture.Truncated, timedOut);
    }

    /// <summary>False once the process has written nothing for <paramref name="quiet"/>. Ends with <paramref name="exit"/>, a cancelled one too.</summary>
    private static async Task<bool> ExitsBeforeQuietAsync(Task exit, TimeSpan quiet, TimeProvider clock, Func<TimeSpan> sinceOutput)
    {
        while (quiet - sinceOutput() is var left && left > TimeSpan.Zero)
            if (await Task.WhenAny(exit, Task.Delay(left, clock)).ConfigureAwait(false) == exit)
            {
                await exit.ConfigureAwait(false);
                return true;
            }
        return exit.IsCompletedSuccessfully;
    }

    /// <summary>How long a process that was asked to stop has before it is killed.</summary>
    internal static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);

    /// <summary>Ends a process and its children. Best effort: whoever calls goes on with what it has.</summary>
    private static async Task EndAsync(Process process, bool ask, TimeProvider clock)
    {
        if (ask && !OperatingSystem.IsWindows())
        {
            // Read before the first one goes: its children are nobody's then, and killing the tree would miss them.
            var children = ChildrenOf(process.Id);
            // Ended meanwhile, its number may be another program's, and so may what was read.
            if (process.HasExited) children = [];
            else UnixSignal.Send(process.Id, UnixSignal.SIGTERM);
            foreach (var child in children.Where(IsThere)) UnixSignal.Send(child.Pid, UnixSignal.SIGTERM);
            for (var began = clock.GetTimestamp(); clock.GetElapsedTime(began) < StopGrace && (!process.HasExited || children.Any(IsThere));)
                await Task.Delay(TimeSpan.FromMilliseconds(50), clock).ConfigureAwait(false);
            foreach (var child in children.Where(IsThere)) UnixSignal.Send(child.Pid, UnixSignal.SIGKILL);
        }
        try { process.Kill(entireProcessTree: true); }
        catch { /* it has ended, or may not be killed */ }
    }

    /// <summary>A process below another. A number is given out again, so when it began says which one it is.</summary>
    private readonly record struct Child(int Pid, int Parent, ulong Began);

    private static bool IsThere(Child child) => Read(child.Pid) is { } now && now.Began == child.Began;

    /// <summary>All processes below one. Only Linux says so; elsewhere none, and they end when the pipes to their parent close.</summary>
    private static List<Child> ChildrenOf(int pid)
    {
        if (!OperatingSystem.IsLinux()) return [];
        var all = Directory.EnumerateDirectories("/proc").Select(d => int.TryParse(Path.GetFileName(d), out var p) ? Read(p) : null).OfType<Child>().ToLookup(c => c.Parent);
        List<Child> found = [.. all[pid]];
        for (var i = 0; i < found.Count; i++) found.AddRange(all[found[i].Pid]);
        return found;
    }

    /// <summary>Null when there is no such process, or only its exit code is left.</summary>
    private static Child? Read(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            // Its name comes second, in brackets, and may hold blanks and brackets itself. After it: state, parent, … and when it began, as the 20th.
            var rest = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            return rest[0] is "Z" or "X" ? null : new Child(pid, int.Parse(rest[1], System.Globalization.CultureInfo.InvariantCulture), ulong.Parse(rest[19], System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task WriteStandardInputAsync(Process process, string input, CancellationToken ct)
    {
        try
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), ct).ConfigureAwait(false);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The child exited without reading all of it (a broken pipe). Its exit code and
            // stderr say why; that is the result, not this write.
        }
    }

    /// <summary>
    /// Waits for the readers only up to <see cref="ReaderGrace"/>. The wait is additionally ended
    /// by caller cancellation; whatever the captures hold at that point is the result.
    /// </summary>
    private static async Task DrainAsync(Task stdoutTask, Task stderrTask, CancellationToken ct)
    {
        var readers = Task.WhenAll(stdoutTask, stderrTask);
        var completed = await Task.WhenAny(readers, Task.Delay(ReaderGrace, ct)).ConfigureAwait(false);
        if (completed == readers)
            await readers.ConfigureAwait(false);
    }

    /// <summary>
    /// How long past the process deadline to wait for the output readers to observe EOF before
    /// returning whatever they captured. A descendant that outlived the kill can hold the pipe
    /// open indefinitely, so this wait must be finite.
    /// </summary>
    internal static readonly TimeSpan ReaderGrace = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Starts the blocking read loop on a dedicated thread. The read must not depend on a
    /// ThreadPool continuation: the pool is shared with every other in-flight operation, and a
    /// continuation delayed past <see cref="ReaderGrace"/> returns an empty capture for a process
    /// that had already written all of its output — a git read that answered ExitCode 0 with no
    /// stdout, so its caller parsed an empty commit list from a valid repository.
    /// </summary>
    private static Task StartReader(StreamReader reader, CappedCapture capture, Action heard)
        => Task.Factory.StartNew(
            () => Read(reader, capture, heard),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);

    /// <summary>
    /// Reads to end, feeding <paramref name="capture"/>. Once the cap is reached the remainder is
    /// still read and discarded, never accumulated: the pipe must keep draining or a process
    /// producing more output than the buffer would block forever. A stream torn down when the
    /// process is killed ends the read with an exception, which is the normal stop path.
    /// </summary>
    private static void Read(StreamReader reader, CappedCapture capture, Action heard)
    {
        var buffer = new char[16 * 1024];
        try
        {
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                heard();
                capture.Append(buffer, read);
            }
        }
        catch (Exception)
        {
            // The process was killed and its stream disposed under us; whatever was captured stands.
        }
    }

    /// <summary>
    /// Bounded character accumulator shared with a reader task, so partial output is readable
    /// even when the reader has not reached EOF.
    /// </summary>
    private sealed class CappedCapture
    {
        // Grows with what the process writes: most write little, and the cap is not a size to reserve.
        private readonly StringBuilder _builder = new(256);
        private readonly long? _cap;
        private readonly object _gate = new();
        private bool _truncated;

        public CappedCapture(long? cap) => _cap = cap;

        public void Append(char[] buffer, int count)
        {
            lock (_gate)
            {
                if (_cap is not { } cap)
                {
                    _builder.Append(buffer, 0, count);
                    return;
                }

                if (_builder.Length >= cap)
                {
                    _truncated = true;
                    return;
                }

                var take = (int)Math.Min(count, cap - _builder.Length);
                _builder.Append(buffer, 0, take);
                if (take < count)
                    _truncated = true;
            }
        }

        public string Text
        {
            get { lock (_gate) return _builder.ToString(); }
        }

        public bool Truncated
        {
            get { lock (_gate) return _truncated; }
        }
    }
}

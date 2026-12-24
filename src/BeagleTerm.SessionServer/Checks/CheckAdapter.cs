using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Checks;

/// <summary>
/// Runs a config recognizer's <c>exec</c> adapter (docs/features/project-config.md, "The exec adapter"): a
/// program that reads a finished check's captured output on stdin and writes ONE check record on stdout —
/// the same record <c>check.report</c> takes, validated by the same code (<see cref="CheckRpcHandler.ValidateReport"/>,
/// <see cref="CheckRpcHandler.ReadFindings"/>), so a tool needs one adapter for both.
///
/// <para>
/// Security. The caller runs an adapter only from TRUSTED config (a project config the user trusted at its
/// hash, or the user's own); this class does not decide that. It runs as the daemon's user on this host, from
/// an argv array — never through a shell — with the run's cwd, bounded in time (<see cref="DefaultTimeout"/>, then
/// the process tree is killed) and in what it may write (<see cref="MaxStdoutBytes"/>, <see cref="MaxStderrBytes"/>).
/// What it is given is bounded too (<see cref="MaxInputBytes"/>: the TAIL of the output, where a summary is).
/// A program given as a path with a separator is taken against the config's base directory (the repository
/// root, or the user's config directory); a bare name is looked up on the daemon's PATH.
/// </para>
/// </summary>
internal static class CheckAdapter
{
    internal static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
    internal const int MaxStdoutBytes = CheckLimits.MaxReportParamsBytes;
    internal const int MaxStderrBytes = 16 * 1024;
    internal const int MaxInputBytes = 4 * 1024 * 1024;

    /// <summary>What an adapter said: its findings and state, or why there are none (<see cref="Error"/>).</summary>
    internal sealed record Result(
        string? State,
        (CheckCounts Counts, List<CheckDiagnostic> Diagnostics, List<CheckFailedTest> FailedTests, bool Truncated)? Findings,
        string? Error);

    /// <summary>The program an argv names: a path with a separator is taken against <paramref name="baseDirectory"/>.</summary>
    internal static string ResolveProgram(string program, string baseDirectory)
    {
        if (Path.IsPathRooted(program) || program.IndexOfAny(['/', '\\']) < 0) return program;
        return Path.GetFullPath(Path.Combine(baseDirectory, program));
    }

    public static async Task<Result> RunAsync(IReadOnlyList<string> argv, string baseDirectory, string? cwd, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<string, string> environment, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var limit = timeout ?? DefaultTimeout;
        if (argv.Count == 0) return new(null, null, "the adapter has no program");
        var program = ResolveProgram(argv[0], baseDirectory);
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program(program))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = cwd is not null && Directory.Exists(cwd) ? cwd : baseDirectory,
        };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);
        foreach (var (k, v) in environment) psi.Environment[k] = v;

        Process process;
        try { process = Process.Start(psi) ?? throw new Win32Exception(); }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            return new(null, null, $"could not start {Shown(argv[0])} ({ex.GetType().Name}: is it installed and on PATH?)");
        }

        using (process)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var stdout = ReadBoundedAsync(process.StandardOutput.BaseStream, MaxStdoutBytes, () => Kill(process));
            var stderr = ReadBoundedAsync(process.StandardError.BaseStream, MaxStderrBytes, onOverflow: null);
            var feed = FeedAsync(process.StandardInput.BaseStream, input);
            cts.CancelAfter(limit);
            var timedOut = false;
            try { await process.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                Kill(process);
            }
            // The pipes close when the tree is gone; bounded anyway, a grandchild may hold them.
            var drained = Task.WhenAll(stdout, stderr, feed);
            await Task.WhenAny(drained, Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None)).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return new(null, null, "cancelled");
            if (timedOut) return new(null, null, $"timed out after {limit.TotalSeconds:0.#}s and was stopped");

            var (outBytes, outOverflow) = stdout.IsCompletedSuccessfully ? stdout.Result : ([], false);
            var (errBytes, _) = stderr.IsCompletedSuccessfully ? stderr.Result : ([], false);
            if (outOverflow) return new(null, null, $"wrote more than {MaxStdoutBytes} bytes and was stopped");
            int exit;
            try { exit = process.ExitCode; }
            catch (InvalidOperationException) { exit = -1; }
            if (exit != 0) return new(null, null, $"exited with code {exit}" + FirstLine(errBytes));
            return Interpret(outBytes);
        }
    }

    /// <summary>An adapter's stdout as a check record: one JSON object, validated exactly as <c>check.report</c>'s params.</summary>
    internal static Result Interpret(byte[] stdout)
    {
        var text = Encoding.UTF8.GetString(stdout).Trim();
        if (text.Length == 0) return new(null, null, "wrote nothing on stdout");
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException ex) { return new(null, null, "did not write one JSON object: " + Clip(ex.Message)); }
        using (doc)
        {
            var root = doc.RootElement;
            if (CheckRpcHandler.ValidateReport(root) is { } bad) return new(null, null, $"wrote a record that was refused: {bad.Message}");
            var state = root.TryGetProperty("state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (state is not null && !CheckStates.IsValid(state))
                return new(null, null, "wrote a record that was refused: state must be running, passed, failed or cancelled");
            return new(state, CheckRpcHandler.ReadFindings(root), null);
        }
    }

    private static async Task FeedAsync(Stream stdin, ReadOnlyMemory<byte> input)
    {
        try
        {
            await stdin.WriteAsync(input).ConfigureAwait(false);
            await stdin.FlushAsync().ConfigureAwait(false);
        }
        // An adapter that exits without reading all of it is allowed to.
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally
        {
            try { stdin.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        }
    }

    /// <summary>Reads up to <paramref name="max"/> bytes; past it, <paramref name="onOverflow"/> (else the rest is drained and dropped).</summary>
    private static async Task<(byte[] Bytes, bool Overflow)> ReadBoundedAsync(Stream stream, int max, Action? onOverflow)
    {
        var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        var overflow = false;
        try
        {
            int n;
            while ((n = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                if (overflow) continue;
                var room = max - (int)ms.Length;
                if (n > room)
                {
                    ms.Write(buffer, 0, Math.Max(0, room));
                    overflow = true;
                    if (onOverflow is not null) { onOverflow(); break; }
                    continue;
                }
                ms.Write(buffer, 0, n);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        return (ms.ToArray(), overflow);
    }

    private static void Kill(Process p)
    {
        try { p.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException) { }
    }

    private static string FirstLine(byte[] stderr)
    {
        var line = Encoding.UTF8.GetString(stderr).Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        return line is null ? "" : ": " + Clip(line);
    }

    private static string Shown(string s) => Clip(new string(s.Where(c => !char.IsControl(c)).ToArray()));

    private static string Clip(string s) => s.Length <= 200 ? s : s[..199] + "…";
}

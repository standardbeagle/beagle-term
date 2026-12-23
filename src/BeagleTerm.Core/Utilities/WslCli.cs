using System.Diagnostics;
using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// One place that knows how to run <c>wsl.exe</c> and decode what it writes.
///
/// <para>
/// <b>wsl.exe writes its own output as UTF-16LE</b> — the distro list, and its own error messages.
/// Output produced by a command running INSIDE a distro is passed through as raw bytes and is
/// therefore whatever that program emitted, in practice UTF-8. One process can produce both, so
/// the encoding is a property of the message, not of the stream, and cannot be declared up front
/// with <c>StandardOutputEncoding</c>.
/// </para>
/// <para>
/// <b>Why not strip NULs.</b> Reading UTF-16LE as UTF-8 appears to "work" for ASCII: <c>U</c>
/// becomes <c>U\0</c>, and dropping the NUL looks like a fix. It is not. Only ASCII survives that
/// round trip. <c>é</c> (U+00E9) is <c>E9 00</c> in UTF-16LE, and to a UTF-8 decoder <c>0xE9</c>
/// starts a three-byte sequence that <c>0x00</c> cannot continue — the sequence is invalid and the
/// character is replaced with U+FFFD before any NUL is there to strip. The same is true of every
/// CJK, Cyrillic, accented and emoji character, and <c>wsl --import</c> accepts all of them as
/// distribution names. The data is destroyed at decode time; no post-processing can recover it.
/// </para>
/// <para>
/// So the bytes are read raw and the encoding is detected. Three call sites used to parse this
/// output independently and disagreed about it, which is how a poisoned distro name reached
/// <c>wsl -d</c> and came back "There is no distribution with the supplied name" — about a distro
/// the user could see listed.
/// </para>
/// </summary>
public static class WslCli
{
    /// <summary>
    /// Test-only: names the program every WSL call runs instead of <c>wsl.exe</c>. A value of the form
    /// <c>@&lt;file&gt;</c> is read on every call, so a test can switch WSL off and back on under a running backend
    /// by writing and deleting that file (the E2E backend sets <c>@…</c>; the file is absent by default). Never set
    /// for a real user: it exists so a hung, failing or missing WSL can be reproduced on a machine whose real WSL
    /// must not be broken.
    /// </summary>
    public const string TestExecutableEnvVar = "BEAGLE_TEST_WSL_EXE";

    /// <summary>
    /// The one name every <c>wsl.exe</c> invocation in the app starts. <see cref="TestExecutableEnvVar"/> aside, this is
    /// <c>wsl.exe</c>, resolved by Windows from System32 — a fake on PATH could never override it, which is why the
    /// test switch exists at all.
    /// </summary>
    public static string Executable
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable(TestExecutableEnvVar);
            if (string.IsNullOrWhiteSpace(configured)) return "wsl.exe";
            if (!configured.StartsWith('@')) return configured.Trim();
            try
            {
                var file = configured[1..].Trim();
                if (!File.Exists(file)) return "wsl.exe";
                var named = File.ReadAllText(file).Trim();
                return named.Length > 0 ? named : "wsl.exe";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return "wsl.exe";
            }
        }
    }

    /// <summary>Strict UTF-8: invalid sequences throw instead of silently becoming U+FFFD.</summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false,
                                                          throwOnInvalidBytes: true);

    /// <summary>
    /// Decodes raw <c>wsl.exe</c> output, detecting UTF-16LE vs UTF-8 rather than assuming.
    ///
    /// <para>
    /// The rules, in order:
    /// </para>
    /// <list type="number">
    /// <item>A UTF-16LE byte-order mark settles it outright.</item>
    /// <item>Otherwise try STRICT UTF-8. UTF-16LE text containing any non-ASCII character is not
    /// valid UTF-8, so the failure itself is the signal.</item>
    /// <item>If strict UTF-8 succeeds but the result contains a NUL, it was UTF-16LE ASCII: real
    /// program output does not contain NUL characters, whereas UTF-16LE ASCII is full of them.</item>
    /// </list>
    /// </summary>
    public static string DecodeOutput(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return string.Empty;

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes[2..]);

        try
        {
            var utf8 = StrictUtf8.GetString(bytes);
            return utf8.Contains('\0') ? Encoding.Unicode.GetString(bytes) : utf8;
        }
        catch (DecoderFallbackException)
        {
            // Not valid UTF-8 — UTF-16LE is the only other thing wsl.exe emits.
            return Encoding.Unicode.GetString(bytes);
        }
    }

    /// <summary>
    /// Parses <c>wsl --list --quiet</c> output into distribution names. Names are returned exactly
    /// as WSL reports them, including spaces and non-ASCII characters, because that is the string
    /// <c>wsl -d</c> must be given back.
    /// </summary>
    public static List<string> ParseDistroList(ReadOnlySpan<byte> rawOutput)
        => SplitNames(DecodeOutput(rawOutput));

    /// <summary>Splits already-decoded list output. Blank lines dropped, each name trimmed.</summary>
    public static List<string> SplitNames(string decoded)
        => decoded
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();

    /// <summary>What one run of a command produced, both streams decoded through <see cref="DecodeOutput"/>.</summary>
    public sealed record Captured(int ExitCode, string Stdout, string Stderr);

    /// <summary>
    /// Runs <c>wsl.exe</c> and captures both streams, decoded. The one runner every caller of
    /// <c>wsl.exe</c> output goes through: the doctor's copy read stderr and stdout as UTF-8 (so a
    /// wsl.exe error reached the user as "T h e r e   i s   n o ..."), and <see cref="RunAsync"/>
    /// never read stderr at all and did not kill on its timeout.
    /// </summary>
    /// <exception cref="OperationCanceledException">
    /// The timeout elapsed or <paramref name="ct"/> was cancelled. The process TREE has been killed
    /// first either way: an abandoned <c>wsl.exe</c> keeps a WSL instance up.
    /// </exception>
    /// <exception cref="System.ComponentModel.Win32Exception">wsl.exe is not installed.</exception>
    public static Task<Captured> RunCapturedAsync(IEnumerable<string> arguments, TimeSpan timeout,
        CancellationToken ct = default)
        => RunCapturedAsync(Executable, arguments, timeout, ct);

    /// <summary>
    /// <see cref="RunCapturedAsync(IEnumerable{string}, TimeSpan, CancellationToken)"/> for any
    /// executable; the seam the tests run with <c>sh</c>, since wsl.exe exists only on Windows.
    /// </summary>
    internal static async Task<Captured> RunCapturedAsync(string fileName, IEnumerable<string> arguments,
        TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = LaunchDirectory.ForChildren(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start {fileName}");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);

        // Raw bytes, both streams at once: the encoding is not known until it is inspected, and a
        // stream nobody reads fills its pipe and stops the process (and so the other stream) dead.
        using var stdout = new MemoryStream();
        using var stderr = new MemoryStream();
        try
        {
            // WaitAsync, not only the token on the reads: on Windows a redirected stream is a SYNCHRONOUS pipe
            // handle, and whether an in-flight read observes cancellation is up to the runtime. A hung wsl.exe
            // writes nothing and never exits, so a read that ignored the token held this await — and with it the
            // kill below — for good. The deadline now ends the wait whatever the reads do.
            await Task.WhenAll(
                process.StandardOutput.BaseStream.CopyToAsync(stdout, deadline.Token),
                process.StandardError.BaseStream.CopyToAsync(stderr, deadline.Token))
                .WaitAsync(deadline.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            throw;
        }

        return new Captured(process.ExitCode, DecodeOutput(stdout.ToArray()), DecodeOutput(stderr.ToArray()));
    }

    /// <summary>
    /// Kills a WSL child and everything it started. Never throws: a process that exited in the meantime, or that
    /// Windows will not let go of, is past helping, and the caller has already stopped waiting for it.
    /// </summary>
    public static void KillTree(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* exited in the meantime */ }
        catch (System.ComponentModel.Win32Exception) { /* not ours to kill any more */ }
        catch (NotSupportedException) { /* a remote process: never ours */ }
    }

    /// <summary>
    /// Runs <c>wsl.exe</c> with the given arguments and returns its correctly decoded stdout.
    /// Returns null when wsl.exe is unavailable, exits non-zero, or outlives the timeout (killed).
    /// </summary>
    public static async Task<string?> RunAsync(string[] arguments, int timeoutMs = 10_000,
        CancellationToken ct = default)
        => await RunStdoutOrNullAsync(Executable, arguments, timeoutMs, ct).ConfigureAwait(false);

    internal static async Task<string?> RunStdoutOrNullAsync(string fileName, string[] arguments, int timeoutMs,
        CancellationToken ct)
    {
        try
        {
            var run = await RunCapturedAsync(fileName, arguments, TimeSpan.FromMilliseconds(timeoutMs), ct)
                .ConfigureAwait(false);
            return run.ExitCode == 0 ? run.Stdout : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // wsl.exe not installed / not Windows
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The installed distribution names, or an empty list when WSL is unavailable. Answered by
    /// <see cref="WslHealth"/>, whose probe IS this listing: one bounded, shared, briefly cached run, so a picker,
    /// the doctor and a connect asking at once start one <c>wsl.exe</c>, and a hung WSL costs them its probe
    /// budget rather than each its own.
    /// </summary>
    public static async Task<List<string>> ListDistrosAsync(CancellationToken ct = default)
        => [.. (await WslHealth.GetAsync(ct: ct).ConfigureAwait(false)).Distros];

    /// <summary>
    /// The distributions running now, or an empty list when none is (wsl.exe then exits non-zero) or WSL is
    /// unavailable. Starts nothing: asking a stopped distro anything else boots it. A WSL that
    /// <see cref="WslHealth"/> already knows is unusable is not asked again.
    /// </summary>
    public static async Task<List<string>> ListRunningDistrosAsync(CancellationToken ct = default)
    {
        if (!(await WslHealth.GetAsync(ct: ct).ConfigureAwait(false)).IsUsable) return [];
        var output = await RunAsync(["--list", "--running", "--quiet"],
            timeoutMs: (int)WslHealth.ProbeTimeout.TotalMilliseconds, ct: ct).ConfigureAwait(false);
        return output is null ? [] : SplitNames(output);
    }

    /// <summary>
    /// The name of the default distribution, or null when it cannot be told. Starts nothing. The mark is the only
    /// part of <c>--list --verbose</c> read: its state column is in the user's language.
    /// </summary>
    public static async Task<string?> GetDefaultDistroAsync(CancellationToken ct = default)
    {
        var health = await WslHealth.GetAsync(ct: ct).ConfigureAwait(false);
        if (!health.IsUsable) return null;
        var output = await RunAsync(["--list", "--verbose"],
            timeoutMs: (int)WslHealth.ProbeTimeout.TotalMilliseconds, ct: ct).ConfigureAwait(false);
        return output is null ? null : ParseDefaultDistro(output, health.Distros);
    }

    /// <summary>The installed name on the line <c>wsl --list --verbose</c> marks with <c>*</c>. Names may hold spaces.</summary>
    internal static string? ParseDefaultDistro(string verboseList, IEnumerable<string> installed)
    {
        var marked = SplitNames(verboseList).FirstOrDefault(line => line.StartsWith('*'))?[1..].TrimStart();
        return marked is null ? null : installed
            .Where(name => marked.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                           && (marked.Length == name.Length || char.IsWhiteSpace(marked[name.Length])))
            .MaxBy(name => name.Length);
    }
}

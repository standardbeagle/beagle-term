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

    /// <summary>
    /// Runs <c>wsl.exe</c> with the given arguments and returns its correctly decoded stdout.
    /// Returns null when wsl.exe is unavailable or exits non-zero.
    /// </summary>
    public static async Task<string?> RunAsync(string[] arguments, int timeoutMs = 10_000,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "wsl.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        try
        {
            using var process = Process.Start(psi);
            if (process is null) return null;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);

            // Raw bytes: the whole point is that the encoding is not known until it is inspected.
            using var buffer = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(buffer, timeout.Token)
                .ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            return process.ExitCode == 0 ? DecodeOutput(buffer.ToArray()) : null;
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
    /// The installed distribution names, or an empty list when WSL is unavailable.
    /// <c>--quiet</c> omits the header and the <c>*</c> default marker, so every line is a name.
    /// </summary>
    public static async Task<List<string>> ListDistrosAsync(CancellationToken ct = default)
    {
        var output = await RunAsync(["--list", "--quiet"], ct: ct).ConfigureAwait(false);
        return output is null ? [] : SplitNames(output);
    }
}

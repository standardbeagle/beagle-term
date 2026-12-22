using System.Security.Cryptography;
using System.Text;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Decides how a file's bytes become editor text and how the text becomes bytes again, so a save
/// reproduces the representation the file was read in: the same encoding, the same byte-order
/// mark, the same line endings.
///
/// <para>
/// <c>file.read</c> used to decode every file as UTF-8 and <c>file.write</c> to encode every save
/// as UTF-8. A UTF-16LE script with a BOM came back as two replacement characters and a NUL after
/// every source character, the editor offered it as an ordinary buffer, and saving wrote that
/// garbage over the file. A file that does not decode cleanly as one of the
/// <see cref="FileTextEncodings"/> is now reported with an <see cref="Decoded.UnsupportedReason"/>
/// and the editor opens it read-only.
/// </para>
/// <para>
/// Line endings: the editor (CodeMirror) splits on any line break and joins with <c>\n</c>, so the
/// buffer it sends back is LF whatever the file was. The newline convention is therefore detected
/// here and reapplied on write. A file with BOTH conventions cannot round-trip byte-for-byte through
/// a line-based editor; it is reported <see cref="Decoded.MixedNewlines"/> with the majority
/// convention, which is what a save normalizes to — the editor says so.
/// </para>
/// </summary>
internal static class FileTextCodec
{
    internal sealed record Decoded(
        string Text, string Encoding, string Newline, bool MixedNewlines, string? UnsupportedReason)
    {
        public bool Editable => UnsupportedReason is null;
    }

    internal const string BinaryReason =
        "This file looks binary (it contains NUL bytes), so it is shown read-only and cannot be saved from the editor";
    internal const string InvalidUtf8Reason =
        "This file is not valid UTF-8 and has no byte-order mark naming another encoding, so it is shown read-only to avoid corrupting it";
    internal const string Utf32Reason =
        "UTF-32 files are not supported by the editor, so this file is shown read-only";
    internal const string InvalidUtf16Reason =
        "This file has a UTF-16 byte-order mark but does not decode as UTF-16, so it is shown read-only";

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Le = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UnicodeEncoding StrictUtf16Be = new(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LenientUtf8 = new(false, false);
    private static readonly UnicodeEncoding LenientUtf16Le = new(false, false, false);
    private static readonly UnicodeEncoding LenientUtf16Be = new(true, false, false);

    /// <summary>The convention a file with no line breaks at all (or a new file) is saved with.</summary>
    internal static string HostDefaultNewline => OperatingSystem.IsWindows() ? FileNewlines.Crlf : FileNewlines.Lf;

    /// <summary>
    /// Decodes a COMPLETE file. A prefix (a truncated preview) goes through
    /// <see cref="DecodePrefix"/> instead: a cut can land mid-character, which proves nothing about
    /// the file.
    /// </summary>
    public static Decoded Decode(ReadOnlySpan<byte> bytes)
    {
        // UTF-32 first: its LE mark begins with UTF-16LE's.
        if (bytes.StartsWith((byte[])[0xFF, 0xFE, 0x00, 0x00]) || bytes.StartsWith((byte[])[0x00, 0x00, 0xFE, 0xFF]))
            return Unsupported(bytes, Utf32Reason);

        if (bytes.StartsWith((byte[])[0xEF, 0xBB, 0xBF]))
            return Strict(bytes[3..], StrictUtf8, FileTextEncodings.Utf8Bom, InvalidUtf8Reason, bytes);

        if (bytes.StartsWith((byte[])[0xFF, 0xFE]))
            return bytes.Length % 2 != 0
                ? Unsupported(bytes, InvalidUtf16Reason)
                : Strict(bytes[2..], StrictUtf16Le, FileTextEncodings.Utf16Le, InvalidUtf16Reason, bytes);

        if (bytes.StartsWith((byte[])[0xFE, 0xFF]))
            return bytes.Length % 2 != 0
                ? Unsupported(bytes, InvalidUtf16Reason)
                : Strict(bytes[2..], StrictUtf16Be, FileTextEncodings.Utf16Be, InvalidUtf16Reason, bytes);

        // No mark. A NUL byte does not occur in UTF-8 text; it is what binaries and BOM-less UTF-16
        // are full of, and either would be destroyed by a UTF-8 save.
        if (bytes.IndexOf((byte)0) >= 0)
            return Unsupported(bytes, BinaryReason);

        return Strict(bytes, StrictUtf8, FileTextEncodings.Utf8, InvalidUtf8Reason, bytes);
    }

    /// <summary>
    /// Decodes a prefix for display only (a viewer preview): honours a byte-order mark, replaces
    /// what does not decode, never claims the result is editable.
    /// </summary>
    public static string DecodePrefix(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((byte[])[0xEF, 0xBB, 0xBF])) return LenientUtf8.GetString(bytes[3..]);
        if (bytes.StartsWith((byte[])[0xFF, 0xFE]) && !bytes.StartsWith((byte[])[0xFF, 0xFE, 0x00, 0x00]))
            return LenientUtf16Le.GetString(bytes[2..(2 + ((bytes.Length - 2) & ~1))]);
        if (bytes.StartsWith((byte[])[0xFE, 0xFF]))
            return LenientUtf16Be.GetString(bytes[2..(2 + ((bytes.Length - 2) & ~1))]);
        return LenientUtf8.GetString(bytes);
    }

    /// <summary>
    /// Why a PREFIX is not text, or null: the one judgement a cut cannot spoil — a NUL byte with no UTF-16/32 mark,
    /// which <see cref="Decode"/> calls binary for a whole file. Anything else about a prefix proves nothing.
    /// </summary>
    public static string? PrefixUnsupportedReason(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith((byte[])[0xFF, 0xFE]) || bytes.StartsWith((byte[])[0xFE, 0xFF])
            || bytes.StartsWith((byte[])[0x00, 0x00, 0xFE, 0xFF]))
            return null;
        return bytes.IndexOf((byte)0) >= 0 ? BinaryReason : null;
    }

    private static Decoded Strict(ReadOnlySpan<byte> body, Encoding strict, string name, string reason,
        ReadOnlySpan<byte> whole)
    {
        string text;
        try { text = strict.GetString(body); }
        catch (DecoderFallbackException) { return Unsupported(whole, reason); }

        // A BOM'd UTF-16 file that decodes to NULs is still not text anyone is editing.
        if (text.Contains('\0')) return Unsupported(whole, BinaryReason);

        var (newline, mixed) = DetectNewline(text);
        return new Decoded(text, name, newline, mixed, null);
    }

    private static Decoded Unsupported(ReadOnlySpan<byte> bytes, string reason)
        // The lenient text is still returned: the same RPC serves the viewer, which shows it as it
        // always did. The editor does not offer it as a buffer.
        => new(DecodePrefix(bytes), FileTextEncodings.Utf8, HostDefaultNewline, false, reason);

    /// <summary>
    /// The file's line-ending convention. Lone <c>\r</c> (classic Mac) counts with neither: an
    /// editor joins it as a line break, and a save writes the chosen convention in its place.
    /// </summary>
    internal static (string Newline, bool Mixed) DetectNewline(string text)
    {
        int crlf = 0, lf = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n')
            {
                if (i > 0 && text[i - 1] == '\r') crlf++;
                else lf++;
            }
        }
        if (crlf == 0 && lf == 0) return (HostDefaultNewline, false);
        if (crlf == 0) return (FileNewlines.Lf, false);
        if (lf == 0) return (FileNewlines.Crlf, false);
        return (crlf >= lf ? FileNewlines.Crlf : FileNewlines.Lf, true);
    }

    /// <summary>
    /// Encodes editor text for a save. <paramref name="newline"/> null leaves the text's line
    /// breaks as given (a caller that does not ask for a convention gets exactly its bytes).
    /// </summary>
    public static byte[] Encode(string text, string encoding, string? newline)
    {
        if (newline is not null)
            text = NormalizeNewlines(text, newline == FileNewlines.Crlf ? "\r\n" : "\n");

        return encoding switch
        {
            FileTextEncodings.Utf8 => LenientUtf8.GetBytes(text),
            FileTextEncodings.Utf8Bom => [0xEF, 0xBB, 0xBF, .. LenientUtf8.GetBytes(text)],
            FileTextEncodings.Utf16Le => [0xFF, 0xFE, .. LenientUtf16Le.GetBytes(text)],
            FileTextEncodings.Utf16Be => [0xFE, 0xFF, .. LenientUtf16Be.GetBytes(text)],
            _ => throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "unsupported text encoding"),
        };
    }

    private static string NormalizeNewlines(string text, string newline)
    {
        var sb = new StringBuilder(text.Length + 16);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                sb.Append(newline);
            }
            else if (c == '\n') sb.Append(newline);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>The version token of exactly these bytes.</summary>
    public static string VersionOf(ReadOnlySpan<byte> bytes)
        => "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// The version of what is at <paramref name="path"/> now: <see cref="FileVersions.Absent"/> when
    /// nothing is, the content hash otherwise. Streams the hash, so checking a large file does not
    /// materialize it. A file past <paramref name="maxBytes"/> gets a token no read ever issued, so
    /// it can only compare unequal.
    /// </summary>
    public static async Task<string> CurrentVersionAsync(string path, long maxBytes, CancellationToken ct)
    {
        if (!File.Exists(path)) return FileVersions.Absent;
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            if (stream.Length > maxBytes) return $"oversize:{stream.Length}";
            var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
            return "sha256:" + Convert.ToHexStringLower(hash);
        }
        catch (FileNotFoundException) { return FileVersions.Absent; }
        catch (DirectoryNotFoundException) { return FileVersions.Absent; }
    }
}

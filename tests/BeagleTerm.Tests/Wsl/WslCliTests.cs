using System.Text;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Wsl;

/// <summary>
/// wsl.exe writes its own output (the distro list, its own errors) as UTF-16LE, while output from
/// a command running inside a distro is UTF-8. The encoding is a property of the message, so it is
/// detected from the bytes rather than assumed.
///
/// <para>
/// The approach these replaced — decode as UTF-8, then strip NULs — passes for ASCII and destroys
/// everything else. <c>é</c> is <c>E9 00</c> in UTF-16LE, and to a UTF-8 decoder <c>0xE9</c> opens
/// a three-byte sequence that <c>0x00</c> cannot continue: the character becomes U+FFFD at decode
/// time, before any NUL exists to strip. <c>wsl --import</c> accepts such names, and the name is
/// exactly the string that has to be handed back to <c>wsl -d</c>.
/// </para>
/// </summary>
public class WslCliTests
{
    private static byte[] Utf16(string text) => Encoding.Unicode.GetBytes(text);
    private static byte[] Utf16Bom(string text) => [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>The names in a raw <c>wsl --list --quiet</c> answer, read as the app reads it.</summary>
    private static List<string> DistroList(byte[] raw) => WslCli.SplitNames(WslCli.DecodeOutput(raw));

    [Fact]
    public void ParsesTheUtf16ListWslActuallyWrites()
    {
        Assert.Equal(["Ubuntu-24.04", "docker-desktop"],
            DistroList(Utf16("Ubuntu-24.04\r\ndocker-desktop\r\n")));
    }

    [Theory]
    // The names WSL hands out, plus the ones --import allows. Every non-ASCII case here is one
    // that decode-as-UTF-8 turns into U+FFFD, unrecoverably.
    [InlineData("Ubuntu")]
    [InlineData("Ubuntu-22.04")]
    [InlineData("kali-linux")]
    [InlineData("openSUSE-Leap-15.6")]
    [InlineData("SUSE-Linux-Enterprise-15-SP5")]
    [InlineData("docker-desktop-data")]
    [InlineData("My Dev Box")]
    [InlineData("Ubuntu-24.04 (work)")]
    [InlineData("Ubuntu-Développement")]   // Latin-1 supplement
    [InlineData("Ubuntu-Ärger")]
    [InlineData("開発環境")]                 // CJK
    [InlineData("Среда")]                   // Cyrillic
    [InlineData("dev-🚀")]                  // outside the BMP: a surrogate pair
    public void PreservesEveryCodePointVerbatim(string distro)
    {
        var parsed = Assert.Single(DistroList(Utf16(distro + "\r\n")));

        Assert.Equal(distro, parsed);
        Assert.DoesNotContain('�', parsed);
    }

    [Fact]
    public void NulStrippingWouldHaveDestroyedNonAsciiNames()
    {
        // Pins the reason the old approach was wrong, not merely that the new one is right.
        var bytes = Utf16("Ubuntu-Développement");
        var naive = Encoding.UTF8.GetString(bytes).Replace("\0", "");

        Assert.Contains('�', naive);                       // already lost
        Assert.NotEqual("Ubuntu-Développement", naive);
        Assert.Equal("Ubuntu-Développement", WslCli.DecodeOutput(bytes));
    }

    [Fact]
    public void HonoursAUtf16ByteOrderMark()
    {
        Assert.Equal(["Ubuntu"], DistroList(Utf16Bom("Ubuntu\r\n")));
    }

    [Fact]
    public void GenuineUtf8IsLeftAlone()
    {
        // Output from a command INSIDE the distro is UTF-8 and must not be re-read as UTF-16.
        Assert.Equal("héllo wörld ✓", WslCli.DecodeOutput(Utf8("héllo wörld ✓")));
    }

    [Fact]
    public void MakesWslsOwnErrorReadable()
    {
        // Reached the log verbatim as "T h e r e   i s   n o   d i s t r i b u t i o n".
        Assert.Equal("There is no distribution with the supplied name.",
            WslCli.DecodeOutput(Utf16("There is no distribution with the supplied name.")));
    }

    [Fact]
    public void BlankLinesAreDropped()
    {
        Assert.Equal(["Ubuntu"], DistroList(Utf16("Ubuntu\r\n\r\n")));
    }

    [Fact]
    public void NoOutputIsAnEmptyList()
    {
        Assert.Empty(DistroList([]));
        Assert.Equal(string.Empty, WslCli.DecodeOutput(ReadOnlySpan<byte>.Empty));
    }

    /// <summary>
    /// The runner reads stderr as well as stdout. <see cref="WslCli.RunAsync"/> read stdout only,
    /// so a command that wrote more than a pipe's worth to stderr blocked on the write, never
    /// closed stdout, and came back as a timeout.
    /// </summary>
    [SkippableFact]
    public async Task Runner_DrainsStderr_SoAChattyCommandStillFinishes()
    {
        Skip.IfNot(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), "needs a POSIX sh");

        var stdout = await WslCli.RunStdoutOrNullAsync("sh",
            ["-c", "head -c 300000 /dev/zero | tr '\\0' e >&2; echo out"], 30_000, default);

        Assert.Equal("out", stdout?.Trim());
    }

    /// <summary>A run that outlives its timeout is killed, never abandoned (an orphaned wsl.exe holds a WSL instance up).</summary>
    [SkippableFact]
    public async Task Runner_KillsWhatOutlivesItsTimeout()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "reads /proc");

        using var dir = TestTempDir.Create("wslcli");
        var pidFile = dir.File("sh.pid");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WslCli.RunCapturedAsync("sh",
            ["-c", $"echo $$ > '{pidFile}'; exec sleep 60"], TimeSpan.FromMilliseconds(500), default));

        var pid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim(), System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < 100 && IsRunning(pid); i++)
            await Task.Delay(50);
        Assert.False(IsRunning(pid), $"pid {pid} still running");

        static bool IsRunning(int pid)
        {
            try { return !File.ReadAllText($"/proc/{pid}/stat").Contains(") Z ", StringComparison.Ordinal); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }
}

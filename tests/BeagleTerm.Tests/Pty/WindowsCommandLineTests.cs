using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Porta.Pty;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// An argv reaches a Windows terminal program word for word. Porta.Pty's own joining wrapped an
/// argument with a space in quotes and did nothing else, so <c>C:\My Files\</c> escaped its own
/// closing quote and swallowed the next argument, <c>say "hi"</c> split in two, and an empty
/// argument vanished.
/// </summary>
public class WindowsCommandLineTests
{
    [Theory]
    [InlineData(@"C:\Users\me", @"C:\Users\me")]
    [InlineData("plain", "plain")]
    [InlineData("a b", "\"a b\"")]
    [InlineData("", "\"\"")]
    [InlineData(@"C:\My Files\", "\"C:\\My Files\\\\\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData(@"a\""b", "\"a\\\\\\\"b\"")]
    [InlineData("tab\there", "\"tab\there\"")]
    public void QuoteArgument_WritesWhatCommandLineToArgvReadsBack(string argument, string expected)
    {
        Assert.Equal(expected, WindowsCommandLine.QuoteArgument(argument));
    }

    [Fact]
    public void ForPortaPty_QuotesOnWindows_AndLeavesAUnixArgvAlone()
    {
        string[] argv = ["a b", @"C:\x\", ""];

        var (windows, verbatim) = WindowsCommandLine.ForPortaPty(argv, isWindows: true);
        Assert.True(verbatim);
        Assert.Equal(["\"a b\"", @"C:\x\", "\"\""], windows);

        var (unix, unixVerbatim) = WindowsCommandLine.ForPortaPty(argv, isWindows: false);
        Assert.False(unixVerbatim);
        Assert.Equal(argv, unix);
    }

    [SkippableFact]
    public async Task ARealWindowsTerminal_ReceivesEveryArgumentIntact()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the Windows command line is what is under test");
        var pwsh = FindOnPath("pwsh.exe");
        Skip.If(pwsh is null, "pwsh.exe is not on PATH");

        var script = Path.Combine(Path.GetTempPath(), $"argv-echo-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(script, "[Console]::Out.WriteLine('ARGV=' + (ConvertTo-Json -Compress -InputObject @($args)))");
        string[] expected = [@"C:\Users\me", "a b", @"C:\My Files\", "say \"hi\"", "", @"\\server\share"];
        try
        {
            var connection = await PortaPtySpawn.SpawnAsync(new PtyOptions
            {
                App = pwsh!,
                CommandLine = ["-NoLogo", "-NoProfile", "-File", script, .. expected],
                Cols = 400,
                Rows = 24,
                Cwd = Path.GetTempPath(),
                Name = "argv-echo",
                Environment = new Dictionary<string, string>()
            }, CancellationToken.None);

            var output = new StringBuilder();
            var buffer = new byte[8192];
            using var cts = TestTimeouts.HangToken();
            string? line = null;
            try
            {
                while (line is null)
                {
                    var read = await connection.ReaderStream.ReadAsync(buffer, cts.Token);
                    if (read <= 0) break;
                    output.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    var text = output.ToString();
                    var at = text.IndexOf("ARGV=", StringComparison.Ordinal);
                    var end = at < 0 ? -1 : text.IndexOfAny(['\r', '\n'], at);
                    if (end > at) line = text[(at + 5)..end];
                }
            }
            catch (OperationCanceledException) { }
            connection.Kill();

            Assert.True(line is not null, $"the program never printed its argv. Raw output:\n{output}");
            Assert.Equal(expected, JsonSerializer.Deserialize<string[]>(line!));
        }
        finally
        {
            try { File.Delete(script); } catch { }
        }
    }

    private static string? FindOnPath(string name)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var candidate = Path.Combine(dir.Trim(), name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

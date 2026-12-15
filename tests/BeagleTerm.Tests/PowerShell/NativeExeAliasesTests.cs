using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// A Windows script's <c>curl.exe</c> on a Linux or macOS host (<see cref="NativeExeAliases"/>).
/// </summary>
[Collection("PsRunspaceSerial")]
public class NativeExeAliasesTests : IClassFixture<SharedPowerShellHostFixture>
{
    private readonly PowerShellHost _host;

    public NativeExeAliasesTests(SharedPowerShellHostFixture fixture) => _host = fixture.Host;

    [Theory]
    [InlineData("curl.exe", "curl")]
    [InlineData("CURL.EXE", "curl")]
    [InlineData("ssh.exe", "ssh")]
    [InlineData("git.exe", "git")]
    [InlineData("python.exe", "python")]
    public void AllowlistedNames_StandForTheirProgram(string typed, string bare) =>
        Assert.Equal(bare, NativeExeAliases.BareNameFor(typed, isWindows: false));

    [Theory]
    [InlineData("curl")]              // no .exe: nothing to stand for
    [InlineData("find.exe")]          // a different program of the same bare name on Unix
    [InlineData("timeout.exe")]
    [InlineData("sort.exe")]
    [InlineData("./curl.exe")]        // a path means exactly what it says
    [InlineData("/usr/bin/curl.exe")]
    [InlineData(".exe")]
    [InlineData("")]
    public void OtherNames_AreLeftAlone(string typed) =>
        Assert.Null(NativeExeAliases.BareNameFor(typed, isWindows: false));

    [Fact]
    public void OnWindows_NothingIsRewritten() =>
        Assert.Null(NativeExeAliases.BareNameFor("curl.exe", isWindows: true));

    private static string[] Map(string bare, params string[] args) =>
        NativeExeAliases.MapArguments(bare, args).Cast<string>().ToArray();

    [Fact]
    public void CurlNulOutput_IsDevNull_AndNothingElseChanges()
    {
        Assert.Equal(new[] { "-s", "-o", "/dev/null", "-w", "%{http_code}" },
            Map("curl", "-s", "-o", "NUL", "-w", "%{http_code}"));
        Assert.Equal(new[] { "--output", "/dev/null" }, Map("curl", "--output", "nul"));
        // Not after -o, not exact, or not curl: unchanged.
        Assert.Equal(new[] { "-d", "NUL" }, Map("curl", "-d", "NUL"));
        Assert.Equal(new[] { "-o", "NUL.txt" }, Map("curl", "-o", "NUL.txt"));
        Assert.Equal(new[] { "-O", "NUL" }, Map("curl", "-O", "NUL"));
        Assert.Equal(new[] { "-o", "NUL" }, Map("ssh", "-o", "NUL"));
        Assert.Equal(new[] { "NUL" }, Map("curl", "NUL"));
    }

    /// <summary>The real lookup, in a session runspace on a non-Windows host: the line the user ran, minus the network.</summary>
    [SkippableFact]
    public async Task CurlExe_RunsCurl_OnLinuxAndMacOS()
    {
        Skip.If(OperatingSystem.IsWindows(), "curl.exe exists on Windows; the alias is for hosts without it");
        Skip.If(NativeExeAliases.FindOnProcessPath("curl") is null, "no curl on this host");
        // A real curl.exe answers first and the alias rightly stands aside: a WSL host with Windows interop has Windows'
        // own on its PATH (/mnt/c/Windows/System32), and that curl cannot read this test's file:// path.
        Skip.If(NativeExeAliases.FindOnProcessPath("curl.exe") is not null, "a curl.exe is on PATH (Windows interop); the alias does not apply");

        var output = new List<string>();
        var errors = new List<string>();
        var dir = Directory.CreateTempSubdirectory("bt-exe-alias-").FullName;
        try
        {
            var file = Path.Combine(dir, "body.txt");
            await File.WriteAllTextAsync(file, "payload");
            // -o NUL discards the body (no file named NUL appears); -w prints what curl reports.
            await _host.ExecuteAsync(
                $"Set-Location -LiteralPath '{dir}'; curl.exe -s -o NUL -w \"%{{size_download}}`n\" \"file://{file}\"; \"exit=$LASTEXITCODE\"",
                o => output.Add(o.Content), o => output.Add(o.DisplayName), errors.Add).WaitAsync(TestTimeouts.Hang);

            Assert.Empty(errors);
            var text = string.Join("\n", output);
            Assert.Contains("7", text);
            Assert.Contains("exit=0", text);
            Assert.False(File.Exists(Path.Combine(dir, "NUL")), "-o NUL wrote a file named NUL");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// A <c>.exe</c> outside the allowlist that no file answers to is still "not recognized". The name is one no machine
    /// has: it was <c>find.exe</c>, which a WSL host with Windows interop does have (Windows' own find, on its PATH),
    /// so the test failed there by running it. That <c>find.exe</c> never stands for Unix <c>find</c> is
    /// <see cref="OtherNames_AreLeftAlone"/>'s to say, and says without a machine.
    /// </summary>
    [SkippableFact]
    public async Task AnUnknownExe_IsStillNotFound()
    {
        Skip.If(OperatingSystem.IsWindows(), "Unix-only behaviour");
        var name = $"bt-no-such-program-{Guid.NewGuid():N}.exe";
        Assert.Null(NativeExeAliases.BareNameFor(name, isWindows: false));
        var errors = new List<string>();
        await _host.ExecuteAsync($"{name} .", _ => { }, _ => { }, errors.Add).WaitAsync(TestTimeouts.Hang);
        Assert.Contains(errors, e => e.Contains(name));
    }
}

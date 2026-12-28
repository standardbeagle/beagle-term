using System.Diagnostics;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Tbl;

/// <summary>
/// <see cref="PromptTable"/>: which PowerShell terminals get the <c>tbl</c> command, and that a shell started with it comes
/// to a working prompt whatever happens to the module. The shells are real; the module is the one built beside the tests.
/// </summary>
public sealed class PromptTableTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateSubdirectory("tbl-prompt-").FullName;
    private string Root => Path.Combine(_dir, "it's here");

    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }

    /// <summary>An install: the built module, and a bctl to find.</summary>
    private string Install(bool module = true, byte[]? content = null)
    {
        var tools = Path.Combine(_dir, "install");
        Directory.CreateDirectory(Path.Combine(tools, "tbl"));
        File.WriteAllText(Path.Combine(tools, CliTool.FileName), "");
        if (module) File.WriteAllBytes(Path.Combine(tools, "tbl", PromptTable.ModuleFile), content ?? File.ReadAllBytes(TblShell.Module));
        return tools;
    }

    [Theory]
    [InlineData("pwsh", true)]
    [InlineData(@"C:\Program Files\PowerShell\7\pwsh.exe", true)]
    [InlineData("powershell.exe", true, "-nologo")]
    [InlineData("pwsh", false, "-NoProfile")]
    [InlineData("pwsh", false, "-NoLogo", "-Command", "Get-Date")]
    [InlineData("pwsh", false, "-File", "x.ps1")]
    [InlineData("pwsh", false, "x.ps1")]
    [InlineData("bash", false)]
    [InlineData("wsl.exe", false)]
    public void OnlyAShellAskedForNothingElseGetsIt(string executable, bool gets, params string[] args) =>
        Assert.Equal(gets, PromptTable.IsPlainShell(executable, args));

    [Fact]
    public void ATestDaemonChangesNoCommandLine() => Assert.Equal(["-NoLogo"], PromptTable.Apply("pwsh", ["-NoLogo"]));

    [Fact]
    public void TheCopyIsWholeNamesItsInstallAndIsMadeOnce()
    {
        var tools = Install();
        var copy = PromptTable.Prepare(Root, tools)!;
        Assert.Equal(tools, File.ReadAllText(Path.Combine(copy, PromptTable.ToolsFile)));
        var written = File.GetLastWriteTimeUtc(Path.Combine(copy, PromptTable.ModuleFile));
        Assert.Equal(copy, PromptTable.Prepare(Root, tools));
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(copy, PromptTable.ModuleFile)));
        Assert.Equal([copy], Directory.GetDirectories(Root));

        // Another build gets another copy: the shells that run keep theirs.
        Assert.NotEqual(copy, PromptTable.Prepare(Root, Install(content: [1, 2, 3])));
    }

    [Fact]
    public void AnInstallWithoutTheModuleIsNoFailure()
    {
        var tools = Install(module: false);
        Assert.False(PromptTable.Shipped(tools));
        Assert.Null(PromptTable.Prepare(Root, tools));
    }

    [Fact]
    public void QuotesInAPathStayInsideTheString() => Assert.Equal("'it''s \u2019\u2019x'", PromptTable.Quote("it's \u2019x"));

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task TheCommandIsThereAndNothingElseIsLeftBehind(string shell)
    {
        var said = await PromptAsync(shell, PromptTable.Prepare(Root, Install())!, "",
            "'IS=' + (Get-Command tbl).ResolvedCommandName", "'LEFT=' + [bool](Get-Variable own -ErrorAction Ignore)", "'STILL HERE'");
        Assert.Contains("IS=Show-BeagleTable", said);
        Assert.Contains("LEFT=False", said);
        Assert.Contains("STILL HERE", said);
        Assert.DoesNotContain("already have a command", said);
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task ThePersonsOwnTblWinsAndThatIsSaidOnce(string shell)
    {
        var copy = PromptTable.Prepare(Root, Install())!;
        const string own = "function global:tbl { 'MINE' }; ";
        var first = await PromptAsync(shell, copy, own, "tbl", "'OURS=' + (Get-Command Show-BeagleTable).Name");
        Assert.Contains("MINE", first);
        Assert.Contains("OURS=Show-BeagleTable", first);
        Assert.Contains("You already have a command named tbl", first);

        var second = await PromptAsync(shell, copy, own, "tbl");
        Assert.Contains("MINE", second);
        Assert.DoesNotContain("You already have a command named tbl", second);
    }

    [SkippableTheory]
    [MemberData(nameof(TblShell.All), MemberType = typeof(TblShell))]
    public async Task AModuleThatDoesNotLoadLeavesAWorkingPromptAndIsSaidOnce(string shell)
    {
        var copy = PromptTable.Prepare(Root, Install(content: [1, 2, 3]))!;
        var first = await PromptAsync(shell, copy, "", "'STILL HERE'");
        Assert.Contains("could not load its tbl command", first);
        Assert.Contains("STILL HERE", first);
        var second = await PromptAsync(shell, copy, "", "'STILL HERE'");
        Assert.DoesNotContain("could not load", second);
        Assert.Contains("STILL HERE", second);
    }

    /// <summary>Started as the daemon starts it (a profile's own commands run first, here <paramref name="profile"/>), then typed at.</summary>
    private Task<string> PromptAsync(string shell, string copy, string profile, params string[] typed) =>
        TblShell.RunAsync(shell, ["-NoLogo", "-NoProfile", "-NoExit", "-Command", profile + PromptTable.Script(copy, Root, OperatingSystem.IsWindows())],
            string.Join("\n", typed) + "\nexit\n");
}

/// <summary>The PowerShells of this machine, for tests that load the module into a real one.</summary>
internal static class TblShell
{
    public static string Module => Path.Combine(AppContext.BaseDirectory, "tbl", PromptTable.ModuleFile);

    public static TheoryData<string> All => new() { "pwsh", "powershell" };

    public static async Task<string> RunAsync(string shell, string[] args, string input, Action<ProcessStartInfo>? with = null)
    {
        Skip.If(shell == "powershell" && !OperatingSystem.IsWindows(), "Windows PowerShell 5.1 is on Windows only");
        var psi = new ProcessStartInfo(shell)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = TestTemp.Root,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["NO_COLOR"] = "1";
        psi.Environment["POWERSHELL_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["POWERSHELL_UPDATECHECK"] = "Off";
        psi.Environment.Remove(ProcessTokens.EnvVar);
        // The host's module path is PowerShell 7's; Windows PowerShell builds its own.
        psi.Environment.Remove("PSModulePath");
        with?.Invoke(psi);
        Process p;
        try { p = Process.Start(psi)!; }
        catch (System.ComponentModel.Win32Exception) { Skip.If(true, $"{shell} is not on this machine"); throw; }
        using (p)
        {
            var output = p.StandardOutput.ReadToEndAsync();
            var errors = p.StandardError.ReadToEndAsync();
            await p.StandardInput.WriteAsync(input);
            p.StandardInput.Close();
            try { await p.WaitForExitAsync().WaitAsync(TestTimeouts.Hang); }
            catch (TimeoutException) { p.Kill(entireProcessTree: true); throw; }
            return await output.WaitAsync(TestTimeouts.Hang) + await errors.WaitAsync(TestTimeouts.Hang);
        }
    }
}

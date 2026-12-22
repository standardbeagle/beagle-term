using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A quoted <c>'*'</c> or <c>'q[b]'</c> is a name in bash. ps-bash's commands expand patterns themselves when they are
/// called from PowerShell, and a session has to tell them that the shell has done it already in a bash line.
/// The lines and bash's own answers are in <c>tests/fixtures/quoted-operand-cases.json</c>. Serial: the lines run in
/// temporary folders, and the process's current folder is shared (<see cref="SessionOwnFolderTests"/>).
/// </summary>
[Trait("Category", "Integration")]
[Collection("ProcessEnvironment")]
public sealed class QuotedOperandTests : IDisposable
{
    private readonly string _root = TestTemp.CreateSubdirectory("quoted-operand-").FullName;
    private readonly SessionManagerInstance _sm = new("quoted-operand", "test");

    private readonly string? _tmpdir = Environment.GetEnvironmentVariable("TMPDIR");

    // Where the lines' `mktemp -d` makes its folders (Unix), so they go with the test.
    public QuotedOperandTests() => Environment.SetEnvironmentVariable("TMPDIR", Directory.CreateDirectory(Path.Combine(_root, "tmp")).FullName);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMPDIR", _tmpdir);
        _sm.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed record Case(string Name, string Run, string Prints, string? NotOn);

    private static readonly Case[] Cases = Read();

    private static Case[] Read()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Fixture()));
        return [.. file.RootElement.GetProperty("cases").EnumerateArray().Select(c => new Case(
            c.GetProperty("name").GetString()!, c.GetProperty("run").GetString()!, c.GetProperty("prints").GetString()!,
            c.TryGetProperty("not_on", out var not) ? not.GetString() : null))];
    }

    private static string Fixture()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "fixtures", "quoted-operand-cases.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("tests/fixtures/quoted-operand-cases.json");
    }

    public static TheoryData<string> Names() => new(Cases.Select(c => c.Name));

    private async Task<string> RunAsync(string line, bool bashMode = true)
    {
        var said = new List<string>();
        var command = bashMode ? _sm.TranspileBash(line) ?? line : line;
        await _sm.ExecuteAsync(command, o => { lock (said) said.Add(o.Content); }, o => { lock (said) said.Add(o.DisplayName); },
            e => { lock (said) said.Add("error: " + e); }, bashMode: bashMode).WaitAsync(TestTimeouts.Hang);
        return string.Join("\n", said);
    }

    [SkippableTheory]
    [MemberData(nameof(Names))]
    public async Task ItPrintsWhatBashPrints(string name)
    {
        var row = Cases.Single(c => c.Name == name);
        Skip.If(row.NotOn == "windows" && OperatingSystem.IsWindows(), "no file can have this name on Windows");
        var output = Path.Combine(_root, "out.txt");

        var said = await RunAsync($"{row.Run} > '{output}'");

        Assert.True(File.Exists(output), $"nothing was written: {said}");
        Assert.Equal(row.Prints, File.ReadAllText(output).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void TheStartupFile_IsBashToo()
    {
        string home = Directory.CreateDirectory(Path.Combine(_root, "home")).FullName, files = Directory.CreateDirectory(Path.Combine(_root, "files")).FullName;
        File.WriteAllText(Path.Combine(files, "ab"), "E-ab\n");
        try
        {
            using var host = new PowerShellHost("rc-quoted",
                environmentVariables: new Dictionary<string, string> { ["PSBASH_HOME"] = home },
                defaultPsBashRcContent: $"cd '{files}'\nsed -i s/E/N/ '*'\n", sessionEnvironment: new SessionEnvironment());
            Assert.Equal("E-ab", File.ReadAllText(Path.Combine(files, "ab")).Trim());
        }
        finally { Environment.SetEnvironmentVariable("PSBASH_HOME", null); }
    }

    [Fact]
    public async Task ALineThatRunsAsPowerShell_StillExpandsItsPatterns_AlsoAfterABashLine()
    {
        foreach (var name in new[] { "ab.txt", "cd.txt", "other" }) File.WriteAllText(Path.Combine(_root, name), "x");
        await RunAsync($"cd '{_root}' && ls '*.txt'");

        // PowerShell's own foreach is no bash, so the line is not transpiled, and nobody but ls can expand the pattern.
        const string line = "foreach ($file in (ls *.txt)) { $file }";
        Assert.Null(_sm.TranspileBash(line));
        foreach (var bashMode in new[] { true, false })
        {
            var said = await RunAsync(line, bashMode);
            Assert.Contains("ab.txt", said);
            Assert.Contains("cd.txt", said);
            Assert.DoesNotContain("other", said);
        }
    }
}

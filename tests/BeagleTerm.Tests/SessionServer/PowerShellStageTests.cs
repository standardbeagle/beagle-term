using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>A line typed in bash mode that pipes into a cmdlet with a script block or a list runs as PowerShell, and answers.</summary>
[Trait("Category", "Integration")]
[Collection("PsRunspaceSerial")]
public sealed class PowerShellStageTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateSubdirectory("ps-stage-").FullName;
    private readonly SessionManagerInstance _sm = new("ps-stage", "test");

    public void Dispose()
    {
        _sm.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<string[]> RunAsync(string line, bool bashMode = true)
    {
        var said = new List<string>();
        var command = bashMode ? _sm.TranspileBash(line) ?? line : line;
        await _sm.ExecuteAsync(command, o => { lock (said) said.Add(o.Content.Trim()); }, o => { lock (said) said.Add(o.DisplayName); },
            e => { lock (said) said.Add("error: " + e); }, bashMode: bashMode).WaitAsync(TestTimeouts.Hang);
        return [.. said.Where(s => s.Length > 0)];
    }

    [Theory]
    [InlineData("ls *.txt | Where-Object { $true }", "ab.txt,cd.txt")]
    [InlineData("ls *.txt | Where-Object { $_.Name -like 'a*' }", "ab.txt")]
    [InlineData("ls *.txt | Where-Object {$_.Name -like 'c*'}", "cd.txt")]
    [InlineData("ls *.txt | ForEach-Object { $_.Name }", "ab.txt,cd.txt")]
    [InlineData("ls *.txt | Select-Object Name, SizeBytes | ConvertTo-Csv -UseQuotes Never -Delimiter ';'", "Name;SizeBytes,ab.txt;5,cd.txt;5")]
    [InlineData("echo '{\"name\":\"shop\",\"version\":\"1.2\"}' | ConvertFrom-Json | Select-Object name, version | ConvertTo-Csv -UseQuotes Never -Delimiter ';'", "name;version,shop;1.2")]
    [InlineData("grep -h x ab.txt | ForEach-Object { \"got $_\" }", "got x-ab")]
    public async Task ItAnswers_AlsoAfterABashLine(string line, string expected)
    {
        File.WriteAllText(Path.Combine(_dir, "ab.txt"), "x-ab\n");
        File.WriteAllText(Path.Combine(_dir, "cd.txt"), "x-cd\n");
        await RunAsync($"Set-Location -LiteralPath '{_dir}'", bashMode: false);

        Assert.Equal(expected.Split(','), await RunAsync(line));

        Assert.Equal(["hi"], await RunAsync("echo hi | grep h"));
        Assert.Equal(expected.Split(','), await RunAsync(line));
    }
}

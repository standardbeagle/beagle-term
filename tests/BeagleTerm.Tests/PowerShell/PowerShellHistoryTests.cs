using BeagleTerm.PowerShell;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// The daemon appends to the PSReadLine history file directly, bypassing PSReadLine — so its
/// AddToHistoryHandler never ran and its multi-line continuation format was never written:
/// a command with a credential pattern landed in the file, and a multi-line command came back
/// as one entry per line. The append path now applies both halves of PSReadLine's contract.
/// </summary>
public class PowerShellHistoryTests : IDisposable
{
    private readonly string _historyFile = Path.Combine(
        Path.GetTempPath(), $"beagle-hist-{Guid.NewGuid():N}.txt");

    public void Dispose() { try { File.Delete(_historyFile); } catch { } }

    [Theory]
    [InlineData("$password = 'hunter2'")]
    [InlineData("ConvertTo-SecureString 'x' -AsPlainText -Force")]
    [InlineData("$env:APIKEY = 'abc'")]
    [InlineData("$token = Get-Token")]
    [InlineData("Get-Credential")]
    public void AppendToHistoryFile_SkipsSensitiveCommands(string command)
    {
        PowerShellHost.AppendToHistoryFile(command, _historyFile);

        Assert.False(File.Exists(_historyFile) && File.ReadAllText(_historyFile).Contains(command));
    }

    [Fact]
    public void AppendToHistoryFile_KeepsOrdinaryCommands()
    {
        PowerShellHost.AppendToHistoryFile("Get-Location", _historyFile);

        Assert.Contains("Get-Location", File.ReadAllText(_historyFile));
    }

    [Fact]
    public void MultiLineCommand_RoundTripsAsOneHistoryEntry()
    {
        const string command = "foreach ($f in $files) {\n    Write-Output $f\n}";
        PowerShellHost.AppendToHistoryFile(command, _historyFile);

        // Written in PSReadLine's continuation format: every line but the last ends with a
        // backtick, so real pwsh reads it back as one entry too.
        var raw = File.ReadAllText(_historyFile);
        Assert.Contains("`\n", raw.Replace("\r\n", "\n"));

        var entries = PowerShellHost.ReadHistoryFile(historyFilePath: _historyFile);
        var entry = Assert.Single(entries);
        Assert.Equal(command, entry);
    }

    [Fact]
    public void ReadHistoryFile_UnchangedForPlainEntries()
    {
        File.WriteAllText(_historyFile, "Get-Location\nGet-ChildItem\n");

        Assert.Equal(new[] { "Get-Location", "Get-ChildItem" },
            PowerShellHost.ReadHistoryFile(historyFilePath: _historyFile));
    }
}

using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

public class CommandAliasResolverTests
{
    [Theory]
    [InlineData("?", "Where-Object")]
    [InlineData("where", "Where-Object")]
    [InlineData("%", "ForEach-Object")]
    [InlineData("foreach", "ForEach-Object")]
    [InlineData("select", "Select-Object")]
    [InlineData("sort", "Invoke-BashSort")]
    [InlineData("ft", "Format-Table")]
    [InlineData("fl", "Format-List")]
    [InlineData("gm", "Get-Member")]
    [InlineData("measure", "Measure-Object")]
    [InlineData("group", "Group-Object")]
    [InlineData("gc", "Get-Content")]
    [InlineData("gci", "Get-ChildItem")]
    [InlineData("gps", "Get-Process")]
    [InlineData("gsv", "Get-Service")]
    public void Resolve_PowerShellAlias_ReturnsCanonicalCmdlet(string alias, string expected)
    {
        Assert.Equal(expected, CommandAliasResolver.Resolve(alias));
    }

    [Theory]
    [InlineData("ls", "Invoke-BashLs")]
    [InlineData("ps", "Invoke-BashPs")]
    [InlineData("cat", "Invoke-BashCat")]
    [InlineData("pwd", "Invoke-BashPwd")]
    [InlineData("kill", "Stop-Process")]
    public void Resolve_NativeCommand_ReturnsCanonicalCmdlet(string native, string expected)
    {
        Assert.Equal(expected, CommandAliasResolver.Resolve(native));
    }

    [Fact]
    public void Resolve_NativeWithParameters_ExtractsJustCmdletName()
    {
        // "mkdir" maps to Invoke-BashMkdir in AliasToCmdlet (ps-bash)
        Assert.Equal("Invoke-BashMkdir", CommandAliasResolver.Resolve("mkdir"));
    }

    [Theory]
    [InlineData("Get-ChildItem")]
    [InlineData("SomeUnknownCommand")]
    [InlineData("My-Custom-Cmdlet")]
    public void Resolve_UnknownCommand_ReturnsOriginal(string command)
    {
        Assert.Equal(command, CommandAliasResolver.Resolve(command));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Resolve_NullOrWhitespace_ReturnsAsIs(string? input)
    {
        Assert.Equal(input, CommandAliasResolver.Resolve(input!));
    }

    [Fact]
    public void Resolve_IsCaseInsensitive()
    {
        Assert.Equal("Where-Object", CommandAliasResolver.Resolve("WHERE"));
        Assert.Equal("Invoke-BashLs", CommandAliasResolver.Resolve("LS"));
        Assert.Equal("Invoke-BashSort", CommandAliasResolver.Resolve("SORT"));
    }

    [Theory]
    [InlineData("?", true)]
    [InlineData("ls", true)]
    [InlineData("Get-ChildItem", false)]
    [InlineData("nonexistent", false)]
    public void IsKnownAlias_ReturnsCorrectly(string name, bool expected)
    {
        Assert.Equal(expected, CommandAliasResolver.IsKnownAlias(name));
    }

    [Fact]
    public void SortAlias_ResolvesToInvokeBashSort()
    {
        Assert.Equal("Invoke-BashSort", CommandAliasResolver.Resolve("sort"));
    }

    // --- TryResolveWithoutRunspace tests ---

    [Theory]
    [InlineData("ls")]
    [InlineData("Get-ChildItem")]
    [InlineData("Write-Output hello")]
    [InlineData("gci")]
    [InlineData("$env:PATH")]
    [InlineData("if ($true) { 1 }")]
    [InlineData("foreach ($x in $y) { $x }")]
    public void TryResolveWithoutRunspace_PsNativeCommand_ReturnsFalse(string command)
    {
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Equal(false, result);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("cargo build")]
    [InlineData("npm install")]
    [InlineData("ssh user@host")]
    [InlineData("python")]
    [InlineData("htop")]
    [InlineData("claude")]
    [InlineData("vim file.txt")]
    public void TryResolveWithoutRunspace_UnknownCommand_ReturnsNull(string command)
    {
        // Without hardcoded lists, all unknown commands need Get-Command resolution
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Null(result);
    }

    [Fact]
    public void TryResolveWithoutRunspace_PsCmdletPipedToUnknown_ReturnsNull()
    {
        // First segment is Get-Content (PS cmdlet pattern) → continue
        // Second segment is ssh → unknown → null (needs runspace)
        var result = CommandAliasResolver.TryResolveWithoutRunspace("Get-Content file | ssh host");
        Assert.Null(result);
    }

    [Fact]
    public void TryResolveWithoutRunspace_AllPsSegments_ReturnsFalse()
    {
        // Both segments are recognized PS patterns
        var result = CommandAliasResolver.TryResolveWithoutRunspace("Get-ChildItem | Sort-Object");
        Assert.Equal(false, result);
    }

    // --- Shell -c detection (non-interactive one-shot → PS SDK, not PTY) ---

    [Theory]
    [InlineData("bash -c \"echo hello\"")]
    [InlineData("sh -c 'echo $PATH'")]
    [InlineData("zsh -c \"whoami\"")]
    [InlineData("bash -lc \"echo $PATH\"")]         // combined flags: login + command
    [InlineData("bash -lic \"echo $PATH\"")]         // login + interactive + command
    [InlineData("fish -c \"echo hello\"")]
    [InlineData("dash -c 'echo test'")]
    public void TryResolveWithoutRunspace_ShellWithDashC_ReturnsFalse(string command)
    {
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Equal(false, result);
    }

    [Theory]
    [InlineData("bash")]                             // bare shell → needs Get-Command
    [InlineData("bash script.sh")]                   // running a script → needs Get-Command
    [InlineData("bash -l")]                           // login shell → needs Get-Command
    public void TryResolveWithoutRunspace_ShellWithoutDashC_ReturnsNull(string command)
    {
        var result = CommandAliasResolver.TryResolveWithoutRunspace(command);
        Assert.Null(result);
    }
}

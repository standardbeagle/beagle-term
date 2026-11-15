using System.Management.Automation.Runspaces;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

public class OutputTypeRegistryTests
{
    private readonly OutputTypeRegistry _registry = new();

    [Theory]
    [InlineData("Get-ChildItem", "System.IO.FileInfo")]
    [InlineData("Get-Process", "System.Diagnostics.Process")]
    [InlineData("Get-Service", "System.ServiceProcess.ServiceController")]
    [InlineData("Get-Content", "System.String")]
    [InlineData("Get-Date", "System.DateTime")]
    [InlineData("Get-Module", "System.Management.Automation.PSModuleInfo")]
    [InlineData("Get-Command", "System.Management.Automation.CommandInfo")]
    public void GetOutputTypes_WellKnownCmdlet_ReturnsPrimaryType(string cmdlet, string expectedType)
    {
        var types = _registry.GetOutputTypes(cmdlet);
        Assert.NotNull(types);
        Assert.Contains(expectedType, types);
    }

    [Fact]
    public void GetOutputTypes_GetChildItem_ReturnsMultipleTypes()
    {
        var types = _registry.GetOutputTypes("Get-ChildItem");
        Assert.NotNull(types);
        Assert.Contains("System.IO.FileInfo", types);
        Assert.Contains("System.IO.DirectoryInfo", types);
    }

    [Fact]
    public void GetOutputTypes_ResolvesAliases()
    {
        // "gci" is a PowerShell alias for Get-ChildItem
        var types = _registry.GetOutputTypes("gci");
        Assert.NotNull(types);
        Assert.Contains("System.IO.FileInfo", types);
    }

    [Fact]
    public void GetOutputTypes_ResolvesNativeCommands()
    {
        // "ls" is mapped via CommandAliasResolver to Invoke-BashLs → PsBash.LsEntry
        var types = _registry.GetOutputTypes("ls");
        Assert.NotNull(types);
        Assert.Contains("PsBash.LsEntry", types);
    }

    [Fact]
    public void GetOutputTypes_UnknownCmdlet_ReturnsNull_WithoutRunspace()
    {
        var types = _registry.GetOutputTypes("Some-NonexistentCmdlet");
        Assert.Null(types);
    }

    [Theory]
    [InlineData("System.IO.FileInfo", "FileInfo")]
    [InlineData("System.Diagnostics.Process", "Process")]
    [InlineData("PSCustomObject", "PSCustomObject")]
    [InlineData("String", "String")]
    public void GetShortTypeName_ExtractsLastPart(string fullName, string expected)
    {
        Assert.Equal(expected, OutputTypeRegistry.GetShortTypeName(fullName));
    }

    [Theory]
    [InlineData("Invoke-BashLs", "PsBash.LsEntry")]
    [InlineData("Invoke-BashCat", "PsBash.CatLine")]
    [InlineData("Invoke-BashGrep", "PsBash.GrepMatch")]
    [InlineData("Invoke-BashRg", "PsBash.RgMatch")]
    [InlineData("Invoke-BashWc", "PsBash.WcResult")]
    [InlineData("Invoke-BashFind", "PsBash.FindEntry")]
    [InlineData("Invoke-BashStat", "PsBash.StatEntry")]
    [InlineData("Invoke-BashPs", "PsBash.PsEntry")]
    [InlineData("Invoke-BashDu", "PsBash.DuEntry")]
    [InlineData("Invoke-BashTree", "PsBash.TreeEntry")]
    [InlineData("Invoke-BashEnv", "PsBash.EnvEntry")]
    [InlineData("Invoke-BashDate", "PsBash.DateOutput")]
    [InlineData("Invoke-BashSeq", "PsBash.SeqOutput")]
    [InlineData("Invoke-BashExpr", "PsBash.ExprOutput")]
    [InlineData("Invoke-BashTime", "PsBash.TimeOutput")]
    [InlineData("Invoke-BashWhich", "PsBash.WhichOutput")]
    [InlineData("Invoke-BashAlias", "PsBash.AliasOutput")]
    [InlineData("Invoke-BashReadlink", "PsBash.ReadlinkOutput")]
    [InlineData("Invoke-BashMktemp", "PsBash.MktempOutput")]
    [InlineData("Invoke-BashType", "PsBash.TypeOutput")]
    public void GetOutputTypes_PsBashTypedCommand_ReturnsSpecificType(string command, string expectedType)
    {
        var types = _registry.GetOutputTypes(command);
        Assert.NotNull(types);
        Assert.Single(types);
        Assert.Equal(expectedType, types[0]);
    }

    [Theory]
    [InlineData("Invoke-BashEcho")]
    [InlineData("Invoke-BashSort")]
    [InlineData("Invoke-BashHead")]
    [InlineData("Invoke-BashTail")]
    [InlineData("Invoke-BashSed")]
    [InlineData("Invoke-BashAwk")]
    [InlineData("Invoke-BashCut")]
    [InlineData("Invoke-BashTr")]
    [InlineData("Invoke-BashXargs")]
    public void GetOutputTypes_PsBashTextCommand_ReturnsTextOutput(string command)
    {
        var types = _registry.GetOutputTypes(command);
        Assert.NotNull(types);
        Assert.Single(types);
        Assert.Equal("PsBash.TextOutput", types[0]);
    }

    private static Runspace OpenRunspace()
    {
        var rs = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault2());
        rs.Open();
        return rs;
    }

    private static void Define(Runspace rs, string script)
    {
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript(script).Invoke();
    }

    // "No output type" was cached for good, so a command defined after its first lookup — the
    // module imported a moment later — never got typed completions for the rest of the session.
    [Fact]
    public void Negative_IsNotCachedForever()
    {
        var time = new FakeTimeProvider();
        var registry = new OutputTypeRegistry(time);
        using var rs = OpenRunspace();

        Assert.Null(registry.GetOutputTypes("Get-BeagleLater", rs));
        Define(rs, "function Get-BeagleLater { [OutputType([int])] param() 1 }");

        Assert.Null(registry.GetOutputTypes("Get-BeagleLater", rs)); // still within the negative TTL
        time.Advance(OutputTypeRegistry.NegativeTtl + TimeSpan.FromSeconds(1));
        Assert.Equal(["System.Int32"], registry.GetOutputTypes("Get-BeagleLater", rs));
    }

    [Fact]
    public void Positive_IsCached_WithinItsTtl()
    {
        var time = new FakeTimeProvider();
        var registry = new OutputTypeRegistry(time);
        using var rs = OpenRunspace();
        Define(rs, "function Get-BeagleTyped { [OutputType([int])] param() 1 }");

        Assert.Equal(["System.Int32"], registry.GetOutputTypes("Get-BeagleTyped", rs));
        Define(rs, "function Get-BeagleTyped { [OutputType([string])] param() 'x' }");
        Assert.Equal(["System.Int32"], registry.GetOutputTypes("Get-BeagleTyped", rs));

        time.Advance(OutputTypeRegistry.PositiveTtl + TimeSpan.FromSeconds(1));
        Assert.Equal(["System.String"], registry.GetOutputTypes("Get-BeagleTyped", rs));
    }

    [Fact]
    public void DynamicCache_IsBounded()
    {
        var registry = new OutputTypeRegistry(new FakeTimeProvider()) { DynamicCacheCapacity = 8 };
        using var rs = OpenRunspace();

        for (var i = 0; i < 40; i++)
        {
            registry.GetOutputTypes($"Get-NoSuchCommand{i}", rs);
            Assert.True(registry.DynamicCacheCount <= 8, $"cache held {registry.DynamicCacheCount}");
        }
    }

    [Fact]
    public void GetOutputTypes_IsCaseInsensitive()
    {
        var types1 = _registry.GetOutputTypes("get-childitem");
        var types2 = _registry.GetOutputTypes("GET-CHILDITEM");
        Assert.NotNull(types1);
        Assert.NotNull(types2);
        Assert.Equal(types1, types2);
    }
}

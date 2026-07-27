using Xunit;
using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Shared host fixture for <see cref="ServiceInjectionTests"/>. All assertions in that class are
/// read-only (Get-Command lookups and injected-variable existence checks), so they can share one
/// PowerShellHost instead of paying a ~0.6 s runspace cold-start on each of the 80+ theory cases.
/// </summary>
public sealed class ServiceInjectionHostFixture : IDisposable
{
    public PowerShellHost Host { get; }

    public ServiceInjectionHostFixture()
    {
        Host = new PowerShellHost("ServiceInjectionTest",
            converters: BeagleServices.Converters,
            services: BeagleServices.Registrations);
    }

    public void Dispose() => Host.Dispose();
}

/// <summary>
/// Verifies that all BeagleTerm service functions are available in a PowerShellHost
/// session after injection. This catches the bug where SessionServer (remote sessions)
/// forgot to pass services, leaving all Beagle functions undefined.
/// </summary>
[Trait("Category", "Integration")]
public class ServiceInjectionTests : IClassFixture<ServiceInjectionHostFixture>
{
    private readonly PowerShellHost _host;

    public ServiceInjectionTests(ServiceInjectionHostFixture fixture)
    {
        _host = fixture.Host;
    }

    private async Task<string> GetCommandType(string functionName)
    {
        string? result = null;
        await _host.ExecuteAsync(
            $"(Get-Command '{functionName}' -ErrorAction SilentlyContinue).CommandType",
            block => result = block.Content?.Trim(),
            _ => { },
            _ => { });
        return result ?? "";
    }

    private async Task AssertFunctionExists(string functionName)
    {
        var commandType = await GetCommandType(functionName);
        Assert.True(commandType == "Function",
            $"Expected '{functionName}' to be a Function, but got '{(string.IsNullOrEmpty(commandType) ? "(not found)" : commandType)}'");
    }

    // --- Git Functions ---

    [Theory]
    [InlineData("Get-GitLog")]
    [InlineData("Get-GitStatus")]
    [InlineData("Get-GitBranch")]
    [InlineData("New-GitBranch")]
    [InlineData("Remove-GitBranch")]
    [InlineData("Switch-GitBranch")]
    [InlineData("Get-GitRemote")]
    [InlineData("Add-GitFile")]
    [InlineData("Remove-GitStaged")]
    [InlineData("New-GitCommit")]
    [InlineData("Push-Git")]
    [InlineData("Pull-Git")]
    [InlineData("Get-GitDiff")]
    [InlineData("Show-GitDag")]
    [InlineData("Get-GitBlame")]
    [InlineData("Get-GitStash")]
    [InlineData("Push-GitStash")]
    [InlineData("Pop-GitStash")]
    [InlineData("Remove-GitStash")]
    [InlineData("Apply-GitStash")]
    [InlineData("Get-GitReflog")]
    [InlineData("Get-GitTag")]
    [InlineData("New-GitTag")]
    [InlineData("Remove-GitTag")]
    [InlineData("Start-GitBisect")]
    [InlineData("Step-GitBisect")]
    [InlineData("Stop-GitBisect")]
    [InlineData("Get-GitBisectStatus")]
    public async Task GitFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- API Functions ---

    [Theory]
    [InlineData("New-ApiSession")]
    [InlineData("Get-ApiSession")]
    [InlineData("Set-ApiSession")]
    [InlineData("Remove-ApiSession")]
    [InlineData("Invoke-Api")]
    [InlineData("Get-Api")]
    [InlineData("Post-Api")]
    [InlineData("Put-Api")]
    [InlineData("Patch-Api")]
    [InlineData("Delete-Api")]
    [InlineData("Get-ApiHistory")]
    [InlineData("Test-ApiEndpoint")]
    public async Task ApiFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- Database Functions ---

    [Theory]
    [InlineData("New-DbConnection")]
    [InlineData("Get-DbConnection")]
    [InlineData("Set-DbConnection")]
    [InlineData("Remove-DbConnection")]
    [InlineData("Invoke-Sql")]
    [InlineData("Get-DbSchema")]
    [InlineData("Get-DbTable")]
    [InlineData("Disconnect-Db")]
    public async Task DbFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- File System Functions ---

    [Theory]
    [InlineData("Get-Files")]
    [InlineData("Find-Files")]
    [InlineData("Measure-DiskUsage")]
    public async Task FileSystemFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- Process Functions ---

    [Theory]
    [InlineData("Get-Process+")]
    [InlineData("Get-ProcessTree")]
    [InlineData("Stop-Process+")]
    public async Task ProcessFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- Service Management Functions ---

    [Theory]
    [InlineData("Get-Service+")]
    [InlineData("Start-Service+")]
    [InlineData("Stop-Service+")]
    [InlineData("Restart-Service+")]
    [InlineData("Get-ServiceLog")]
    [InlineData("Get-ServiceConfig")]
    public async Task ServiceFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- Network Functions ---

    [Theory]
    [InlineData("Get-NetworkConnection")]
    [InlineData("Get-NetworkListener")]
    [InlineData("Get-NetworkInterface")]
    [InlineData("Test-Connection+")]
    [InlineData("Trace-Route+")]
    [InlineData("Test-Port")]
    public async Task NetworkFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- Code Analysis Functions ---

    [Theory]
    [InlineData("Get-CodeSymbol")]
    [InlineData("Get-CodeFunction")]
    [InlineData("Get-CodeType")]
    [InlineData("Search-Code")]
    [InlineData("Measure-CodeComplexity")]
    [InlineData("Get-ProjectStats")]
    public async Task CodeFunction_IsAvailable(string functionName)
    {
        await AssertFunctionExists(functionName);
    }

    // --- Service variables injected ---

    [Theory]
    [InlineData("__BeagleGitService")]
    [InlineData("__BeagleApiService")]
    [InlineData("__BeagleDbService")]
    [InlineData("__BeagleFileSystemService")]
    [InlineData("__BeagleProcessService")]
    [InlineData("__BeagleServiceService")]
    [InlineData("__BeagleNetworkService")]
    [InlineData("__BeagleCodeService")]
    public async Task ServiceVariable_IsInjected(string variableName)
    {
        string? result = null;
        await _host.ExecuteAsync(
            $"$global:{variableName} -ne $null",
            block => result = block.Content?.Trim(),
            _ => { },
            _ => { });
        Assert.Equal("True", result);
    }

    // --- Negative test: bare host has no Beagle functions ---

    [Fact]
    public async Task Host_WithoutServices_HasNoBeagleFunctions()
    {
        using var bareHost = new PowerShellHost("BareTest");
        string? result = null;
        await bareHost.ExecuteAsync(
            "(Get-Command 'Get-GitStatus' -ErrorAction SilentlyContinue).CommandType",
            block => result = block.Content?.Trim(),
            _ => { },
            _ => { });
        Assert.True(string.IsNullOrEmpty(result),
            $"Expected Get-GitStatus to be absent in bare host, but got '{result}'");
    }
}

using Xunit;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Types;

namespace BeagleTerm.Tests;

public class BashTranspileTests : IDisposable
{
    private readonly PowerShellHost _host = new("BashTranspileTest");

    public void Dispose() => _host.Dispose();

    [Fact]
    public void TryTranspileBash_BashPipeline_ReturnsTranspiled()
    {
        var result = _host.TryTranspileBash("echo hello | grep hello");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashGrep", result);
    }

    [Fact]
    public void TryTranspileBash_SimpleCommand_ReturnsNull()
    {
        // Simple commands that the transpiler passes through unchanged should
        // return null since there are no Invoke-Bash* cmdlets in the result.
        var result = _host.TryTranspileBash("Get-ChildItem");
        Assert.Null(result);
    }

    [Fact]
    public void TryTranspileBash_PowerShellScriptBlock_ReturnsNull()
    {
        // PowerShell-specific syntax that the bash parser partially parses
        // should return null because the result has no Invoke-Bash* cmdlets.
        var result = _host.TryTranspileBash("Get-ChildItem | Where-Object { $_.Length -gt 100 }");
        Assert.Null(result);
    }

    [Fact]
    public void TryTranspileBash_BashHeadPipeline_ReturnsTranspiled()
    {
        var result = _host.TryTranspileBash("ls -la | head -n 5");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashHead", result);
    }

    [Fact]
    public void PsBashModuleLoaded_ReportsStatus()
    {
        // The module should report its load status (may be true or false depending
        // on whether PsBash runtime extraction succeeds in test environment).
        // The key invariant: if loaded, transpile works; if not loaded, transpile returns null.
        if (_host.PsBashModuleLoaded)
        {
            Assert.Null(_host.PsBashLoadError);
            var result = _host.TryTranspileBash("echo hello | grep hello");
            Assert.NotNull(result);
        }
        else
        {
            Assert.NotNull(_host.PsBashLoadError);
            var result = _host.TryTranspileBash("echo hello | grep hello");
            Assert.Null(result);
        }
    }

    [Fact]
    public void TranspileBashStatic_WorksWithoutInstance()
    {
        // Static method always performs transpilation regardless of module status
        var result = PowerShellHost.TranspileBashStatic("echo hello | grep hello");
        Assert.NotNull(result);
        Assert.Contains("Invoke-BashGrep", result);
    }

    [Fact]
    public async Task ExecuteAsync_BashPipeline_ProducesOutput()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        // echo piped to grep -- transpiler transforms grep to Invoke-BashGrep
        await _host.ExecuteAsync(
            "echo 'hello world' | grep hello",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.True(outputs.Count > 0 || objects.Count > 0,
            "Expected output from transpiled bash command");
    }

    [Fact]
    public async Task ExecuteAsync_PowerShellCommand_StillWorks()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        await _host.ExecuteAsync(
            "Write-Output 'native powershell'",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        Assert.Single(outputs);
        Assert.Equal("native powershell", outputs[0].Content);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ExecuteAsync_PowerShellWithScriptBlock_FallsThrough()
    {
        var outputs = new List<OutputBlock>();
        var objects = new List<ObjectData>();
        var errors = new List<string>();

        // PowerShell script block syntax -- transpiler returns null, falls through
        await _host.ExecuteAsync(
            "1..3 | ForEach-Object { $_ * 2 }",
            output => outputs.Add(output),
            obj => objects.Add(obj),
            error => errors.Add(error)
        );

        // Should produce 3 outputs: 2, 4, 6
        Assert.Equal(3, outputs.Count);
        Assert.Empty(errors);
    }
}

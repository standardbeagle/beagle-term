using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>The release carries ps-bash's module as files; only a whole folder of the same ps-bash is used.</summary>
public class ShippedPsBashModuleTests
{
    [Fact]
    public void WhatTheReleaseWrites_IsFound_AndPowerShellLoadsIt()
    {
        using var app = TestTempDir.Create("shipped-module");
        Assert.Null(ShippedPsBashModule.Find(app.Path));
        Assert.True(ShippedPsBashModule.WriteTo(app.Path) >= 4);
        var module = ShippedPsBashModule.Find(app.Path);
        Assert.Equal(Path.Combine(app.Path, "psbash", "PsBash.psd1"), module);
        Assert.True(File.Exists(Path.Combine(app.Path, "psbash", "PsBash.psm1")));

        using var runspace = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault2());
        runspace.Open();
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddCommand("Test-ModuleManifest").AddParameter("Path", module);
        Assert.Equal("PsBash", Assert.Single(ps.Invoke()).Properties["Name"].Value);
        Assert.Empty(ps.Streams.Error);
    }

    [Fact]
    public void AnotherPsBash_OrAHalfWrittenFolder_IsNotUsed()
    {
        using var app = TestTempDir.Create("shipped-module-other");
        ShippedPsBashModule.WriteTo(app.Path);
        var stamp = Path.Combine(app.Path, ShippedPsBashModule.Folder, ShippedPsBashModule.StampFile);
        File.WriteAllText(stamp, Guid.NewGuid().ToString("N"));
        Assert.Null(ShippedPsBashModule.Find(app.Path));
        File.Delete(stamp);
        Assert.Null(ShippedPsBashModule.Find(app.Path));
        ShippedPsBashModule.WriteTo(app.Path);
        File.Delete(Path.Combine(app.Path, ShippedPsBashModule.Folder, ShippedPsBashModule.ModuleFile));
        Assert.Null(ShippedPsBashModule.Find(app.Path));
    }
}

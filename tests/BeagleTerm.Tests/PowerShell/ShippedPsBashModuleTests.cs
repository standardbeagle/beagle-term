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
        Assert.Null(ShippedPsBashModule.Find(app.Path, out var whyNot));
        Assert.Equal("the app folder has no psbash folder", whyNot);
        ShippedPsBashModule.WriteTo(app.Path);
        var module = ShippedPsBashModule.Find(app.Path, out whyNot);
        Assert.Null(whyNot);
        Assert.Equal(Path.Combine(app.Path, "psbash", "PsBash.psd1"), module);
        foreach (var file in new[] { "PsBash.psm1", "PsBash.Format.ps1xml", "BashFlagSpecs.json", "PsBash.Cmdlets.dll" })
            Assert.True(File.Exists(Path.Combine(app.Path, "psbash", file)), file);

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
        File.WriteAllLines(stamp, File.ReadAllLines(stamp).Skip(1).Prepend(Guid.NewGuid().ToString("N")));
        Assert.Null(ShippedPsBashModule.Find(app.Path, out var whyNot));
        Assert.Equal("the psbash folder belongs to another ps-bash", whyNot);
        File.Delete(stamp);
        Assert.Null(ShippedPsBashModule.Find(app.Path, out whyNot));
        Assert.Equal("psbash/psbash-core.id cannot be read (FileNotFoundException)", whyNot);
        ShippedPsBashModule.WriteTo(app.Path);
        foreach (var file in Directory.GetFiles(Path.Combine(app.Path, ShippedPsBashModule.Folder)))
        {
            var aside = Path.Combine(app.Path, Path.GetFileName(file));
            File.Move(file, aside);
            Assert.True(ShippedPsBashModule.Find(app.Path, out whyNot) is null, $"used without {Path.GetFileName(file)}");
            Assert.Contains(Path.GetFileName(file), whyNot);
            File.Move(aside, file);
            Assert.NotNull(ShippedPsBashModule.Find(app.Path, out _));
        }
    }
}

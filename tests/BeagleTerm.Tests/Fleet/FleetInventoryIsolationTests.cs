using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.Fleet;
using BeagleTerm.Tests.Hygiene;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// No test, and no daemon a test starts, reads the developer's fleet configuration (<c>~/.config/fleet</c>). It is state
/// outside the run: a daemon a test started in its own process read the real machine inventory there and polled those
/// machines over ssh, and the ssh it had in flight when it was stopped outlived the run. The inventory has one owner,
/// <see cref="BeagleTermPaths.FleetMachinesPath"/>, which <c>FLEET_MACHINES_FILE</c> overrides; the test assembly points
/// it at a file that does not exist, and every child inherits that.
/// </summary>
public sealed class FleetInventoryIsolationTests
{
    private static readonly string RealFleetConfig =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "fleet");

    [Fact]
    public void TheTestHost_SeesNoRealMachineInventory()
    {
        var path = BeagleTermPaths.FleetMachinesPath;
        Assert.False(Path.GetFullPath(path).StartsWith(Path.GetFullPath(RealFleetConfig), StringComparison.Ordinal),
            $"the test host reads the developer's fleet inventory: {path}");
        Assert.False(File.Exists(path), $"the inventory a test reads must not exist: {path}");
        Assert.Equal(path, Environment.GetEnvironmentVariable("FLEET_MACHINES_FILE"));
    }

    /// <summary>The way tests start a real daemon hands it the same isolation: the variables are in its environment.</summary>
    [Fact]
    public void ADaemonATestStarts_InheritsTheIsolation()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo(Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll"));
        Assert.Equal(BeagleTermPaths.FleetMachinesPath, psi.Environment["FLEET_MACHINES_FILE"]);
        Assert.Equal("off", psi.Environment[FleetToolGate.OffVariable]);
    }

    /// <summary>Only the one owner names the fleet's configuration directory, so the override cannot be gone around.</summary>
    [Fact]
    public void OnlyBeagleTermPaths_NamesTheFleetConfigDirectory()
    {
        var names = new Regex(@"""\.config""\s*,\s*""fleet""|\.config/fleet/|\.config\\\\fleet\\\\");
        var root = RepoRoot();
        var owner = Path.Combine("src", "BeagleTerm.Core", "Utilities", "BeagleTermPaths.cs");
        var offenders = new List<string>();
        var scanned = 0;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, file);
            if (rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                || rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                continue;
            scanned++;
            if (rel == owner) continue;
            var code = SourceStrippers.CSharp(File.ReadAllText(file)).Code;
            if (names.IsMatch(code)) offenders.Add(rel.Replace('\\', '/'));
        }
        Assert.True(scanned > 0, "no source scanned");
        Assert.True(offenders.Count == 0,
            "Read the fleet inventory through BeagleTermPaths.FleetMachinesPath (FLEET_MACHINES_FILE overrides it), never " +
            "~/.config/fleet directly:\n  " + string.Join("\n  ", offenders));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }
}

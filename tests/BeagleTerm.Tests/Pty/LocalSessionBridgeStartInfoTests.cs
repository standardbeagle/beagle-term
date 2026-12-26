using System.Diagnostics;
using BeagleTerm.Pty.Transport;
using Xunit;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// How the persistent local daemon is STARTED — specifically, which of the parent's handles it
/// gets to keep.
///
/// <para>
/// The daemon deliberately outlives the process that spawned it (Dispose detaches, it does not
/// kill). Any std stream left un-redirected is passed straight through as the PARENT's own
/// handle, so the surviving daemon holds a duplicate of it forever: under <c>dotnet test</c> or a
/// supervisor that is a pipe, and the owner of its other end waits for an EOF that never arrives.
/// A finished test run appeared to hang for minutes for exactly that reason. Redirecting stdin
/// gives the daemon a private pipe we drop immediately instead; it is safe because
/// <c>--local</c> never reads stdin (only <c>--attach</c>'s StdioBridge does).
/// </para>
/// <para>
/// These tests pin the start info only. Redirection alone was never sufficient on Windows —
/// <c>Process.Start</c> passes <c>bInheritHandles: TRUE</c> regardless, so every OTHER inheritable
/// handle was duplicated in too. That half is fixed in <c>DetachedProcessLauncher</c> and proved by
/// observation in <c>DetachedProcessLauncherTests</c>; the start info still describes the intent
/// and still drives the Unix path verbatim.
/// </para>
/// </summary>
public class LocalSessionBridgeStartInfoTests
{
    [Fact]
    public void BuildServerStartInfo_RedirectsAllThreeStreams_SoNoParentHandleIsInherited()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer");

        Assert.True(psi.RedirectStandardInput,
            "stdin must be redirected: an un-redirected stream is the PARENT's handle, and the " +
            "daemon outlives the parent.");
        Assert.True(psi.RedirectStandardOutput);
        Assert.True(psi.RedirectStandardError);
    }

    [Fact]
    public void BuildServerStartInfo_KeepsUseShellExecuteFalseAndNoWindow()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer");

        // Redirection requires UseShellExecute=false, and CreateNoWindow is what makes the
        // daemon's console allocation born hidden (AGENTS.md: the hidden-console gotcha).
        Assert.False(psi.UseShellExecute);
        Assert.True(psi.CreateNoWindow);
    }

    [Fact]
    public void BuildServerStartInfo_LaunchesAnApphostDirectlyInLocalMode()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer");

        Assert.Equal("/opt/beagle/BeagleTerm.SessionServer", psi.FileName);
        Assert.Equal("--local", psi.ArgumentList[0]);
    }

    [Fact]
    public void BuildServerStartInfo_ExecsADllThroughDotnetInLocalMode()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer.dll");

        Assert.Equal("dotnet", psi.FileName);
        Assert.Equal(
            new[] { "exec", "/opt/beagle/BeagleTerm.SessionServer.dll", "--local" },
            psi.ArgumentList.Take(3).ToArray());
    }

    [Fact]
    public void BuildServerStartInfo_SetsPsHomeForTheChild()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer");

        // The PS SDK is hosted outside pwsh.exe and resolves its assemblies from PSHOME: the daemon's own
        // directory, which on Windows is its server image rather than the window's install (ServerImage).
        Assert.Equal(Path.GetDirectoryName(Path.GetFullPath("/opt/beagle/BeagleTerm.SessionServer")), psi.Environment["PSHOME"]);
    }

    /// <summary>
    /// A self-contained Linux/macOS package (the release archives) carries the runtime, and the machine may
    /// have no <c>dotnet</c>: the daemon must then be started through its apphost. The test host runs on the
    /// shared framework, so its own directory is not a self-contained app, while the framework's directory is
    /// exactly where a self-contained app's core library would be.
    /// </summary>
    [Fact]
    public void IsSelfContained_IsTrueOnlyWhereTheCoreLibraryWasLoadedFrom()
    {
        var coreDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;

        Assert.True(LocalSessionBridge.IsSelfContained(coreDir));
        Assert.True(LocalSessionBridge.IsSelfContained(coreDir + Path.DirectorySeparatorChar));
        Assert.False(LocalSessionBridge.IsSelfContained(AppContext.BaseDirectory));
    }

    /// <summary>An apphost carries no version outside Windows; without one the window never offers to replace an older server.</summary>
    [Fact]
    public void VersionedFile_IsTheDllBesideAnApphost()
    {
        using var dir = TestTempDir.Create("versioned-server");
        var apphost = Path.Combine(dir.Path, "BeagleTerm.SessionServer.exe");
        Assert.Equal(apphost, LocalSessionBridge.VersionedFile(apphost));

        var dll = Path.Combine(dir.Path, "BeagleTerm.SessionServer.dll");
        File.WriteAllText(dll, "");
        Assert.Equal(dll, LocalSessionBridge.VersionedFile(apphost));
        Assert.Equal(dll, LocalSessionBridge.VersionedFile(dll));
    }

    [Fact]
    public void BuildServerStartInfo_RunsAnApphostDirectly_WithoutDotnet()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer");

        Assert.Equal("/opt/beagle/BeagleTerm.SessionServer", psi.FileName);
        Assert.Equal("--local", psi.ArgumentList[0]);
    }

    /// <summary>
    /// The daemon starts outside every user project, from its first instruction (see
    /// <c>LaunchDirectory.ForDaemon</c>): a daemon started in <c>~</c> was claimed and stopped by a tool that groups
    /// same-named processes by working directory.
    /// </summary>
    [Fact]
    public void BuildServerStartInfo_StartsTheDaemonInTheNeutralDirectory()
    {
        var psi = LocalSessionBridge.BuildServerStartInfo("/opt/beagle/BeagleTerm.SessionServer.dll");

        Assert.Equal(BeagleTerm.Utilities.LaunchDirectory.ForDaemon(), psi.WorkingDirectory);
        if (!OperatingSystem.IsWindows()) Assert.Equal("/", psi.WorkingDirectory);
    }
}

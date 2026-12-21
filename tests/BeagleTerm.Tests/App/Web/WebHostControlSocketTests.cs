using System.Text.RegularExpressions;
using BeagleTerm.App;
using BeagleTerm.PowerShell;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Hygiene;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The web host must never touch the GUI's control socket. Starting one unlinks and rebinds the instance's
/// socket path, and disposing even an unstarted one deletes that path and control.json — either takes bctl
/// away from the running window. With <c>ControlSocket = false</c> no ControlSocket object exists at all.
///
/// <para>
/// The router itself is not built here: a MessageRouter starts the local bridge (a real daemon). What it does
/// with the option is held structurally instead: nothing in the GUI backend dereferences
/// <c>ServiceContainer.ControlSocket</c> without a null check, outside the handler only a socket-owning router builds.
/// </para>
/// </summary>
public class WebHostControlSocketTests
{
    /// <summary>
    /// A container without a control socket makes none and writes no discovery file. Read under the test's own
    /// paths: it used to compare the developer's real control.json before and after, which any other test
    /// starting a control socket in parallel changed.
    /// </summary>
    [Fact]
    public void AContainerWithoutAControlSocket_CreatesNone_AndWritesNoDiscoveryFile()
    {
        using var paths = PrivatePaths.Create();
        using (var sm = new SessionManager())
        using (var container = new ServiceContainer(sm, TempStore.Create(), controlSocket: false, paths: paths))
        {
            Assert.Null(container.ControlSocket);
        }
        Assert.False(File.Exists(ControlSocketInfo.GetInfoPath(paths: paths)));
        Assert.Empty(Directory.GetFileSystemEntries(paths.Root));
    }

    [Fact]
    public void TheDesktopWindowsContainer_StillHasOne()
    {
        using var sm = new SessionManager();
        using var container = new ServiceContainer(sm, TempStore.Create(), paths: PrivatePaths.Scratch());
        Assert.NotNull(container.ControlSocket);
    }

    [Fact]
    public void NothingInTheGuiBackend_DereferencesTheControlSocketUnguarded()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BeagleTerm.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", "BeagleTerm"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            var lines = SourceStrippers.CSharp(File.ReadAllText(file)).Skeleton.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (Regex.IsMatch(lines[i], @"_services\.ControlSocket\.|Services\.ControlSocket\."))
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.True(offenders.Count == 0,
            "ServiceContainer.ControlSocket is null for the web host; guard it (?. / is not null):\n  " + string.Join("\n  ", offenders));
    }
}

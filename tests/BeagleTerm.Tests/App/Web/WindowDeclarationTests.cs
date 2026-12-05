using System.Text.RegularExpressions;
using BeagleTerm.App;
using BeagleTerm.Tests.Hygiene;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// How the GUI backend says "window" to a daemon: <c>window: true</c>, and <c>remote: true</c> beside it from
/// the web host. Every declaring request goes through WindowDeclaration, so none can forget where it is.
/// </summary>
public class WindowDeclarationTests
{
    [Fact]
    public void TheLocalWindow_DeclaresWindowOnly()
    {
        var p = WindowDeclaration.Local.Params();
        Assert.Equal(true, p["window"]);
        Assert.False(p.ContainsKey("remote"));
    }

    [Fact]
    public void TheWebHost_DeclaresARemoteWindow()
    {
        var p = WindowDeclaration.Remote.Params();
        Assert.Equal(true, p["window"]);
        Assert.Equal(true, p["remote"]);
        Assert.Same(WindowDeclaration.Remote, WindowDeclaration.For(remote: true));
        Assert.Same(WindowDeclaration.Local, WindowDeclaration.For(remote: false));
    }

    [Fact]
    public void Into_KeepsTheOtherArguments_AndALocalDeclarationDropsAForwardedRemote()
    {
        var args = new Dictionary<string, object?> { ["subscribe"] = true, ["remote"] = true };
        WindowDeclaration.Local.Into(args);
        Assert.Equal(true, args["subscribe"]);
        Assert.Equal(true, args["window"]);
        Assert.False(args.ContainsKey("remote"));
    }

    /// <summary>A literal window declaration anywhere in the GUI backend but WindowDeclaration is one that cannot say remote.</summary>
    [Fact]
    public void NoRequestInTheGuiBackend_DeclaresAWindowByHand()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "BeagleTerm.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var byHand = new Regex(@"\bwindow\s*=\s*true\b|\[""window""\]\s*=\s*true");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(root!.FullName, "src", "BeagleTerm"), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
            if (Path.GetFileName(file) == "WindowDeclaration.cs") continue;
            var lines = SourceStrippers.CSharp(File.ReadAllText(file)).Code.Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (byHand.IsMatch(lines[i]))
                    offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {lines[i].Trim()}");
        }
        Assert.True(offenders.Count == 0,
            "Declare a window through WindowDeclaration (Window.Into / Window.Params), so the web host says remote:\n  "
            + string.Join("\n  ", offenders));
    }
}

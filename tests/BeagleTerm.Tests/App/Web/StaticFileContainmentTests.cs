using System.Text;
using BeagleTerm.App;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>PackagedResourceServer.ResolveStaticFile: what the web host serves, and nothing outside wwwroot.</summary>
public sealed class StaticFileContainmentTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bt-static-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public StaticFileContainmentTests()
    {
        _root = Path.Combine(_dir, "wwwroot");
        Directory.CreateDirectory(Path.Combine(_root, "assets"));
        File.WriteAllText(Path.Combine(_root, "index.html"), "<html>index</html>");
        File.WriteAllText(Path.Combine(_root, "assets", "app.js"), "app");
        File.WriteAllText(Path.Combine(_dir, "secret.txt"), "secret");
        // A sibling whose name starts with the root's: the classic prefix-test escape.
        Directory.CreateDirectory(Path.Combine(_dir, "wwwroot2"));
        File.WriteAllText(Path.Combine(_dir, "wwwroot2", "x.txt"), "sibling");
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(Path.Combine(_dir, "WWWROOT"));
            File.WriteAllText(Path.Combine(_dir, "WWWROOT", "y.txt"), "case sibling");
        }
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Body(string path)
    {
        var served = PackagedResourceServer.ResolveStaticFile(_root, path);
        return served.Status == 200 ? Encoding.UTF8.GetString(served.Content) : served.Status.ToString();
    }

    [Theory]
    [InlineData("/", "<html>index</html>")]
    [InlineData("/index.html", "<html>index</html>")]
    [InlineData("/assets/app.js", "app")]
    [InlineData("/assets/../index.html", "<html>index</html>")]
    public void ServesWhatIsUnderTheRoot(string path, string body) => Assert.Equal(body, Body(path));

    [Theory]
    [InlineData("/../secret.txt")]
    [InlineData("/assets/../../secret.txt")]
    [InlineData("/../wwwroot2/x.txt")]
    [InlineData("/../WWWROOT/y.txt")]
    [InlineData("/assets")]                   // a directory is not a file
    [InlineData("/missing.js")]
    [InlineData("/..\\secret.txt")]
    [InlineData("/index.html\0.js")]
    public void RefusesEverythingElse(string path) => Assert.Equal("404", Body(path));

    [Fact]
    public void RefusesAnAbsolutePath()
    {
        var absolute = Path.Combine(_dir, "secret.txt");
        Assert.Equal("404", Body("/" + absolute.TrimStart('/')));
        Assert.Equal("404", Body("//" + absolute.TrimStart('/')));
    }

    [Fact]
    public void ARootGivenWithATrailingSeparator_ContainsTheSame()
    {
        var served = PackagedResourceServer.ResolveStaticFile(_root + Path.DirectorySeparatorChar, "/../secret.txt");
        Assert.Equal(404, served.Status);
        Assert.Equal(200, PackagedResourceServer.ResolveStaticFile(_root + Path.DirectorySeparatorChar, "/index.html").Status);
    }
}

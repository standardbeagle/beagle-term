using BeagleTerm.SessionServer.Capabilities.CodeIntel;
using Xunit;

namespace BeagleTerm.Tests.CodeIntel;

/// <summary>
/// A request's root is resolved once and every path it carries is held inside it (Security
/// requirement 1): an escape is refused before a provider is asked anything.
/// </summary>
public sealed class CodeRootTests : IDisposable
{
    private readonly TempProject _project = new();

    public void Dispose() => _project.Dispose();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("relative/dir")]
    public void Resolve_RefusesAMissingOrRelativeRoot(string? root)
        => Assert.Throws<CodeIntelRequestException>(() => CodeRoot.Resolve(root));

    [Fact]
    public void Resolve_RefusesADirectoryThatDoesNotExist()
        => Assert.Throws<CodeIntelRequestException>(() => CodeRoot.Resolve(Path.Combine(_project.Directory, "nope")));

    [Fact]
    public void Resolve_RefusesTheFilesystemRoot()
        => Assert.Throws<CodeIntelRequestException>(() => CodeRoot.Resolve(Path.GetPathRoot(_project.Directory)));

    [Fact]
    public void Resolve_StripsAPowerShellProviderPrefix()
    {
        var root = CodeRoot.Resolve("Microsoft.PowerShell.Core\\FileSystem::" + _project.Directory);
        Assert.Equal(_project.Root.Path, root.Path);
    }

    [Fact]
    public void Contain_AcceptsRootRelativeAndInsideAbsolutePaths_AsRootRelative()
    {
        Assert.Equal("src/app.py", _project.Root.Contain("src/app.py", "path"));
        Assert.Equal("src/app.py", _project.Root.Contain(Path.Combine(_project.Root.Path, "src", "app.py"), "path"));
        Assert.Equal("", _project.Root.Contain(_project.Root.Path, "path"));
        Assert.Null(_project.Root.Contain(null, "path"));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("src/../../outside")]
    public void Contain_RefusesTraversal(string path)
        => Assert.Throws<CodeIntelRequestException>(() => _project.Root.Contain(path, "path"));

    [Fact]
    public void Contain_RefusesAnAbsolutePathOutsideTheRoot()
    {
        var outside = Path.Combine(Path.GetDirectoryName(_project.Root.Path)!, "elsewhere", "x.py");
        Assert.Throws<CodeIntelRequestException>(() => _project.Root.Contain(outside, "path"));
    }

    [Fact]
    public void Contain_RefusesASiblingThatSharesTheRootsPrefix()
    {
        var sibling = _project.Root.Path + "-evil" + Path.DirectorySeparatorChar + "x.py";
        Assert.Throws<CodeIntelRequestException>(() => _project.Root.Contain(sibling, "path"));
    }

    [Fact]
    public void Contain_RefusesAPathThroughASymlinkedSegment()
    {
        var target = Directory.CreateTempSubdirectory("beagle-codeintel-target-").FullName;
        try
        {
            var link = Path.Combine(_project.Directory, "linked");
            try { Directory.CreateSymbolicLink(link, target); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return; // Windows without the symlink privilege: nothing to test.
            }
            Assert.Throws<CodeIntelRequestException>(() => _project.Root.Contain("linked/secret.txt", "path"));
        }
        finally
        {
            Directory.Delete(target, recursive: true);
        }
    }

    [Fact]
    public void Relativize_ReexpressesProviderPaths_AndDropsOnesOutsideTheRoot()
    {
        Assert.Equal("src/app.py", _project.Root.Relativize(_project.Abs("src/app.py")));
        Assert.Equal("src/app.py", _project.Root.Relativize("src/app.py"));
        Assert.Equal("", _project.Root.Relativize("."));
        Assert.Equal("", _project.Root.Relativize(_project.Abs("")));
        Assert.Null(_project.Root.Relativize("../x.py"));
        Assert.Null(_project.Root.Relativize(_project.Root.Path + "-evil/x.py"));
        Assert.Null(_project.Root.Relativize(null));
    }
}

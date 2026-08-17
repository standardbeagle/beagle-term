using System.Text;
using BeagleTerm.Utilities;
using Xunit;

// NOT `BeagleTerm.Tests.Utilities`: declaring that namespace makes the bare name `Utilities`
// resolve to it from anywhere under BeagleTerm.Tests, so sibling tests referring to
// `Utilities.ServerDeployment` stop compiling. The neighbouring file uses Deployment for the
// same reason.
namespace BeagleTerm.Tests.Sockets;

/// <summary>
/// A Unix domain socket address is a fixed-size <c>sun_path</c>. Overrunning it fails at bind()
/// with a platform errno that says nothing about length, on that machine only — so the length
/// budget has to be enforced where the path is built, not discovered in the field.
/// </summary>
public sealed class SocketPathBuilderTests : IDisposable
{
    private readonly string? _originalXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _originalXdg);
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// A realistically short runtime-dir name. Real ones are /run/user/1000 or a temp path; a
    /// 35-character GUID name is longer than anything production produces and would make even
    /// the shortened socket name overflow, testing the test rather than the code.
    /// </summary>
    private static string ShortDirName() => "bt" + Guid.NewGuid().ToString("N")[..4];

    private string UseRuntimeDir(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), name);
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", dir);
        return dir;
    }

    [Fact]
    public void ShortName_IsUsedVerbatim()
    {
        UseRuntimeDir(ShortDirName());

        var path = SocketPathBuilder.Build("session-server");

        Assert.EndsWith("session-server.sock", path);
    }

    [Fact]
    public void PathIsAlwaysWithinTheSunPathBudget()
    {
        // A session socket is named by a session id, so the name is not small — this is the real
        // production shape, not a contrived one.
        UseRuntimeDir(ShortDirName());

        var path = SocketPathBuilder.Build(Guid.NewGuid().ToString());

        Assert.True(
            Encoding.UTF8.GetByteCount(path) <= 100,
            $"socket path is {Encoding.UTF8.GetByteCount(path)} bytes: {path}");
    }

    [Fact]
    public void OverlongName_IsShortenedDeterministically()
    {
        // Determinism is the whole requirement: both ends derive the path independently, so a
        // random or truncated-with-a-counter name would break discovery rather than length.
        UseRuntimeDir(ShortDirName());
        var longName = new string('s', 200);

        var first = SocketPathBuilder.Build(longName);
        var second = SocketPathBuilder.Build(longName);

        Assert.Equal(first, second);
        Assert.True(Encoding.UTF8.GetByteCount(first) <= 100);
        Assert.DoesNotContain(longName, first, StringComparison.Ordinal);
    }

    [Fact]
    public void DistinctOverlongNames_DoNotCollide()
    {
        UseRuntimeDir(ShortDirName());

        var a = SocketPathBuilder.Build(new string('a', 200));
        var b = SocketPathBuilder.Build(new string('b', 200));

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void ImpossiblyLongDirectory_FailsWithAnActionableError()
    {
        // No name can fit, so there is nothing to shorten. Better to say so — naming the limit
        // and the directory — than to let bind() report a bare errno much later.
        var deep = Path.Combine(Path.GetTempPath(), new string('d', 60), new string('e', 60));
        Directory.CreateDirectory(deep);
        _tempDirs.Add(Path.Combine(Path.GetTempPath(), new string('d', 60)));
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", deep);

        var ex = Assert.Throws<IOException>(() => SocketPathBuilder.Build("session-server"));

        Assert.Contains("too long", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("XDG_RUNTIME_DIR", ex.Message, StringComparison.Ordinal);
    }
}

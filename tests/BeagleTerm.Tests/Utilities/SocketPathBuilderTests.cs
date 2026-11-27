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
// Same collection as the discovery tests: both mutate XDG_RUNTIME_DIR (and this one
// BEAGLETERM_INSTANCE), which are process-wide, so they must not run in parallel with each other.
[Collection("LocalServerDiscoveryNamespace")]
public sealed class SocketPathBuilderTests : IDisposable
{
    private readonly string? _originalXdg = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
    private readonly string? _originalInstance = Environment.GetEnvironmentVariable(BeagleTermPaths.InstanceVariable);
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _originalXdg);
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, _originalInstance);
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

    /// <summary>
    /// Instance isolation is "both halves or neither" (see BeagleTermPaths), and the socket half
    /// used to be missing on any host with XDG_RUNTIME_DIR set: only the temp fallback applied
    /// the instance suffix, so two named instances on Linux shared one socket directory — and
    /// therefore one daemon.
    /// </summary>
    [Fact]
    public void NamedInstance_GetsItsOwnDirectoryUnderXdgRuntimeDir()
    {
        var runtime = UseRuntimeDir(ShortDirName());
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, "e2e");

        var named = SocketPathBuilder.Build("session-server");

        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, null);
        var shared = SocketPathBuilder.Build("session-server");

        Assert.Equal(Path.Combine(runtime, "beagle-term-e2e", "session-server.sock"), named);
        Assert.Equal(Path.Combine(runtime, "beagle-term", "session-server.sock"), shared);
        Assert.NotEqual(named, shared);
    }

    [Fact]
    public void InstanceSuffix_IsAppliedTheSameWayInBothBranches()
    {
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, "work");

        UseRuntimeDir(ShortDirName());
        var underXdg = Path.GetFileName(Path.GetDirectoryName(SocketPathBuilder.Build("x"))!);

        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", null);
        var underTemp = Path.GetFileName(Path.GetDirectoryName(SocketPathBuilder.Build("x"))!);

        Assert.Equal("-work", SocketPathBuilder.InstanceSuffix());
        Assert.EndsWith("-work", underXdg);
        Assert.EndsWith("-work", underTemp);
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
    public void LongInstanceName_CompactsItsDirectoryRatherThanFailing()
    {
        // A 24-character instance name under a 50-byte runtime dir: the full suffix leaves no
        // room even for the digest-named socket, the compacted one does. This is the Windows CI
        // runner's shape (long profile temp path + a maximum-length instance name).
        var padding = 50 - Path.GetTempPath().Length;
        Assert.True(padding > 0, "temp path too long for this test's fixed budget");
        UseRuntimeDir(new string('r', padding));
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, new string('x', 24));

        var first = SocketPathBuilder.Build("session-server");
        var second = SocketPathBuilder.Build("session-server");

        Assert.Equal(first, second);
        Assert.True(Encoding.UTF8.GetByteCount(first) <= 100, $"{Encoding.UTF8.GetByteCount(first)} bytes: {first}");
        Assert.DoesNotContain(new string('x', 24), first, StringComparison.Ordinal);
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

        var ex = Assert.Throws<SocketPathTooLongException>(() => SocketPathBuilder.Build("session-server"));

        Assert.Contains("too long", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BEAGLE_RUNTIME_DIR", ex.Message, StringComparison.Ordinal);
        Assert.False(ex.Configured);
    }
}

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
    private readonly TestTempDir _dir = TestTempDir.Create("socketpath");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _originalXdg);
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, _originalInstance);
        _dir.Dispose();
    }

    /// <summary>
    /// A realistically short runtime directory. Real ones are /run/user/1000 or a temp path. The rule
    /// is a pure function of its inputs (<see cref="SocketPathBuilder.SocketInputs"/>), so the cases
    /// below name their directories outright: none is created, and none depends on how long the
    /// temp directory of the machine running them is (which is what used to fail them on a runner
    /// with a long TMPDIR).
    /// </summary>
    private static string ShortDir() => "/run/bt" + Guid.NewGuid().ToString("N")[..4];

    private static SocketPathBuilder.SocketInputs Xdg(string dir, string instance = BeagleTermPaths.DefaultInstance)
        => new(null, dir, "/var/t", "u", instance);

    [Fact]
    public void ShortName_IsUsedVerbatim()
    {
        var path = SocketPathBuilder.Build("session-server", Xdg(ShortDir()));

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
        var runtime = ShortDir();

        var named = SocketPathBuilder.Build("session-server", Xdg(runtime, "e2e"));
        var shared = SocketPathBuilder.Build("session-server", Xdg(runtime));

        Assert.Equal(Path.Combine(runtime, "beagle-term-e2e", "session-server.sock"), named);
        Assert.Equal(Path.Combine(runtime, "beagle-term", "session-server.sock"), shared);
        Assert.NotEqual(named, shared);
    }

    [Fact]
    public void InstanceSuffix_IsAppliedTheSameWayInBothBranches()
    {
        var underXdg = Path.GetFileName(Path.GetDirectoryName(SocketPathBuilder.Build("x", Xdg(ShortDir(), "work")))!);
        var underTemp = Path.GetFileName(Path.GetDirectoryName(
            SocketPathBuilder.Build("x", new SocketPathBuilder.SocketInputs(null, null, "/var/t", "u", "work")))!);

        Assert.Equal("-work", SocketPathBuilder.InstanceSuffixFor("work"));
        Assert.EndsWith("-work", underXdg);
        Assert.EndsWith("-work", underTemp);
    }

    /// <summary>The process's own inputs come from its environment: XDG_RUNTIME_DIR when it exists, and the instance.</summary>
    [Fact]
    public void CurrentInputs_ReadTheEnvironment()
    {
        var runtime = _dir.Directory("xdg");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", runtime);
        Environment.SetEnvironmentVariable(BeagleTermPaths.InstanceVariable, "work");

        var inputs = SocketPathBuilder.CurrentInputs(PathSettings.Current);
        Assert.Equal(runtime, inputs.XdgRuntimeDir);
        Assert.Equal("work", inputs.Instance);
        Assert.Equal("-work", SocketPathBuilder.InstanceSuffix());

        // A variable naming a directory that is not there is no runtime directory at all.
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _dir.File("missing"));
        Assert.Null(SocketPathBuilder.CurrentInputs(PathSettings.Current).XdgRuntimeDir);
    }

    [Fact]
    public void PathIsAlwaysWithinTheSunPathBudget()
    {
        // A session socket is named by a session id, so the name is not small — this is the real
        // production shape, not a contrived one.
        var path = SocketPathBuilder.Build(Guid.NewGuid().ToString(), Xdg(ShortDir()));

        Assert.True(
            Encoding.UTF8.GetByteCount(path) <= 100,
            $"socket path is {Encoding.UTF8.GetByteCount(path)} bytes: {path}");
    }

    [Fact]
    public void OverlongName_IsShortenedDeterministically()
    {
        // Determinism is the whole requirement: both ends derive the path independently, so a
        // random or truncated-with-a-counter name would break discovery rather than length.
        var inputs = Xdg(ShortDir());
        var longName = new string('s', 200);

        var first = SocketPathBuilder.Build(longName, inputs);
        var second = SocketPathBuilder.Build(longName, inputs);

        Assert.Equal(first, second);
        Assert.True(Encoding.UTF8.GetByteCount(first) <= 100);
        Assert.DoesNotContain(longName, first, StringComparison.Ordinal);
    }

    [Fact]
    public void DistinctOverlongNames_DoNotCollide()
    {
        var inputs = Xdg(ShortDir());

        var a = SocketPathBuilder.Build(new string('a', 200), inputs);
        var b = SocketPathBuilder.Build(new string('b', 200), inputs);

        Assert.NotEqual(a, b);
    }

    [Fact]
    public void LongInstanceName_CompactsItsDirectoryRatherThanFailing()
    {
        // A 24-character instance name under a 50-byte runtime dir: the full suffix leaves no
        // room even for the digest-named socket, the compacted one does. This is the Windows CI
        // runner's shape (long profile temp path + a maximum-length instance name). The 50 bytes
        // are named outright: computing them from this machine's temp path failed wherever that
        // was already 50 bytes long.
        var inputs = Xdg("/" + new string('r', 49), new string('x', 24));

        var first = SocketPathBuilder.Build("session-server", inputs);
        var second = SocketPathBuilder.Build("session-server", inputs);

        Assert.Equal(first, second);
        Assert.True(Encoding.UTF8.GetByteCount(first) <= 100, $"{Encoding.UTF8.GetByteCount(first)} bytes: {first}");
        Assert.DoesNotContain(new string('x', 24), first, StringComparison.Ordinal);
    }

    [Fact]
    public void ImpossiblyLongDirectory_FailsWithAnActionableError()
    {
        // No name can fit, so there is nothing to shorten. Better to say so — naming the limit
        // and the directory — than to let bind() report a bare errno much later.
        var deep = Path.Combine("/" + new string('d', 60), new string('e', 60));

        var ex = Assert.Throws<SocketPathTooLongException>(() => SocketPathBuilder.Build("session-server", Xdg(deep)));

        Assert.Contains("too long", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("BEAGLE_RUNTIME_DIR", ex.Message, StringComparison.Ordinal);
        Assert.False(ex.Configured);
    }
}

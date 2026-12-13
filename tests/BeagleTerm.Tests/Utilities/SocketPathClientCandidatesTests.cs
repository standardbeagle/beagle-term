using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sockets;

/// <summary>
/// A client looks for a daemon where it IS, not only where one starting now would bind. The daemon
/// decides once, at its start, and the XDG runtime directory can appear after it: WSL exports
/// <c>XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir</c> before WSLg has mounted it. A daemon started on a
/// freshly booted distro bound the temp directory, and the <c>--attach</c> relay started a second
/// later, with the directory now there, said "Socket not found" under it.
/// Pure: inputs are given, never read from this process's environment.
/// </summary>
public sealed class SocketPathClientCandidatesTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("btc").FullName;

    private SocketPathBuilder.SocketInputs Inputs(string? xdg) =>
        new(null, xdg, Path.Combine(_root, "tmp"), "u", "e2e");

    [Fact]
    public void WithAnXdgDirectory_TheTempDirectoryAnswerIsTheFallback()
    {
        var xdg = Path.Combine(_root, "xdg");
        var candidates = SocketPathBuilder.ClientCandidates("session-server", Inputs(xdg));

        Assert.Equal(
            [
                Path.Combine(xdg, "beagle-term-e2e", "session-server.sock"),
                Path.Combine(_root, "tmp", "beagle-term-u-e2e", "session-server.sock"),
            ],
            candidates);
    }

    [Fact]
    public void WithoutOne_ThereIsNothingToFallBackTo()
        => Assert.Single(SocketPathBuilder.ClientCandidates("session-server", Inputs(null)));

    [Fact]
    public void AConfiguredRuntimeRoot_IsNeverFallenBackFrom()
        => Assert.Single(SocketPathBuilder.ClientCandidates("session-server",
            new SocketPathBuilder.SocketInputs(Path.Combine(_root, "rt"), Path.Combine(_root, "xdg"), "/tmp", "u", "e2e")));

    [Fact]
    public void ForClient_TakesTheDaemonThatBoundBeforeTheXdgDirectoryExisted()
    {
        var xdg = Directory.CreateDirectory(Path.Combine(_root, "xdg")).FullName;
        var bound = Path.Combine(_root, "tmp", "beagle-term-u-e2e", "session-server.sock");
        Directory.CreateDirectory(Path.GetDirectoryName(bound)!);
        File.WriteAllText(bound, ""); // what a client tests is existence

        Assert.Equal(bound, SocketPathBuilder.ForClient("session-server", Inputs(xdg)));
    }

    [Fact]
    public void ForClient_PrefersTheXdgSocket_AndNamesItWhenNothingIsThere()
    {
        var xdg = Directory.CreateDirectory(Path.Combine(_root, "xdg")).FullName;
        var primary = Path.Combine(xdg, "beagle-term-e2e", "session-server.sock");
        Assert.Equal(primary, SocketPathBuilder.ForClient("session-server", Inputs(xdg)));

        var temp = Path.Combine(_root, "tmp", "beagle-term-u-e2e", "session-server.sock");
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        File.WriteAllText(temp, "");
        Directory.CreateDirectory(Path.GetDirectoryName(primary)!);
        File.WriteAllText(primary, "");
        Assert.Equal(primary, SocketPathBuilder.ForClient("session-server", Inputs(xdg)));
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }
}

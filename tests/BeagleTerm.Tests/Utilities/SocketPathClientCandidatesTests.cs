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
    private readonly ShortSocketDir _rootTmp = ShortSocketDir.Create("btc");
    private string _root => _rootTmp.Path;

    private SocketPathBuilder.SocketInputs Inputs(string? xdg) =>
        new(null, xdg, Path.Combine(_root, "tmp"), "u", "e2e");

    /// <summary>The pure cases name short directories outright, so their natural names fit wherever they run.</summary>
    private static SocketPathBuilder.SocketInputs NamedInputs(string? xdg) =>
        new(null, xdg, "/var/btc/tmp", "u", "e2e");

    [Fact]
    public void WithAnXdgDirectory_TheTempDirectoryAnswerIsTheFallback()
    {
        const string xdg = "/run/btc/xdg";
        var candidates = SocketPathBuilder.ClientCandidates("session-server", NamedInputs(xdg));

        Assert.Equal(
            [
                Path.Combine(xdg, "beagle-term-e2e", "session-server.sock"),
                Path.Combine("/var/btc/tmp", "beagle-term-u-e2e", "session-server.sock"),
            ],
            candidates);
    }

    [Fact]
    public void WithoutOne_ThereIsNothingToFallBackTo()
        => Assert.Single(SocketPathBuilder.ClientCandidates("session-server", NamedInputs(null)));

    [Fact]
    public void AConfiguredRuntimeRoot_IsNeverFallenBackFrom()
        => Assert.Single(SocketPathBuilder.ClientCandidates("session-server",
            new SocketPathBuilder.SocketInputs("/run/btc/rt", "/run/btc/xdg", "/var/btc/tmp", "u", "e2e")));

    [Fact]
    public void ForClient_TakesTheDaemonThatBoundBeforeTheXdgDirectoryExisted()
    {
        var xdg = Directory.CreateDirectory(Path.Combine(_root, "xdg")).FullName;
        // Where a daemon started before the XDG directory existed bound: the temp-directory answer, by
        // the rule itself, so a long temp path on this machine takes the same fallback on both sides.
        var bound = SocketPathBuilder.Build("session-server", Inputs(null));
        Directory.CreateDirectory(Path.GetDirectoryName(bound)!);
        File.WriteAllText(bound, ""); // what a client tests is existence

        Assert.Equal(bound, SocketPathBuilder.ForClient("session-server", Inputs(xdg)));
    }

    [Fact]
    public void ForClient_PrefersTheXdgSocket_AndNamesItWhenNothingIsThere()
    {
        var xdg = Directory.CreateDirectory(Path.Combine(_root, "xdg")).FullName;
        var primary = SocketPathBuilder.Build("session-server", Inputs(xdg));
        Assert.StartsWith(xdg, primary, StringComparison.Ordinal);
        Assert.Equal(primary, SocketPathBuilder.ForClient("session-server", Inputs(xdg)));

        var temp = SocketPathBuilder.Build("session-server", Inputs(null));
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        File.WriteAllText(temp, "");
        Directory.CreateDirectory(Path.GetDirectoryName(primary)!);
        File.WriteAllText(primary, "");
        Assert.Equal(primary, SocketPathBuilder.ForClient("session-server", Inputs(xdg)));
    }

    public void Dispose()
    {
        _rootTmp.Dispose();
    }
}

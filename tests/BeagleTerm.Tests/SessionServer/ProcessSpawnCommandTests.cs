using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>process.spawn</c> with no command runs the host's default shell. Bare <c>/x</c> and bare
/// <c>/tile</c> send an EMPTY command rather than omitting it, so blank has to mean the same as
/// missing — otherwise the daemon tries to exec "".
/// </summary>
public sealed class ProcessSpawnCommandTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BlankOrMissing_IsTheDefaultShell(string? requested)
        => Assert.Equal(ShellResolver.GetDefaultShell(), ProcessRpcHandler.ResolveSpawnCommand(requested));

    [Fact]
    public void ANamedCommand_IsKept()
        => Assert.Equal("htop", ProcessRpcHandler.ResolveSpawnCommand("htop"));
}

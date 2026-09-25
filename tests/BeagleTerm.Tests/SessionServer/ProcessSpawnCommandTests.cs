using BeagleTerm.SessionServer;
using BeagleTerm.Utilities;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>process.spawn</c> with no command runs the host's default shell. Bare <c>/x</c> and bare
/// <c>/tile</c> send an EMPTY command rather than omitting it, so for a PTY blank has to mean the
/// same as missing — otherwise the daemon tries to exec "".
///
/// A pipes spawn (<c>usePty:false</c>, the <c>/claude</c> line protocol) is not a terminal: a
/// default shell on a pipe is never what its caller meant, so a blank command there keeps
/// failing the way it always did instead of silently starting a shell nobody reads.
/// </summary>
public sealed class ProcessSpawnCommandTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Pty_BlankOrMissing_IsTheDefaultShell(string? requested)
        => Assert.Equal(ShellResolver.GetDefaultShell(), ProcessRpcHandler.ResolveSpawnCommand(requested, usePty: true));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Pipes_Blank_IsPassedThroughUnchanged_SoTheSpawnFailsAsBefore(string requested)
        => Assert.Equal(requested, ProcessRpcHandler.ResolveSpawnCommand(requested, usePty: false));

    [Fact]
    public void Pipes_Missing_IsStillTheDefaultShell_AsBefore()
        => Assert.Equal(ShellResolver.GetDefaultShell(), ProcessRpcHandler.ResolveSpawnCommand(null, usePty: false));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANamedCommand_IsKept(bool usePty)
        => Assert.Equal("htop", ProcessRpcHandler.ResolveSpawnCommand("htop", usePty));
}

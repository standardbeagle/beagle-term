using Xunit;

namespace BeagleTerm.Tests;

/// <summary>
/// All SSH fixture tests share one Docker SSH host and its workspace-server daemon.
/// Some of them deliberately kill or restart that daemon
/// (<see cref="Integration.SshBridgeDisconnectTests"/>), so running them in parallel
/// disconnects whichever sibling is mid-request — which is how
/// <c>SshFilesystemTests.ListManyFiles_ReturnsAll</c> failed with "Session bridge
/// disconnected" while passing in isolation. Serialize the whole fixture.
/// </summary>
[CollectionDefinition("SshFixture", DisableParallelization = true)]
public class SshFixtureCollection
{
}

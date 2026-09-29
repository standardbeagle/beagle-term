using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Classes that repoint the socket namespace — <c>XDG_RUNTIME_DIR</c>, <c>UID</c>,
/// <c>BEAGLETERM_INSTANCE</c> — or build sockets inside it.
///
/// <para>The <c>[Collection("LocalServerDiscoveryNamespace")]</c> attribute existed for a long
/// time with NO definition. xUnit then makes an implicit collection, which is serial only with
/// itself and parallel with everything else. <c>SocketPathBuilderTests</c> set
/// <c>XDG_RUNTIME_DIR</c> to a temp directory and recursively deleted it on dispose while other
/// collections were building sockets under it: <c>TerminalSocketTests.DisposeAsync_DeletesSocketFile</c>
/// and <c>EventBridgeDisposeTests</c> failed on a socket directory only that test writes, and
/// daemon tests hit <c>SocketInUseException</c> through <c>BeagleTermPaths.InstanceVariable</c>.
/// <c>DisableParallelization</c> runs this collection alone, after the parallel ones.</para>
/// </summary>
[CollectionDefinition("LocalServerDiscoveryNamespace", DisableParallelization = true)]
public class LocalServerDiscoveryNamespaceCollection
{
}

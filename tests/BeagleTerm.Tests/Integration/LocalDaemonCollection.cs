using Xunit;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// The collection for tests that spawn a REAL local SessionServer daemon via
/// <c>LocalSessionBridge.TryCreateAsync</c>.
///
/// <para>
/// <b>Parallelization is off because the isolation is an environment variable.</b> Each test moves
/// the process into its own instance (<see cref="LocalDaemonInstanceScope"/>), and
/// <c>BeagleTermPaths.InstanceName</c> reads <c>BEAGLETERM_INSTANCE</c> on every access — so a
/// collection running concurrently would resolve ITS database and socket namespace through this
/// test's instance name. xunit runs a collection marked <c>DisableParallelization</c> on its own,
/// which is what makes the variable safe to set at all.
/// </para>
///
/// <para>
/// The members previously sat elsewhere: <c>LocalSessionBridgeStartupTests</c> was in
/// <c>IntegrationServer</c> (whose <c>SharedSessionServerFixture</c> it never used — it spawns the
/// real subprocess, which is the point of it) and <c>LocalDaemonReconnectTests</c> declared no
/// collection at all, so it ran in parallel with everything.
/// </para>
/// </summary>
[CollectionDefinition("LocalDaemon", DisableParallelization = true)]
public class LocalDaemonCollection
{
}

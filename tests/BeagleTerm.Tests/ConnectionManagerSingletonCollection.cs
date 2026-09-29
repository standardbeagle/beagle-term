using Xunit;

namespace BeagleTerm.Tests;

/// <summary>
/// Classes whose outcome depends on the state of a static connection-manager singleton
/// (<c>WorkspaceConnectionManager.Default</c>, <c>WslConnectionManager.Default</c>) — its
/// subscriber list, its connection table. Every EventBridge / WorkspaceMessageHandler any other
/// test wires subscribes to the same instance, so a count taken in a parallel collection is a count
/// of whatever else happened to be running. <c>DisableParallelization</c> runs this collection
/// alone. Enforced by <c>TestHygieneInvariantTests.R5</c>; see <c>.claude/rules/test-hygiene.md</c>.
/// </summary>
[CollectionDefinition("ConnectionManagerSingleton", DisableParallelization = true)]
public class ConnectionManagerSingletonCollection
{
}

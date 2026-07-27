using Xunit;

namespace BeagleTerm.Tests.Terminal;

/// <summary>
/// Serializes test classes that redirect <c>XDG_STATE_HOME</c>.
///
/// <c>ControlSocketInfo.GetInfoPath()</c> resolves that variable on every call, and environment
/// variables are PROCESS-global — so two classes pointing it at their own temp directory
/// concurrently will read each other's redirect and assert against the wrong file. Membership in
/// this DisableParallelization collection means at most one such class runs at a time, while the
/// rest of the suite still parallelizes.
///
/// Same shape as <c>PsRunspaceSerialCollection</c>: the isolation problem is a process-global the
/// test must mutate, not shared state between the tests themselves.
/// </summary>
[CollectionDefinition("ControlDiscoverySerial", DisableParallelization = true)]
public class ControlDiscoverySerialCollection { }

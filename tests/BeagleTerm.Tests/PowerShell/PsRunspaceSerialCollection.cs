using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Serializes test classes that create real <c>PowerShellHost</c> runspaces in the fast gate.
///
/// Opening a PowerShell SDK runspace is thread- and resource-hungry, and the SDK keeps
/// process-global state (PSHOME, runspace pools). When several runspace-creating classes run
/// concurrently under full-suite parallelism the pool starves and a legitimate host creation
/// can throw — surfacing as a flaky failure (classically PsBashRcTests) even though each test
/// is otherwise well isolated. Membership in this DisableParallelization collection means at
/// most ONE such class runs at a time, while the rest of the suite still parallelizes.
///
/// Runspace-heavy classes that are already <c>[Trait("Category","Integration")]</c> (and thus
/// excluded from the fast gate) don't need this; it targets the runspace creators that DO run
/// in the gate.
/// </summary>
[CollectionDefinition("PsRunspaceSerial", DisableParallelization = true)]
public class PsRunspaceSerialCollection { }

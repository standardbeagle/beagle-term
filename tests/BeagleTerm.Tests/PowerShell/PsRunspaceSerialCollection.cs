using Xunit;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// Serializes test classes that create real <c>PowerShellHost</c> runspaces in the fast gate.
///
/// Opening a PowerShell SDK runspace is thread- and resource-hungry, and the SDK keeps
/// process-global state (PSHOME, runspace pools). When several runspace-creating classes run
/// concurrently under full-suite parallelism the pool starves and a legitimate host creation
/// can throw — surfacing as a flaky failure (classically PsBashRcTests) even though each test
/// is otherwise well isolated. Membership in this collection means at most ONE such class runs
/// at a time, while the rest of the suite still parallelizes beside it.
///
/// <para>
/// A plain collection, NOT <c>DisableParallelization</c>: serial with itself is all the
/// runspace concern needs. As a DisableParallelization collection it also ran after every
/// parallel collection, alone, adding ~21s of single-threaded tail to every gate. Tests in here
/// therefore must not assert an elapsed-time upper bound (test-hygiene R3) — those live in
/// <c>TimingSensitive</c> (<c>PowerShellHostLatencyTests</c>, <c>CompletionCancellationTests</c>).
/// </para>
///
/// Runspace-heavy classes that are already <c>[Trait("Category","Integration")]</c> (and thus
/// excluded from the fast gate) don't need this; it targets the runspace creators that DO run
/// in the gate.
/// </summary>
[CollectionDefinition("PsRunspaceSerial")]
public class PsRunspaceSerialCollection { }

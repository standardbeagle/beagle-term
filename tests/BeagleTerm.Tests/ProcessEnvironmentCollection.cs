using Xunit;

namespace BeagleTerm.Tests;

/// <summary>
/// Classes that set a process-wide environment variable (PATH, SHELL, BEAGLE_MAX_CLIENTS,
/// BEAGLE_HISTORY_FILE, ...) and read it back through the code under test. The environment is
/// shared by every collection xUnit runs in parallel, so a class that sets a variable in one
/// collection changes what code in another collection sees mid-test, and restores it under that
/// code's feet. <c>DisableParallelization</c> runs this collection alone, after the parallel ones.
/// Enforced by <c>TestHygieneInvariantTests.R1</c>; see <c>.claude/rules/test-hygiene.md</c>.
/// </summary>
[CollectionDefinition("ProcessEnvironment", DisableParallelization = true)]
public class ProcessEnvironmentCollection
{
}

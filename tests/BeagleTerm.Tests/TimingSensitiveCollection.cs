using Xunit;

namespace BeagleTerm.Tests;

/// <summary>
/// Collection for tests that are timing-sensitive and must not run in parallel
/// with other test collections. These tests use Task.Delay or regex timeouts
/// that fail under CPU scheduler starvation from high test parallelism.
/// </summary>
[CollectionDefinition("TimingSensitive", DisableParallelization = true)]
public class TimingSensitiveCollection
{
}

using BeagleTerm.PowerShell;

namespace BeagleTerm.Tests.PowerShell;

/// <summary>
/// One <see cref="PowerShellHost"/> for every test in a class (<c>IClassFixture</c>; each class gets
/// its own instance). xUnit constructs a test class per test, so a host field built a complete
/// runspace — ISS, runspace open, service injection, the ps-bash module import — for every test.
/// Tests within one class run one at a time, so sharing is safe for tests that neither read state
/// an earlier test could have left behind nor leave the runspace unusable; a test that does either
/// keeps its own host (see each class for which do, and why).
///
/// <para>
/// <c>noPsBashProfile</c>: the developer's own <c>~/.psbashrc</c> is not what these tests are
/// about, and sourcing it made a test's runspace depend on whose machine ran it (CI has none).
/// <c>PsBashRcTests</c> is where rc sourcing is proven.
/// </para>
/// </summary>
public sealed class SharedPowerShellHostFixture : IDisposable
{
    public PowerShellHost Host { get; } = new("SharedTestHost", noPsBashProfile: true);

    public void Dispose() => Host.Dispose();
}

using System.Diagnostics;
using System.Management.Automation.Runspaces;
using BeagleTerm.PowerShell;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// Attributes local-session startup cost to a stage, so "startup feels slow" becomes a number
/// against a name.
///
/// <para>
/// It exists because the code's own account of where the time goes had drifted from reality.
/// <c>LocalSessionBridge</c> comments the daemon spawn as "usually the dominant local stage";
/// measured, that spawn is ~150 ms while bringing up the PowerShell host every local session
/// needs is ~3 s cold. Optimising the stage the comment named would have bought nothing.
/// </para>
/// <para>
/// The important shape: nearly all of it is ONE-TIME PER DAEMON PROCESS (SDK assembly load, JIT,
/// the first runspace open), not per session. A second session on a live daemon costs a fraction
/// of the first. Under the tmux model the daemon persists, so the user pays this on the first
/// session after a daemon start and not again — which is also why it feels worse right after a
/// full shutdown.
/// </para>
/// <para>
/// Reported, never asserted. A timing threshold in the fast gate is a flake generator on a loaded
/// CI box, and the value here is the BREAKDOWN, not a pass/fail. Run it explicitly:
/// </para>
/// <code>
/// dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~LocalStartupCostProbe" \
///   -l "console;verbosity=detailed"
/// </code>
/// </summary>
[Trait("Category", "Perf")]
[Collection("ProcessEnvironment")] // sets PSHOME
public class LocalStartupCostProbe
{
    private readonly ITestOutputHelper _out;

    public LocalStartupCostProbe(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// One test, measured in order, because every "cold" number here is only cold once per
    /// process — splitting these across facts would let xunit's ordering decide the results.
    /// </summary>
    [Fact]
    public void LocalStartup_CostBreakdown()
    {
        // PSHOME must point at the assembly directory before any SDK call, or the SDK resolves a
        // different PowerShell install and the number measured is not the one the app pays.
        Environment.SetEnvironmentVariable("PSHOME", AppContext.BaseDirectory);

        // --- raw SDK, before any Beagle code -------------------------------------------------
        var issCold = Time(() => InitialSessionState.CreateDefault());
        var issWarm = Time(() => InitialSessionState.CreateDefault());

        // CreateDefault2 loads only Microsoft.PowerShell.Core rather than every default snap-in.
        // Measured alongside because it is the one candidate optimisation that needs no design
        // change — only a decision about whether anything relies on the wider default set.
        var iss2Cold = Time(() => InitialSessionState.CreateDefault2());

        var runspaceCold = Time(() =>
        {
            using var rs = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault());
            rs.Open();
        });
        var runspaceWarm = Time(() =>
        {
            using var rs = RunspaceFactory.CreateRunspace(InitialSessionState.CreateDefault());
            rs.Open();
        });

        // --- the thing a session actually constructs -----------------------------------------
        var hostCold = Time(() => new PowerShellHost().Dispose());
        var hostWarm = Time(() => new PowerShellHost().Dispose());
        var hostNoRc = Time(() => new PowerShellHost(noPsBashProfile: true).Dispose());

        _out.WriteLine("--- raw PowerShell SDK ---");
        _out.WriteLine($"InitialSessionState.CreateDefault()   cold : {issCold,6} ms");
        _out.WriteLine($"InitialSessionState.CreateDefault()   warm : {issWarm,6} ms");
        _out.WriteLine($"InitialSessionState.CreateDefault2()  cold : {iss2Cold,6} ms");
        _out.WriteLine($"CreateRunspace + Open()               cold : {runspaceCold,6} ms");
        _out.WriteLine($"CreateRunspace + Open()               warm : {runspaceWarm,6} ms");
        _out.WriteLine("--- BeagleTerm PowerShellHost ---");
        _out.WriteLine($"PowerShellHost ctor                   cold : {hostCold,6} ms");
        _out.WriteLine($"PowerShellHost ctor                   warm : {hostWarm,6} ms");
        _out.WriteLine($"PowerShellHost ctor, no ~/.psbashrc        : {hostNoRc,6} ms");
        _out.WriteLine("--- attribution ---");
        _out.WriteLine($"one-time per daemon process                : {hostCold - hostWarm,6} ms");
        _out.WriteLine($"per additional session                     : {hostWarm,6} ms");
        _out.WriteLine($"  of which ~/.psbashrc                     : {hostWarm - hostNoRc,6} ms");

        // Guards only against a total failure to construct — deliberately not a budget.
        Assert.True(hostCold > 0);
        Assert.True(hostWarm > 0);
    }

    private static long Time(Action action)
    {
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        return sw.ElapsedMilliseconds;
    }
}

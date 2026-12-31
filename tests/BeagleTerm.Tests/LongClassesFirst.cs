using Xunit;
using Xunit.Abstractions;

[assembly: TestCollectionOrderer("BeagleTerm.Tests." + nameof(BeagleTerm.Tests.LongClassesFirst), "BeagleTerm.Tests")]

namespace BeagleTerm.Tests;

/// <summary>
/// Starts the classes that take longest before the others. A class runs its tests one after another, and xUnit starts the
/// classes in a random order: a class of 25 s that came last ran on alone, 14 s after everything else had ended, a different
/// one in each run. Started first, it runs beside the short ones.
///
/// <para>
/// Listed is what took 4 s or more in a gate (<c>pwsh scripts/test-timings.ps1</c>, "slowest groups"), longest first. The
/// list only orders: a class that is missing here still runs, and one that has become short does no harm. The collections
/// that run alone come after all of these, whatever the order.
/// </para>
/// </summary>
public sealed class LongClassesFirst : ITestCollectionOrderer
{
    private static readonly List<string> Longest =
    [.. new[]
    {
        typeof(Prompts.PromptAnswerTests),
        typeof(Messaging.MessageRpcTests),
        typeof(Services.GitHistoryApplyServiceTests),
        typeof(Sessions.LastOutputDeliveredTests),
        typeof(Services.GitHistoryPreviewServiceTests),
        typeof(Capabilities.GitRpcHandlerTests),
        typeof(Sessions.TerminalSessionLinuxTests),
        typeof(Sessions.AnswerMailTests),
        typeof(Backlog.BacklogMainTests),
        typeof(Pty.BridgeTornWriteTests),
        typeof(ProcessExit.ProcessExitCodeTests),
        typeof(Services.HistoryChangesTests),
        typeof(Pty.OlderServerNoticeTests),
        typeof(Services.GitHistoryStackTests),
        typeof(Sessions.DesktopStoreStartTests),
        typeof(Store.SessionStoreOpenerTests),
        typeof(Tbl.TblModuleTests),
        typeof(Secrets.SecretBackupServiceTests),
        typeof(Pty.DaemonStartScriptShellTests.IgnoresTerm),
        typeof(Surfaces.SurfaceRpcTests),
        typeof(PowerShell.ProcessTests.ProcessServiceTests),
        typeof(Services.ProcessRunnerSecurityTests.Parallel),
        typeof(Pty.LocalSessionBridgeManagerReconnectTests),
        typeof(Sessions.ShelllessSuspendTests),
        typeof(Pty.DaemonStartScriptShellTests.NeverBinds),
    }.Select(type => "Test collection for " + type.FullName)]; // xUnit's name for the collection of a class without one

    /// <summary>The others stay in xUnit's own order, by an id that is new in each run.</summary>
    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        testCollections.OrderBy(c => Longest.IndexOf(c.DisplayName) is var place and >= 0 ? place : Longest.Count)
            .ThenBy(c => c.UniqueID);
}

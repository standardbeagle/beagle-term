using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <c>sm:disconnect</c> carries only WHICH process the page is ending (<c>ending</c>); what that
/// names is read here from the desktop's layout record by the one rule the daemon's own shutdown
/// uses (<see cref="DesktopStopNames.NamedForProcess"/>). The page used to keep its own copy
/// (<c>namedForEnd</c>). The daemon then decides what a stop ends (SessionManagerStopRule); nothing
/// here ever sends <c>allProcesses</c>.
/// </summary>
public sealed class SmHandlerNamedProcessIdsTests
{
    private static JsonElement Payload(object value) => JsonSerializer.SerializeToElement(value);

    private static ProcessSnapshot Row(string id, string type, string? sessionKey = null, string? daemonProcessId = null) =>
        new(id, id, type, null, null, "local", null, null, "running", true, 0,
            DaemonProcessId: daemonProcessId, SessionKey: sessionKey);

    private static DesktopSnapshot Desktop(ProcessSnapshot[] processes, params AttachmentSnapshot[] attachments) =>
        new("d1", "D", 0, true, null, DateTime.UtcNow, processes) { Attachments = attachments };

    private static AttachmentSnapshot Inline(string id, string owner, string kind = "pty") =>
        new(id, kind, owner, "htop", null, null);

    [Fact]
    public void ReadsTheFacts_AndRejectsWhatIsNotOne()
    {
        var e = SmHandler.ReadEnding(Payload(new
        {
            ending = new { desktopId = "d1", processId = "tab-1", type = "powershell", sessionKey = (string?)null, daemonProcessId = 7 }
        }));
        Assert.Equal(new SmHandler.EndingProcess("tab-1", "d1", "powershell", null, null), e);

        Assert.Null(SmHandler.ReadEnding(Payload(new { sessionManagerId = "sm" })));
        Assert.Null(SmHandler.ReadEnding(Payload(new { ending = "tab-1" })));
        Assert.Null(SmHandler.ReadEnding(Payload(new { ending = new { processId = "" } })));
        Assert.Null(SmHandler.ReadEnding(Payload(new { ending = new { processId = new string('x', 513) } })));
        // The old list is no longer read: a page cannot name ids for the manager.
        Assert.Null(SmHandler.ReadEnding(Payload(new { processIds = new[] { "tab-1" }, allProcesses = true })));
    }

    [Fact]
    public void APowerShellTab_NamesItsShell_AndTheInlineTerminalsRecordedAsItsOwn()
    {
        var desktop = Desktop([Row("tab", "powershell"), Row("other", "powershell")],
            Inline("inline-1", "tab"), Inline("claude-1", "tab", "claude"), Inline("inline-other", "other"),
            new AttachmentSnapshot("chat", "acp", "tab", null, null, null));

        var named = SmHandler.NamedForEnding(new("tab", "d1", "powershell", null, null), desktop);

        Assert.Equal(new[] { "inline-1", "claude-1", "tab" }, named);
    }

    [Fact]
    public void APaneRidingALeadersSession_NamesOnlyItsTerminal_FromTheRecord()
    {
        // The page's facts say it owns its shell; the record says it rides the leader's key. The
        // record wins: naming the leader's shell from a stale page would end another tile's work.
        var desktop = Desktop([Row("pane", "pty", sessionKey: "leader", daemonProcessId: "p-pane")]);

        var named = SmHandler.NamedForEnding(new("pane", "d1", "pty", null, null), desktop);

        Assert.Equal(new[] { "p-pane" }, named);
    }

    [Fact]
    public void AStubTheRecordNoLongerHolds_IsNamedFromTheFacts()
    {
        Assert.Equal(new[] { "stub" }, SmHandler.NamedForEnding(new("stub", "d1", "powershell", null, null), Desktop([])));
        Assert.Equal(new[] { "tile" }, SmHandler.NamedForEnding(new("tile", null, "pty", "tile", null), null));
        // Its removed row's attachments are still on the record, and still its own.
        Assert.Equal(new[] { "inline-9", "gone" },
            SmHandler.NamedForEnding(new("gone", "d1", "powershell", null, null), Desktop([], Inline("inline-9", "gone"))));
    }

    [Fact]
    public void ADockedTileOnItsTabsSession_NamesItsTerminal_NeverTheTabsShell()
    {
        var desktop = Desktop([Row("d1-p0", "powershell"), Row("dock", "pty", sessionKey: "d1-p0", daemonProcessId: "process:htop")]);

        Assert.Equal(new[] { "process:htop" }, SmHandler.NamedForEnding(new("dock", "d1", "pty", "d1-p0", "process:htop"), desktop));
    }

    /// <summary>
    /// A terminal the page holds live is named even before its attachment row (or the tile's daemon
    /// id) reaches the record — a close right after a spawn used to leave it running.
    /// </summary>
    [Fact]
    public void TheTerminalsThePageHoldsLive_AreNamed_BeforeTheRecordCatchesUp()
    {
        var e = SmHandler.ReadEnding(Payload(new
        {
            ending = new { desktopId = "d1", processId = "tile", type = "pty", sessionKey = "tile",
                shownDaemonProcessIds = new object[] { "process:new", "", 3, "process:new" } }
        }));
        Assert.Equal(new[] { "process:new" }, e!.ShownDaemonProcessIds);

        var named = SmHandler.NamedForEnding(e, Desktop([Row("tile", "pty", sessionKey: "tile")]));
        Assert.Equal(new[] { "process:new", "tile" }, named);
    }

    [Fact]
    public void IsBounded()
    {
        var many = Enumerable.Range(0, SmHandler.MaxNamedProcessIds + 50).Select(i => Inline($"i-{i}", "tab")).ToArray();
        Assert.Equal(SmHandler.MaxNamedProcessIds,
            SmHandler.NamedForEnding(new("tab", "d1", "powershell", null, null), Desktop([Row("tab", "powershell")], many)).Count);
    }
}

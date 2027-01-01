using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Chat;

/// <summary>The working time of an <c>/acp</c> chat in the part of its record that a window did not read.</summary>
public class ChatTotalsTests
{
    private static string At(string method, int second)
        => $$"""{"method":"{{method}}","params":{"sessionId":"s","entry":{"id":"e{{second}}","at":"2026-12-30T09:00:{{second:00}}Z"} } }""";

    [Fact]
    public void TheWorkingTime_IsThatOfTheTurnsOnRecord_AlsoOfOneOverTwoPages()
    {
        var totals = new ChatTotals();

        // Newest page first, as a record is read.
        totals.AddPage(claude: false, [At("acp.idle", 30), At("acp.turnBegan", 40), At("acp.idle", 45)]);
        totals.AddPage(claude: false, [At("acp.turnBegan", 0), At("acp.idle", 10), At("acp.turnBegan", 20)]);

        Assert.Equal(25_000, totals.WorkingMs);
    }

    [Fact]
    public void ATurnWithoutAnEndOnRecord_AndOneWithoutATime_CountNothing()
    {
        var totals = new ChatTotals();

        totals.AddPage(claude: false, [At("acp.turnBegan", 0)]);
        totals.AddPage(claude: false, ["""{"method":"acp.turnBegan","params":{"sessionId":"s"}}""", """{"method":"acp.idle","params":{"sessionId":"s"}}"""]);

        Assert.Equal(0, totals.WorkingMs);
    }

    private static string Ask(string method, string id, int second) => method == "acp.permissionRequest"
        ? $$"""{"method":"{{method}}","params":{"sessionId":"s","request":"{\"requestId\":\"{{id}}\"}","entry":{"id":"e{{second}}","at":"2026-12-30T09:00:{{second:00}}Z"} } }"""
        : $$"""{"method":"{{method}}","params":{"sessionId":"s","requestId":"{{id}}","entry":{"id":"e{{second}}","at":"2026-12-30T09:00:{{second:00}}Z"} } }""";

    [Fact]
    public void TheTimeTheUserWasWaitedFor_IsNoWorkingTime()
    {
        var totals = new ChatTotals();

        totals.AddPage(claude: false,
        [
            At("acp.turnBegan", 0), Ask("acp.permissionRequest", "a", 10), Ask("acp.permissionRequest", "b", 12),
            Ask("acp.permissionResolved", "a", 15), Ask("acp.permissionResolved", "b", 30), At("acp.idle", 40),
            // Stopped while it asked.
            At("acp.turnBegan", 41), Ask("acp.permissionRequest", "c", 42), At("acp.idle", 50),
        ]);

        Assert.Equal(28_000, totals.BlockedMs);
        Assert.Equal(21_000, totals.WorkingMs);
    }
}

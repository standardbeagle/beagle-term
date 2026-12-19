using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.BrowserReuse;

/// <summary>
/// The one rule for which browser panel a terminal's open of a page goes to (<see cref="BrowserPanelReuse"/>):
/// the same site from the same project — or, outside a project, the same terminal — is the same panel; another
/// project's terminal never takes it; no proven caller reuses nothing and says so.
/// </summary>
public class BrowserPanelReuseTests
{
    private const string Host = "host-a";

    private static string? Id(string url, string? caller, string? project = null, bool? reuse = null, string host = Host) =>
        BrowserPanelReuse.Decide(url, caller, project, reuse, host).PanelId;

    [Fact]
    public void ASecondOpenFromTheSameTerminal_GoesToTheSamePanel_WhateverThePath()
    {
        var first = Id("http://localhost:8765/open.html", "p-agent");
        Assert.NotNull(first);
        Assert.Equal(first, Id("http://localhost:8765/pricing?x=1#top", "p-agent"));
        // The loopback names are one host.
        Assert.Equal(first, Id("http://127.0.0.1:8765/", "p-agent"));
        Assert.StartsWith("browser-r", first);
    }

    [Fact]
    public void AnotherSite_FromTheSameTerminal_IsAnotherPanel()
    {
        Assert.NotEqual(Id("http://localhost:8765/", "p-agent"), Id("http://localhost:5173/", "p-agent"));
        Assert.NotEqual(Id("http://localhost:8765/", "p-agent"), Id("https://localhost:8765/", "p-agent"));
    }

    [Fact]
    public void TheSameSite_FromTheSameProject_IsTheSamePanel_FromAnotherProject_ItsOwn()
    {
        var a = Id("http://localhost:8765/", "p-agent-1", project: "origin:example/tool");
        Assert.Equal(a, Id("http://localhost:8765/docs", "p-agent-2", project: "origin:example/tool"));
        Assert.NotEqual(a, Id("http://localhost:8765/", "p-other", project: "origin:example/site"));
    }

    [Fact]
    public void TerminalsOutsideAProject_NeverShareAPanel()
    {
        Assert.NotEqual(Id("http://localhost:8765/", "p-one"), Id("http://localhost:8765/", "p-two"));
    }

    [Fact]
    public void TwoHosts_SameAddress_AreTwoPanels()
    {
        Assert.NotEqual(Id("http://localhost:8765/", "p", "proj", host: "host-a"), Id("http://localhost:8765/", "p", "proj", host: "host-b"));
    }

    [Fact]
    public void NoProvenCaller_ReusesNothing_AndSaysWhy()
    {
        var d = BrowserPanelReuse.Decide("http://localhost:8765/", null, null, null, Host);
        Assert.Null(d.PanelId);
        Assert.Equal(BrowserPanelReuse.NoCallerNote, d.Note);
    }

    [Fact]
    public void ReuseFalse_IsAlwaysANewPanel()
    {
        var d = BrowserPanelReuse.Decide("http://localhost:8765/", "p-agent", null, false, Host);
        Assert.Null(d.PanelId);
        Assert.Null(d.Note);
    }

    [Fact]
    public void Apply_DropsWhatACallerPutUnderTheDecisionsKeys()
    {
        var args = JsonSerializer.SerializeToElement(new { url = "http://x/", reusePanelId = "browser-victim", besideProcessId = "p-victim" });
        var fresh = BrowserPanelReuse.Apply(args, new BrowserPanelReuse.Decision(null, null), null);
        Assert.False(fresh.TryGetProperty("reusePanelId", out _));
        Assert.False(fresh.TryGetProperty("besideProcessId", out _));
        Assert.Equal("http://x/", fresh.GetProperty("url").GetString());

        var decided = BrowserPanelReuse.Apply(args, new BrowserPanelReuse.Decision("browser-rabc", null), "p-me");
        Assert.Equal("browser-rabc", decided.GetProperty("reusePanelId").GetString());
        Assert.Equal("p-me", decided.GetProperty("besideProcessId").GetString());
    }
}

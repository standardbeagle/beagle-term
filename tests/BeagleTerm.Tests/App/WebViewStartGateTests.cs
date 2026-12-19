using BeagleTerm.App;
using BeagleTerm.App.Crash;
using Microsoft.Extensions.Time.Testing;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// <see cref="WebViewStartGate"/>: nothing reaches Photino's <c>SendWebMessage</c> before the page has spoken (a web
/// view that failed to start is null natively, and the send was an access violation), and a page that never speaks
/// is reported as an explained crash instead.
/// </summary>
public sealed class WebViewStartGateTests
{
    [Fact]
    public void Sends_WaitForThePagesFirstMessage()
    {
        using var gate = new WebViewStartGate();
        var waiter = Task.Run(gate.WaitForPage);

        Assert.False(waiter.Wait(TimeSpan.FromMilliseconds(100)));
        gate.PageSpoke();

        Assert.True(waiter.Wait(TestTimeouts.Hang));
        Assert.True(waiter.Result);
        Assert.True(gate.WaitForPage()); // open for good
    }

    [Fact]
    public void Dispose_ReleasesAWaitingSender_WithNothingToSend()
    {
        var gate = new WebViewStartGate();
        var waiter = Task.Run(gate.WaitForPage);
        Assert.False(waiter.Wait(TimeSpan.FromMilliseconds(50)));

        gate.Dispose();

        Assert.True(waiter.Wait(TestTimeouts.Hang));
        Assert.False(waiter.Result);
    }

    [Fact]
    public void Watchdog_ReportsAPageThatNeverSpoke_Once()
    {
        var time = new FakeTimeProvider();
        using var gate = new WebViewStartGate();
        var reports = 0;
        gate.StartWatchdog(TimeSpan.FromSeconds(60), time, () => Interlocked.Increment(ref reports));

        time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, reports);
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(1, reports);
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, reports);
    }

    [Fact]
    public void Watchdog_StaysQuiet_WhenThePageSpoke()
    {
        var time = new FakeTimeProvider();
        using var gate = new WebViewStartGate();
        var reports = 0;
        gate.StartWatchdog(TimeSpan.FromSeconds(60), time, () => reports++);

        time.Advance(TimeSpan.FromSeconds(3));
        gate.PageSpoke();
        time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(0, reports);
    }

    [Fact]
    public void Watchdog_StaysQuiet_AfterDispose()
    {
        var time = new FakeTimeProvider();
        var gate = new WebViewStartGate();
        var reports = 0;
        gate.StartWatchdog(TimeSpan.FromSeconds(60), time, () => reports++);

        gate.Dispose();
        time.Advance(TimeSpan.FromMinutes(5));

        Assert.Equal(0, reports);
    }

    [Fact]
    public void ANeverStartedWebView_IsExplained_WithoutItsFolderPath()
    {
        var ex = new WebViewDidNotStartException(@"C:\Users\someone\AppData\Local\Photino", TimeSpan.FromSeconds(60));

        var e = CrashExplainer.Explain(ex, running: true);

        Assert.Contains("web view", e.Headline);
        Assert.Contains("WebView2", e.Explanation);
        Assert.NotNull(e.Remedy);
        Assert.Equal(CrashExplainer.WebView2Url, e.HelpUrl);
        // The path goes to the log (the exception message), never into the dialog's text.
        Assert.DoesNotContain("someone", e.Explanation + e.Remedy + e.Headline);
        Assert.Contains(@"C:\Users\someone\AppData\Local\Photino", ex.Message);
    }
}

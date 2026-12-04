using BeagleTerm.App;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The GUI's exit request is a named event, and a deploy reaches it from session 0 (WSL interop under
/// an ssh login) while the GUI runs in the user's desktop session. <c>Process.CloseMainWindow()</c>
/// cannot cross that boundary — EnumWindows sees only the caller's desktop — so every deploy used to
/// wait out its timeout and kill the window. These pin the names the deploy script mirrors
/// (scripts/windows-gui-close.ps1) and that <c>Session\&lt;id&gt;\</c> names the very object
/// <c>Local\</c> does.
/// </summary>
public class AppControlEventNameTests
{
    [Fact]
    public void TheLocalNameIsPerInstanceAndCommand()
    {
        Assert.Equal(@"Local\BeagleTerm.default.Exit", AppControl.EventName(AppCommand.Exit, "default"));
        Assert.Equal(@"Local\BeagleTerm.dev.CloseAll", AppControl.EventName(AppCommand.CloseAll, "dev"));
    }

    [Fact]
    public void AnotherSessionsEventIsNamedThroughItsSessionDirectory()
    {
        Assert.Equal(@"Session\1\BeagleTerm.default.Exit", AppControl.SessionEventName(AppCommand.Exit, "default", 1));
    }

    [SkippableFact]
    public void TheSessionNameOpensTheSameEventTheGuiCreatedUnderLocal()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "named events are a Windows mechanism");
        var instance = "test-" + Guid.NewGuid().ToString("N")[..12];
        int session;
        using (var me = System.Diagnostics.Process.GetCurrentProcess()) session = me.SessionId;

        // What AppControl.Listener creates in the GUI.
        using var listening = new EventWaitHandle(false, EventResetMode.AutoReset, AppControl.EventName(AppCommand.Exit, instance));

        Assert.True(EventWaitHandle.TryOpenExisting(AppControl.SessionEventName(AppCommand.Exit, instance, session), out var opened));
        using (opened) opened!.Set();

        Assert.True(listening.WaitOne(TestTimeouts.Hang), "a Set through Session\\<id>\\ did not reach the Local\\ event");
    }
}

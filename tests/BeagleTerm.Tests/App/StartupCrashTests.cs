using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// A startup crash in the WinExe GUI has no console, so the old handler's stderr lines were never
/// seen: a database written by a newer build made the app look like it simply did not open. The
/// message shown in the native dialog has to say what happened and where the details are.
/// </summary>
public class StartupCrashTests
{
    [Fact]
    public void SchemaTooNew_ShowsTheExceptionsOwnMessage_AndTheCrashLogPath()
    {
        var ex = new SessionStoreSchemaTooNewException(storedVersion: 9, supportedVersion: 8);
        var log = Path.Combine("C:", "logs", "crash.log");

        var text = Program.StartupCrash.BuildMessage(ex, log);

        // That message is written to be user-safe (two version numbers and what to do).
        Assert.Contains(ex.Message, text);
        Assert.Contains("BEAGLETERM_INSTANCE", text);
        Assert.Contains(log, text);
    }

    [Fact]
    public void OtherExceptions_GetAGenericLine_NotTheirInternals()
    {
        var ex = new InvalidOperationException("Connection string 'Data Source=/home/x/secret.db' failed");
        var log = "/tmp/crash.log";

        var text = Program.StartupCrash.BuildMessage(ex, log);

        Assert.Contains("could not start", text);
        Assert.Contains(nameof(InvalidOperationException), text);
        Assert.DoesNotContain("secret.db", text);
        Assert.Contains(log, text);
    }
}

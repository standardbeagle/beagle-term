using System.Reflection;
using System.Runtime.InteropServices;
using BeagleTerm.App.Crash;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// The crash dialog is the only thing a user sees when the WinExe GUI fails — there is no console.
/// It used to say "BeagleTerm could not start (ArgumentException)." for a broken install that could
/// have been named; these pin that each failure we can recognise is explained in the user's terms,
/// and that nothing internal (paths, connection strings) leaks into the explanation.
/// </summary>
public class StartupCrashTests
{
    [Fact]
    public void SchemaTooNew_ShowsTheExceptionsOwnMessage()
    {
        var ex = new SessionStoreSchemaTooNewException(storedVersion: 9, supportedVersion: 8);

        var e = CrashExplainer.Explain(ex, running: false);

        // That message is written to be user-safe (two version numbers and what to do).
        Assert.Contains(ex.Message, e.Explanation);
        Assert.Contains("BEAGLETERM_INSTANCE", e.Explanation);
        Assert.NotNull(e.Remedy);
    }

    [Fact]
    public void ADatabaseThatCannotBeOpened_SaysWhichFileAndWhatToDo()
    {
        var locked = new StoreUnavailableException(StoreFaultCause.Locked, "/data/sessions.db", BeagleTerm.App.WindowStore.What);
        var e = CrashExplainer.Explain(locked, running: false);
        Assert.Contains("/data/sessions.db", e.Explanation);
        Assert.Contains("Close that program", e.Explanation);

        var newer = new StoreUnavailableException(StoreFaultCause.SchemaTooNew, "/data/sessions.db", "x", new SessionStoreSchemaTooNewException(9, 8));
        Assert.Contains("older than your saved sessions", CrashExplainer.Explain(newer, running: false).Headline);
    }

    [Fact]
    public void PhotinoWithNothingToShow_IsExplainedAsABrokenInstall()
    {
        // The exact exception every packaged build since the beagle:// scheme threw on start.
        var ex = new ArgumentException(
            "Startup Parameters Are Not Valid: \nAn initial URL or HTML string must be supplied in StartUrl or StartString for the browser control to naviage to.");

        var e = CrashExplainer.Explain(ex, running: false);

        Assert.Contains("nothing to show", e.Headline);
        Assert.Contains("installation", e.Explanation);
        Assert.Contains("Reinstall", e.Remedy);
    }

    /// <summary>
    /// A TEMP too long for a socket path stopped the app at startup with a bare I/O error (a
    /// service account's profile, a redirected TEMP). The screen must say which setting fixes it —
    /// including when the exception arrives wrapped, as a startup failure usually does.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SocketPathTooLong_NamesTheRuntimeSetting(bool configured)
    {
        var tooLong = new BeagleTerm.Utilities.SocketPathTooLongException(@"C:\Windows\ServiceProfiles\NetworkService\AppData\Local\Temp\beagle-term-x", configured);

        var e = CrashExplainer.Explain(new TypeInitializationException("BeagleTerm.Terminal.ControlSocket", tooLong), running: false);

        Assert.Contains("address", e.Headline);
        Assert.Contains(configured ? "you configured" : "TEMP", e.Explanation);
        Assert.Contains("BEAGLE_RUNTIME_DIR", e.Remedy);
        Assert.Contains("paths.conf", e.Remedy);
    }

    [Theory]
    [InlineData("Unable to load DLL 'WebView2Loader.dll' or one of its dependencies.")]
    [InlineData("Could not create the WebView2 environment.")]
    public void MissingWebView2_LinksToTheRuntime(string message)
    {
        var e = CrashExplainer.Explain(new DllNotFoundException(message), running: false);

        Assert.Contains("WebView2", e.Headline);
        Assert.Equal(CrashExplainer.WebView2Url, e.HelpUrl);
        Assert.NotNull(e.HelpLabel);
    }

    [Fact]
    public void AMissingComponent_IsNamedByItsSimpleName_NeverItsPath()
    {
        var ex = new FileNotFoundException("Could not load file or assembly.",
            @"C:\Users\someone\secret\BeagleTerm.Services.dll");

        var e = CrashExplainer.Explain(ex, running: false);

        Assert.Contains("BeagleTerm.Services.dll", e.Explanation);
        Assert.DoesNotContain("someone", e.Explanation);
    }

    [Fact]
    public void Wrappers_AreLookedThrough()
    {
        var inner = new ArgumentException("Startup Parameters Are Not Valid");
        var wrapped = new AggregateException(new TargetInvocationException(new TypeInitializationException("X", inner)));

        Assert.Same(inner, CrashExplainer.Unwrap(wrapped));
        Assert.Contains("nothing to show", CrashExplainer.Explain(wrapped, running: false).Headline);
    }

    [Fact]
    public void AnUnrecognisedFailure_NamesOnlyItsType_AndSaysWhetherTheWindowWasUp()
    {
        var ex = new InvalidOperationException("Connection string 'Data Source=/home/x/secret.db' failed");

        var atStart = CrashExplainer.Explain(ex, running: false);
        var later = CrashExplainer.Explain(ex, running: true);

        Assert.Contains("couldn't start", atStart.Headline);
        Assert.Contains("stopped unexpectedly", later.Headline);
        Assert.Contains(nameof(InvalidOperationException), atStart.Explanation);
        Assert.DoesNotContain("secret.db", atStart.Explanation);
        Assert.DoesNotContain("secret.db", later.Explanation);
    }

    [Fact]
    public void TheDialogText_AlwaysSaysSessionsAreSafe_AndWhereTheReportIs()
    {
        var e = CrashExplainer.Explain(new InvalidOperationException("x"), running: true);

        var text = CrashDialog.PlainText(e, @"C:\r\crash-1.txt");

        Assert.StartsWith(e.Headline, text);
        Assert.Contains(CrashExplainer.SessionsAreSafe, text);
        Assert.Contains(@"C:\r\crash-1.txt", text);
    }

    [Fact]
    public void TheReport_StandsOnItsOwn_AndIsWrittenToADatedFileAndCrashLog()
    {
        using var tmp = TestTempDir.Create("crash");
        string dir = tmp;
        var log = Path.Combine(dir, "debug.log");
        File.WriteAllLines(log, Enumerable.Range(1, 100).Select(i => $"line {i}"));
        Exception ex;
        try { throw new InvalidOperationException("boom"); } catch (Exception caught) { ex = caught; }
        var report = new CrashReport
        {
            Exception = ex,
            Explanation = CrashExplainer.Explain(ex, running: true),
            Running = true,
            DiagnosticLogPath = log,
        };

        var path = report.Write(dir);

        Assert.NotNull(path);
        Assert.StartsWith(Path.Combine(dir, "crash-reports"), path);
        var text = File.ReadAllText(path!);
        Assert.Equal(text, File.ReadAllText(Path.Combine(dir, "crash.log")));
        Assert.Contains("BeagleTerm stopped unexpectedly", text);
        Assert.Contains("System.InvalidOperationException: boom", text);
        Assert.Contains(RuntimeInformation.FrameworkDescription, text);
        // The tail of the log, not the whole of it.
        Assert.Contains("line 100", text);
        Assert.DoesNotContain("line 40" + Environment.NewLine, text);
    }

    [Fact]
    public void OldReports_ArePrunedToTheRetainedCount()
    {
        using var tmp = TestTempDir.Create("crash");
        string dir = tmp;
        var reports = Path.Combine(dir, "crash-reports");
        Directory.CreateDirectory(reports);
        for (var i = 0; i < CrashReport.Retained + 5; i++)
        {
            var f = Path.Combine(reports, $"crash-old-{i:D3}.txt");
            File.WriteAllText(f, "old");
            File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddDays(-30).AddMinutes(i));
        }

        new CrashReport
        {
            Exception = new InvalidOperationException("x"),
            Explanation = new CrashExplanation("h", "e"),
            Running = false,
        }.Write(dir);

        Assert.Equal(CrashReport.Retained, Directory.GetFiles(reports, "crash-*.txt").Length);
    }
}

using System.Diagnostics;
using System.IO.Pipes;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// The handle-inheritance contract of the daemon spawn, proved by OBSERVATION rather than by
/// inspecting flags.
///
/// <para>
/// The defect: <c>Process.Start</c> on Windows calls <c>CreateProcess</c> with
/// <c>bInheritHandles: TRUE</c> hardcoded, so the child gets a duplicate of every inheritable
/// handle the parent owns — not merely the redirected std streams. The local SessionServer daemon
/// deliberately outlives its creator (Dispose detaches, it never kills), so those duplicates are
/// held open by a process nobody waits on: a finished <c>dotnet test</c> run appeared to hang for
/// minutes, and a supervisor holding the other end of a pipe never saw EOF.
/// </para>
/// <para>
/// The test below is written so that it FAILS on the old behaviour: the parent's write end is
/// inheritable, and if the child got a duplicate of it the read never reaches EOF.
/// </para>
/// </summary>
public class DetachedProcessLauncherTests
{
    /// <summary>
    /// Bounded so a regression fails fast instead of hanging the suite — the failure mode being
    /// tested for is precisely "this read never returns".
    /// </summary>
    private static readonly TimeSpan EofBudget = TestTimeouts.Hang;

    [SkippableFact]
    public void Start_LeavesAnInheritableParentHandleOutOfTheChild()
    {
        Skip.IfNot(OperatingSystem.IsWindows(),
            "The hardcoded bInheritHandles:TRUE is a Windows CreateProcess behaviour; on Unix " +
            ".NET's spawn already closes descriptors above stderr.");

        // An INHERITABLE write end in our handle table — i.e. exactly the kind of handle a
        // supervisor hands us, and exactly what the old spawn duplicated into the daemon.
        using var pipe = new AnonymousPipeServerStream(
            PipeDirection.In, HandleInheritability.Inheritable);

        var child = DetachedProcessLauncher.Start(LongLivedChild());
        try
        {
            // Drain the child's stdout so a full pipe buffer cannot stall it mid-test.
            _ = Task.Run(() => child.StandardOutput.ReadToEnd());

            // Drop OUR copy of the write end. From here, EOF on the read end is equivalent to
            // "no process anywhere holds a write end" — which is the whole claim.
            pipe.DisposeLocalCopyOfClientHandle();

            var read = Task.Run(() => pipe.ReadByte());
            Assert.True(read.Wait(EofBudget),
                "The read never reached EOF, so something still holds the pipe's write end: the " +
                "child inherited a duplicate of it. That is the leak that made a finished test " +
                "run hang and a supervisor miss its backend's exit.");
            Assert.Equal(-1, read.Result);
        }
        finally
        {
            try { child.Kill(); } catch { }
            child.Dispose();
        }
    }

    [SkippableFact]
    public void Start_PassesTheEnvironmentOverridesToTheChild()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Exercises the hand-built Windows environment block.");

        // The hand-rolled CreateProcess path builds its own UTF-16 environment block. If that
        // regressed, PSHOME would not reach the daemon (the PS SDK resolves its assemblies from
        // it) and neither would BEAGLETERM_INSTANCE, which is what keeps an E2E run off the
        // developer's real daemon and database.
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("/c");
        psi.ArgumentList.Add("echo %BEAGLE_LAUNCHER_PROBE%");
        psi.Environment["BEAGLE_LAUNCHER_PROBE"] = "beagle-probe-value";

        var child = DetachedProcessLauncher.Start(psi);
        try
        {
            var output = child.StandardOutput.ReadToEnd();
            Assert.Contains("beagle-probe-value", output);
        }
        finally
        {
            try { child.Kill(); } catch { }
            child.Dispose();
        }
    }

    [Fact]
    public void BuildCommandLine_QuotesTheExecutableAndEscapesArguments()
    {
        // Windows argv rules, which is what ProcessStartInfo.ArgumentList means. Getting this
        // wrong would silently mangle a server path containing a space — the default install
        // location does.
        var psi = new ProcessStartInfo { FileName = @"C:\Program Files\dotnet\dotnet.exe" };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(@"C:\Program Files\Beagle Term\BeagleTerm.SessionServer.dll");
        psi.ArgumentList.Add("--local");

        var commandLine = DetachedProcessLauncher.WindowsLauncher.BuildCommandLine(psi);

        Assert.Equal(
            "\"C:\\Program Files\\dotnet\\dotnet.exe\" exec " +
            "\"C:\\Program Files\\Beagle Term\\BeagleTerm.SessionServer.dll\" --local",
            commandLine);
    }

    [Fact]
    public void BuildCommandLine_DoublesBackslashesOnlyWhereTheyPrecedeAQuote()
    {
        var psi = new ProcessStartInfo { FileName = "app.exe" };
        psi.ArgumentList.Add(@"C:\my dir\");        // trailing backslash before the closing quote
        psi.ArgumentList.Add(@"say ""hi""");        // embedded quotes
        psi.ArgumentList.Add(@"C:\plain\");         // no quoting needed, so no doubling either

        var commandLine = DetachedProcessLauncher.WindowsLauncher.BuildCommandLine(psi);

        Assert.Equal(@"""app.exe"" ""C:\my dir\\"" ""say \""hi\"""" C:\plain\", commandLine);
    }

    /// <summary>
    /// A child that stays alive for the length of the test without needing a real server binary.
    /// </summary>
    private static ProcessStartInfo LongLivedChild()
    {
        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "ping.exe"),
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-n");
        psi.ArgumentList.Add("60");
        psi.ArgumentList.Add("127.0.0.1");
        return psi;
    }
}

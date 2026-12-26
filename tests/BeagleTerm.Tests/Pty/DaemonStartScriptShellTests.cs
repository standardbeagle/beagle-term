using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Pty.Transport;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Pty;

/// <summary>
/// <see cref="RemoteConnectionBase.DaemonStartScript"/>, run for real in <c>/bin/sh</c> against a
/// temp <c>HOME</c> and <c>XDG_RUNTIME_DIR</c>, with a shell-script stub standing in for the
/// daemon (its <c>/proc</c> cmdline carries the absolute install path, as a real daemon's does).
/// Linux only: the stop is found through <c>/proc</c>.
/// <para>
/// A daemon that started but hung before binding its socket used to be left running: the script
/// reported FAILED and exited, the pid file is written only after the bind, and over SSH nothing
/// else stopped it — each retry added one more. The start now stops exactly what IT launched.
/// </para>
/// <para>
/// One class per slow case: each waits out the script's bind budget and the stop's grace, and a
/// class's tests run one after another. Together they were ~12s, the longest chain in the gate's
/// parallel phase (the serial collections cannot start until it ends). Every case has its own temp
/// HOME, instance and install path, so nothing is shared between them.
/// </para>
/// </summary>
public static class DaemonStartScriptShellTests
{
    public abstract class Shell : IDisposable
    {
        private readonly ShortSocketDir _rootTmp = ShortSocketDir.Create("start");
        protected readonly string _root;
        /// <summary>The scripts' TMPDIR: the prologue's temp fallback lands in this test's directory, never the shared one.</summary>
        protected readonly string _scriptTemp;
        protected readonly string _home;
        protected readonly string _runtime;
        protected readonly string _instance;
        protected readonly string _installDir;
        protected readonly string _socketPath;
        protected readonly string _startLog;
        protected readonly List<Socket> _sockets = [];

        /// <summary>The start script's XDG_RUNTIME_DIR when not <see cref="_runtime"/> (set before <see cref="RunStart"/>).</summary>
        protected string? _startXdg;

        protected Shell()
        {
            _root = _rootTmp.Path;
            _scriptTemp = Directory.CreateDirectory(Path.Combine(_root, "t")).FullName;
            _home = Path.Combine(_root, "home");
            _runtime = Path.Combine(_root, "run");
            Directory.CreateDirectory(_home);
            Directory.CreateDirectory(_runtime);
            _instance = "st" + Guid.NewGuid().ToString("N")[..8];
            var layout = RemoteHostLayout.For(_instance);
            _installDir = Path.Combine(_home, layout.ServerDirName);
            Directory.CreateDirectory(_installDir);
            // Where the script will look, asked of the script's own prologue rather than spelled
            // here. The natural path is under this process's temp directory, so its length is the
            // runner's: under fleet-run (TMPDIR=/tmp/fleet-run.<name>.XXXXXX) a run name of 16+
            // characters puts it past SocketPathBuilder.MaxSocketPathBytes (100), the prologue
            // falls back to the digest name, and a test that bound the natural path (still under
            // the kernel's 108) waited out the whole budget watching a socket nobody was binding.
            _socketPath = CanRun ? ResolveSocketPath() : Path.Combine(_runtime, "beagle-term-" + _instance, RemoteHostLayout.SocketName + ".sock");
            Directory.CreateDirectory(Path.GetDirectoryName(_socketPath)!);
            // In the instance's own install directory under this test's $HOME: never a predictable name in shared /tmp.
            _startLog = Path.Combine(_installDir, "daemon-start.log");
        }

        protected static bool CanRun => OperatingSystem.IsLinux() && File.Exists("/bin/sh") && Directory.Exists("/proc/self");

        // ---- helpers ---------------------------------------------------------------------------

        /// <summary>
        /// A child process writes the program, never this one: a test running beside it that starts a program at that
        /// moment hands its child a copy of every open file, and Linux refuses to run a file that anyone still has open
        /// for writing ("Text file busy").
        /// </summary>
        protected void WriteStub(string body)
        {
            var path = Path.Combine(_installDir, "workspace-server");
            var text = Path.Combine(_root, "stub.txt");
            File.WriteAllText(text, "#!/bin/sh\n" + body + "\n");
            Assert.Equal("ok", RunShell($"cp '{text}' '{path}' && chmod 700 '{path}' && printf ok", "the stub was not written"));
        }

        protected Process StartStub()
        {
            var psi = new ProcessStartInfo(Path.Combine(_installDir, "workspace-server"))
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("--daemon");
            return Process.Start(psi)!;
        }

        protected string RunStart(int waitSeconds, string before = "")
        {
            string script;
            using (RemoteHostLayout.UseForTest(_instance))
            {
                var layout = RemoteHostLayout.Current;
                script = before + layout.SocketPathPrologue + "; " +
                    RemoteConnectionBase.DaemonStartScript($"~/{layout.ServerDirName}/workspace-server", "workspace-server", waitSeconds);
            }
            return RunShell(script, "the start script did not finish", _startXdg ?? _runtime);
        }

        /// <summary>The <c>$SOCK</c> the start script's prologue computes, in the start script's environment.</summary>
        private string ResolveSocketPath()
        {
            var output = RunShell(RemoteHostLayout.For(_instance).SocketPathPrologue + "; printf '%s' \"$SOCK\"",
                "the socket prologue did not finish");
            Assert.StartsWith("/", output);
            return output;
        }

        protected string RunShell(string script, string hangMessage) => RunShell(script, hangMessage, _runtime);

        private string RunShell(string script, string hangMessage, string xdgRuntimeDir)
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
            // In ~, where an SSH exec channel or a WSL shell lands: the start must not hand it to the daemon.
            psi.WorkingDirectory = _home;
            // The child's own environment, never this process's (.claude/rules/test-hygiene R1).
            psi.Environment["HOME"] = _home;
            psi.Environment["XDG_RUNTIME_DIR"] = xdgRuntimeDir;
            psi.Environment["TMPDIR"] = _scriptTemp;
            using var p = Process.Start(psi)!;
            var stdout = p.StandardOutput.ReadToEndAsync();
            var stderr = p.StandardError.ReadToEndAsync();
            Assert.True(p.WaitForExit(TestTimeouts.Hang), hangMessage);
            return stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        }

        /// <summary>Live (non-zombie) processes whose cmdline names this test's stub.</summary>
        protected List<int> StubPids()
        {
            var needle = Encoding.UTF8.GetBytes(Path.Combine(_installDir, "workspace-server"));
            var pids = new List<int>();
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
                try
                {
                    if (File.ReadAllBytes(Path.Combine(dir, "cmdline")).AsSpan().IndexOf(needle) < 0) continue;
                    if (File.ReadAllText(Path.Combine(dir, "status")).Contains("State:\tZ", StringComparison.Ordinal)) continue;
                    pids.Add(pid);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return pids;
        }

        /// <summary>Binds a listening Unix socket at <paramref name="path"/>, as a daemon would; released on dispose.</summary>
        protected void Bind(string path)
        {
            var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            lock (_sockets) _sockets.Add(s);
            s.Bind(new UnixDomainSocketEndPoint(path));
            s.Listen();
        }

        protected static bool WaitFor(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow + TestTimeouts.Hang;
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(25);
            }
            return condition();
        }

        public void Dispose()
        {
            lock (_sockets)
                foreach (var s in _sockets) s.Dispose();
            if (CanRun)
            {
                foreach (var pid in StubPids())
                {
                    try { Process.GetProcessById(pid).Kill(); } catch { /* gone */ }
                }
            }
            foreach (var f in new[] { _startLog, _startLog + ".1" })
                try { File.Delete(f); } catch { /* best effort */ }
            _rootTmp.Dispose();
        }
    }

    public sealed class NeverBinds : Shell
    {
        [SkippableFact]
        public void ADaemonThatNeverBinds_IsStopped_AndThePreviousLogIsKeptAsLog1()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            WriteStub("while :; do sleep 0.2; done");
            File.WriteAllText(_startLog, "previous start's output\n");

            var output = RunStart(waitSeconds: 2);

            Assert.Contains(RemoteConnectionBase.DaemonStartFailedMarker, output);
            Assert.True(RemoteConnectionBase.DaemonStartStoppedUnbound(output), output);
            Assert.Empty(StubPids());
            Assert.False(File.Exists(_socketPath));
            // Rotated, not deleted.
            Assert.Equal("previous start's output\n", File.ReadAllText(_startLog + ".1"));
        }
    }

    /// <summary>
    /// The startup log is this user's alone. The install directory and <c>~</c> are 0755 on many hosts, so with the usual
    /// umask a plain <c>&gt;&gt;</c> made a log every local user could read. The files that builds before this one kept in
    /// shared <c>/tmp</c> go at the first start that no longer writes them; they are named exactly, never searched for.
    /// </summary>
    public sealed class PrivateLog : Shell
    {
        [SkippableFact]
        public void TheStartupLog_IsReadableByThisUserOnly_AndTheOldOneInTmpIsRemoved()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            WriteStub("echo started; while :; do sleep 0.2; done");
            var uid = RunShell("id -u", "id did not finish").Trim();
            var old = $"/tmp/beagle-term-daemon-{uid}-{_instance}.log";
            File.WriteAllText(old, "an older build's startup output\n");
            File.WriteAllText(old + ".1", "and the one before\n");
            try
            {
                RunStart(waitSeconds: 1, "umask 022; ");

                Assert.Equal("started\n", File.ReadAllText(_startLog));
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_startLog));
                Assert.False(File.Exists(old), old);
                Assert.False(File.Exists(old + ".1"), old + ".1");
            }
            finally
            {
                File.Delete(old);
                File.Delete(old + ".1");
            }
        }
    }

    /// <summary>
    /// A log that cannot be written costs the log, never the daemon: the shell opens the redirect before it runs the
    /// command, so an install directory this user cannot write in (a read-only or managed payload) started nothing.
    /// </summary>
    public sealed class UnwritableLog : Shell
    {
        [SkippableFact]
        public void TheDaemonStarts_AndAFailedStartSaysTheLogIsMissing()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            var ran = Path.Combine(_root, "ran");
            WriteStub($"touch '{ran}'; while :; do sleep 0.2; done");
            // A directory where the log goes: unopenable for writing whoever runs the test, root included.
            Directory.CreateDirectory(_startLog);

            var output = RunStart(waitSeconds: 1);

            Assert.True(File.Exists(ran), "the daemon was never launched");
            Assert.Contains(RemoteConnectionBase.DaemonStartFailedMarker, output);
            Assert.Contains(RemoteConnectionBase.StartLogUnwritableNote, output);
        }
    }

    public sealed class IgnoresTerm : Shell
    {
        [SkippableFact]
        public void ADaemonThatIgnoresTerm_IsKilled()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            WriteStub("trap '' TERM; while :; do sleep 0.2; done");

            var output = RunStart(waitSeconds: 2);

            Assert.True(RemoteConnectionBase.DaemonStartStoppedUnbound(output), output);
            Assert.Empty(StubPids());
        }
    }

    public sealed class AlreadyRunning : Shell
    {
        [SkippableFact]
        public void ADaemonOfThisInstanceAlreadyRunning_IsNotTheOneStopped()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            WriteStub("while :; do sleep 0.2; done");
            // Launched before the start: not this start's to stop.
            using var earlier = StartStub();
            Assert.True(WaitFor(() => StubPids().Contains(earlier.Id)), "the earlier stub never appeared");

            var output = RunStart(waitSeconds: 2);

            Assert.True(RemoteConnectionBase.DaemonStartStoppedUnbound(output), output);
            Assert.Equal([earlier.Id], StubPids());
            Assert.False(earlier.HasExited);
        }
    }

    public sealed class Healthy : Shell
    {
        [SkippableFact]
        public void AHealthyDaemon_IsLeftRunning_WithItsSocket()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            var ready = Path.Combine(_root, "ready");
            // The stub says it is up; the test binds the socket for it (a shell cannot).
            WriteStub($"touch '{ready}'; while :; do sleep 0.2; done");

            var binder = Task.Run(() =>
            {
                try
                {
                    if (!WaitFor(() => File.Exists(ready)))
                        throw new TimeoutException($"the stub never touched {ready}");
                    var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    lock (_sockets) _sockets.Add(s);
                    s.Bind(new UnixDomainSocketEndPoint(_socketPath));
                    s.Listen();
                }
                catch
                {
                    // Nothing will bind now: end the stub, so the script's liveness scan gives up in
                    // seconds instead of the test waiting out the whole budget, then report why.
                    foreach (var pid in StubPids())
                        try { Process.GetProcessById(pid).Kill(); } catch { /* gone */ }
                    throw;
                }
            });

            // The script returns as soon as the socket is bound; the wait is only how long it may
            // take a loaded machine to get there, so it is generous rather than tight.
            var output = RunStart(waitSeconds: 60);
            // A binder that failed says why (Wait rethrows its exception), ahead of the script's
            // report, which can only say that the socket never appeared.
            Assert.True(binder.Wait(TestTimeouts.Hang), "the binder did not finish");

            Assert.Contains(RemoteConnectionBase.DaemonStartedMarker, output);
            Assert.False(RemoteConnectionBase.DaemonStartStoppedUnbound(output), output);
            var pid = Assert.Single(StubPids());
            Assert.True(File.Exists(_socketPath));

            // Launched from a shell in ~, running in /: a tool that claims same-named processes by working
            // directory (agnt's duplicate scanner, started from ~) must never find the daemon under ~.
            Assert.Equal(RemoteHostLayout.NeutralDirectory, new DirectoryInfo($"/proc/{pid}/cwd").LinkTarget);
        }
    }

    /// <summary>
    /// The first WSL connect after a deploy, on a distro that had just booted: WSL exports
    /// <c>XDG_RUNTIME_DIR=/mnt/wslg/runtime-dir</c> before WSLg has made it. The daemon ignores a
    /// runtime directory that does not exist and binds under the temp directory; the start script
    /// used to compute the socket under the missing one, watch it for the whole budget, and then
    /// stop the daemon — which had logged that it was listening.
    /// </summary>
    public sealed class XdgNotYetMade : Shell
    {
        [SkippableFact]
        public void ADaemonThatBoundUnderTheTempDirectory_BecauseXdgIsMissing_IsFoundAndLeftRunning()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            _startXdg = Path.Combine(_root, "wslg", "runtime-dir");
            Assert.False(Directory.Exists(_startXdg));
            // Where the daemon binds, by its own rule: no XdgRuntimeDir input, since it does not exist.
            var daemonSocket = BeagleTerm.Utilities.SocketPathBuilder.Build(RemoteHostLayout.SocketName,
                new BeagleTerm.Utilities.SocketPathBuilder.SocketInputs(null, null, _scriptTemp, Environment.UserName, _instance));
            var daemonDir = Path.GetDirectoryName(daemonSocket)!;
            var ready = Path.Combine(_root, "ready");
            // No announcement: this case is the prologue's to get right on its own.
            WriteStub($"touch '{ready}'; while :; do sleep 0.2; done");
            try
            {
                var binder = Task.Run(() =>
                {
                    if (!WaitFor(() => File.Exists(ready))) throw new TimeoutException($"the stub never touched {ready}");
                    Directory.CreateDirectory(daemonDir);
                    Bind(daemonSocket);
                });

                var output = RunStart(waitSeconds: 20);
                Assert.True(binder.Wait(TestTimeouts.Hang), "the binder did not finish");

                Assert.True(RemoteConnectionBase.DaemonStartReportedRunning(output), output);
                Assert.False(RemoteConnectionBase.DaemonStartStoppedUnbound(output), output);
                Assert.Null(RemoteConnectionBase.DaemonStartBoundElsewhere(output));
                Assert.Single(StubPids());
            }
            finally
            {
                try { Directory.Delete(daemonDir, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>
    /// Whatever the script computed, a daemon that announced a bound socket is listening, and is
    /// never the one stopped: the announcement is the daemon's own word on where it is.
    /// </summary>
    public sealed class AnnouncedElsewhere : Shell
    {
        [SkippableFact]
        public void ADaemonThatAnnouncesASocketElsewhere_IsReportedRunning_AndNotStopped()
        {
            Skip.IfNot(CanRun, "needs Linux /bin/sh and /proc");
            var elsewhere = Path.Combine(_root, "elsewhere.sock");
            Bind(elsewhere);
            WriteStub($"echo \"{BeagleTerm.Utilities.SocketPathBuilder.DaemonListeningPrefix}{elsewhere} (pid $$)\" >&2; " +
                      "while :; do sleep 0.2; done");

            var output = RunStart(waitSeconds: 20);

            Assert.True(RemoteConnectionBase.DaemonStartReportedRunning(output), output);
            Assert.False(RemoteConnectionBase.DaemonStartStoppedUnbound(output), output);
            Assert.Equal(elsewhere, RemoteConnectionBase.DaemonStartBoundElsewhere(output));
            Assert.Single(StubPids());
            Assert.False(File.Exists(_socketPath));
        }

        [Theory]
        [InlineData("RUNNING", null)]
        [InlineData("BOUND_AT=/run/x/session-server.sock\nRUNNING\n", "/run/x/session-server.sock")]
        [InlineData("", null)]
        public void BoundAtLine_IsRead(string output, string? expected)
            => Assert.Equal(expected, RemoteConnectionBase.DaemonStartBoundElsewhere(output));
    }

    public sealed class OrphanStop : Shell
    {
        /// <summary>
        /// The orphan stop SSH now runs before a start (and WSL before a deploy) names what it
        /// stopped, stops this instance's pid-less daemon, and cannot reach another instance's or
        /// its own shell.
        /// </summary>
        [SkippableFact]
        public void OrphanStop_ReportsAndStopsThisInstancesDaemon_Only()
        {
            Skip.IfNot(CanRun && (File.Exists("/usr/bin/pgrep") || File.Exists("/bin/pgrep")), "needs Linux /bin/sh, /proc and pgrep");
            WriteStub("while :; do sleep 0.2; done");
            using var orphan = StartStub();

            var otherDir = Path.Combine(_home, RemoteHostLayout.For(_instance + "x").ServerDirName);
            Directory.CreateDirectory(otherDir);
            var otherStub = Path.Combine(otherDir, "workspace-server");
            File.Copy(Path.Combine(_installDir, "workspace-server"), otherStub);
            File.SetUnixFileMode(otherStub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var otherPsi = new ProcessStartInfo(otherStub) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, RedirectStandardInput = true };
            otherPsi.ArgumentList.Add("--daemon");
            using var other = Process.Start(otherPsi)!;
            try
            {
                Assert.True(WaitFor(() => StubPids().Contains(orphan.Id)), "the orphan stub never appeared");

                var psi = new ProcessStartInfo("/bin/sh") { WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, UseShellExecute = false };
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(RemoteHostLayout.For(_instance).ReportAndKillOrphanDaemonsScript);
                psi.Environment["HOME"] = _home;
                using var p = Process.Start(psi)!;
                var output = p.StandardOutput.ReadToEndAsync();
                Assert.True(p.WaitForExit(TestTimeouts.Hang), "the orphan stop did not finish");

                Assert.Equal(orphan.Id.ToString(), RemoteHostLayout.ReportedOrphans(output.GetAwaiter().GetResult()));
                Assert.True(orphan.WaitForExit(TestTimeouts.Hang));
                Assert.Equal(0, p.ExitCode);
                Assert.False(other.HasExited);
            }
            finally
            {
                try { other.Kill(); other.WaitForExit(5_000); } catch { /* gone */ }
            }
        }

        [Theory]
        [InlineData("ORPHANS=", "")]
        [InlineData("ORPHANS=123 456\n", "123 456")]
        [InlineData("noise\nORPHANS= 7 \n", "7")]
        [InlineData("", "")]
        public void OrphanStop_ReportIsRead(string output, string expected)
            => Assert.Equal(expected, RemoteHostLayout.ReportedOrphans(output));
    }
}

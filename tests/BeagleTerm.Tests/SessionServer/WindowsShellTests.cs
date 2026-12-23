using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.WindowsShells;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

// BeagleTerm.Tests.SessionServer would shadow the real namespace (see DaemonRestoreContractTests).
namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// Windows shells on a WSL host (docs/features/windows-shells.md): what the daemon finds, what it refuses and how it
/// says so, against a fake Windows drive whose cmd.exe and whoami.exe are shell scripts.
/// </summary>
public class WindowsShellTests
{
    private const string Medium = "\"Mandatory Label\\\\Medium Mandatory Level\",\"Label\",\"S-1-16-8192\",\"\"";
    private const string High = "\"Mandatory Label\\\\High Mandatory Level\",\"Label\",\"S-1-16-12288\",\"\"";

    /// <summary>A WSL host on disk: /proc files, a drive mounted somewhere unusual, and the two programs asked.</summary>
    internal sealed class FakeHost : IDisposable
    {
        private readonly DirectoryInfo _dir = TestTemp.CreateSubdirectory("winshell-");
        public string Mount { get; }
        public string System32 { get; }
        private string Proc(string name) => Path.Combine(_dir.FullName, name);

        public FakeHost(string groups = Medium, string windowsFolder = "Windows")
        {
            Mount = Path.Combine(_dir.FullName, "drives", "d");
            System32 = Path.Combine(Mount, windowsFolder, "System32");
            Directory.CreateDirectory(System32);
            Directory.CreateDirectory(Path.Combine(Mount, "Users", "dev"));
            Directory.CreateDirectory(Proc("binfmt"));
            File.WriteAllText(Proc("osrelease"), "6.6.1-microsoft-standard-WSL2\n");
            File.WriteAllText(Proc("binfmt/WSLInterop"), "enabled\ninterpreter /init\n");
            File.WriteAllText(Proc("mounts"), $"none / ext4 rw 0 0\nD:\\134 {Mount} 9p rw,aname=drvfs 0 0\n");
            // `set` under /u is UTF-16, so a name outside ASCII survives.
            File.WriteAllBytes(Proc("set.txt"), Encoding.Unicode.GetBytes(string.Join("\r\n",
                "COMPUTERNAME=DEVBÖX", "USERNAME=dev", "SystemRoot=D:\\" + windowsFolder, "ProgramFiles=D:\\Program Files",
                "USERPROFILE=D:\\Users\\dev", "LOCALAPPDATA=D:\\Users\\dev\\AppData\\Local", "")));
            File.WriteAllText(Proc("groups.txt"), groups + "\r\n");
            Script("cmd.exe", $"case \"$*\" in '/d /u /c set') cat '{Proc("set.txt")}';; '/d /c exit 0') [ ! -e '{Proc("unreachable")}' ];; *) [ \"$WSLENV\" = {WindowsShellHost.NothingCrosses} ] && [ \"$WSL_INTEROP\" = '{InitInterop}' ] || exit 3; stty raw -echo; printf '\\033[6n'; [ \"$(head -c 6 | od -An -tx1 | tr -d ' ')\" = 1b5b313b3152 ] && exit 7; exit 1;; esac");
            Script("whoami.exe", $"cat '{Proc("groups.txt")}'");
        }

        public void Script(string name, string body, string? dir = null)
        {
            Directory.CreateDirectory(dir ?? System32);
            var path = Path.Combine(dir ?? System32, name);
            File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public string AddPwsh(string version = "7")
        {
            var dir = Path.Combine(Mount, "Program Files", "PowerShell", version);
            Script("pwsh.exe", "true", dir);
            return Path.Combine(dir, "pwsh.exe");
        }

        public string InitInterop => Proc("1_interop");
        public void Write(string name, string text) => File.WriteAllText(Proc(name), text);
        public void Delete(string name) => File.Delete(Proc(name));

        public WindowsShellHost Host(bool allowElevated = false, TimeSpan? budget = null) =>
            new(new(Proc("osrelease"), Proc("binfmt"), Proc("mounts"), InitInterop))
            {
                AllowElevated = () => allowElevated,
                ProbeBudget = budget ?? TestTimeouts.Hang,
            };

        public void Dispose() => _dir.Delete(recursive: true);
    }

    private static void LinuxOnly() => Skip.IfNot(OperatingSystem.IsLinux(), "The fake Windows programs are shell scripts");

    private static async Task<string> ReasonAsync(WindowsShellHost host, string command = WindowsShellCommand.Pwsh) =>
        (await Assert.ThrowsAsync<WindowsShellUnavailableException>(() =>
            host.ResolveAsync(command, null, "/", CancellationToken.None))).Reason;

    // ---- the drives ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("C:\\134 /mnt/c 9p rw,aname=drvfs;path=C:\\;uid=1000 0 0", "C:\\Users\\a b", "/mnt/c/Users/a b")]
    [InlineData("C: /mnt/c drvfs rw 0 0", "c:/Windows", "/mnt/c/Windows")]             // WSL 1
    [InlineData("D:\\134 /win\\040drives/d 9p rw 0 0", "D:\\x", "/win drives/d/x")]     // automount.root, with a space
    [InlineData("C:\\134 /mnt/c 9p rw 0 0", "C:\\", "/mnt/c/")]
    [InlineData("C:\\134 /mnt/c 9p rw 0 0", "E:\\x", null)]                             // not mounted
    [InlineData("C:\\134 /mnt/c 9p rw 0 0", "C:x", null)]                               // relative to a drive's own folder
    [InlineData("C:\\134 /mnt/c 9p rw 0 0", "\\\\server\\share", null)]
    [InlineData("drivers /usr/lib/wsl/drivers 9p ro,aname=drivers 0 0", "C:\\x", null)] // WSL's own 9p mounts are no drive
    public void AWindowsPath_IsFoundThroughTheMountedDrives(string mounts, string windows, string? linux) =>
        Assert.Equal(linux, WindowsDrives.Parse(mounts).ToLinux(windows));

    [Theory]
    [InlineData("/mnt/c/src/app", "C:\\src\\app")]
    [InlineData("/mnt/c", "C:\\")]
    [InlineData("/mnt/cache/x", null)]   // a prefix of the name is not the mount
    [InlineData("/home/dev/app", null)]
    public void ALinuxFolder_HasADriveSpelling_OnlyOnAMountedDrive(string linux, string? windows) =>
        Assert.Equal(windows, WindowsDrives.Parse("C:\\134 /mnt/c 9p rw 0 0").ToDrivePath(linux));

    // ---- what is offered -------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task TheListing_NamesTheComputer_AndSaysWhyAShellIsMissing()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        fake.AddPwsh();

        var l = await fake.Host().ListAsync(CancellationToken.None);

        Assert.True(l.IsWsl);
        Assert.Equal(("DEVBÖX", "dev", false), (l.Computer, l.User, l.Elevated));
        Assert.Null(l.Unavailable);
        var shells = l.Shells.ToDictionary(s => s.Command);
        Assert.Equal("PowerShell 7 (Windows · DEVBÖX)", shells[WindowsShellCommand.Pwsh].Title);
        Assert.Null(shells[WindowsShellCommand.Pwsh].Unavailable);
        Assert.Null(shells[WindowsShellCommand.Cmd].Unavailable);
        Assert.Equal("windows-not-installed", shells[WindowsShellCommand.WindowsPowerShell].Unavailable!.Reason);
        Assert.Contains("Install-Module PsBash", shells[WindowsShellCommand.PsBash].Unavailable!.Fix);
    }

    [SkippableFact]
    public async Task AHostThatIsNotWsl_HasNoWindowsSideAtAll()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        fake.Write("osrelease", "6.8.0-generic\n");
        Assert.False((await fake.Host().ListAsync(CancellationToken.None)).IsWsl);
        Assert.Equal("windows-not-wsl", await ReasonAsync(fake.Host()));
    }

    [SkippableFact]
    public async Task EachWayWindowsCannotBeReached_HasItsOwnReasonAndFix()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        var host = fake.Host();

        fake.Write("mounts", $"D:\\134 {fake.Mount}/Users 9p rw 0 0\n");
        Assert.Equal("windows-no-system", await ReasonAsync(host));
        fake.Write("mounts", "none / ext4 rw 0 0\n");
        Assert.Equal("windows-no-drive", await ReasonAsync(host));
        Assert.Contains("mount -t drvfs", (await host.ListAsync(CancellationToken.None)).Unavailable!.Fix);
        fake.Write("binfmt/WSLInterop", "disabled\n");
        Assert.Equal("windows-interop-off", await ReasonAsync(host));
        fake.Delete("binfmt/WSLInterop");
        Assert.Equal("windows-interop-off", await ReasonAsync(host));
    }

    [SkippableFact]
    public async Task AWindowsThatDoesNotAnswer_IsGivenUpOn_AndABlockedProgramIsSaidSo()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        fake.Script("cmd.exe", "exec sleep 600");
        Assert.Equal("windows-no-answer", await ReasonAsync(fake.Host(budget: TimeSpan.FromMilliseconds(300))));
        fake.Script("cmd.exe", "echo 'This program is blocked by group policy.' >&2; exit 1");
        Assert.Equal("windows-blocked", await ReasonAsync(fake.Host()));
    }

    // ---- whose shell it would be -----------------------------------------------------------------------------------

    [SkippableFact]
    public async Task AnAdministratorsShell_IsRefused_InTheListingAndAtTheStart()
    {
        LinuxOnly();
        using var fake = new FakeHost(High);
        fake.AddPwsh();

        var l = await fake.Host().ListAsync(CancellationToken.None);
        Assert.True(l.Elevated);
        Assert.Equal("windows-elevated", l.Unavailable!.Reason);
        Assert.All(l.Shells, s => Assert.Equal("windows-elevated", s.Unavailable!.Reason));
        Assert.Equal("windows-elevated", await ReasonAsync(fake.Host()));

        // Test boxes only; and then the terminal says what it is.
        var launch = await fake.Host(allowElevated: true).ResolveAsync(WindowsShellCommand.Pwsh, null, "/", CancellationToken.None);
        Assert.StartsWith("Administrator: PowerShell 7 (Windows", launch.Title);
    }

    [SkippableFact]
    public async Task RightsThatCannotBeRead_AreRefusedToo_AndEachStartAsksAgain()
    {
        LinuxOnly();
        using var fake = new FakeHost("no label here");
        fake.AddPwsh();
        var host = fake.Host();
        Assert.Equal("windows-identity-unknown", await ReasonAsync(host));
        fake.Write("groups.txt", Medium);
        await host.ResolveAsync(WindowsShellCommand.Pwsh, null, "/", CancellationToken.None);
        fake.Write("groups.txt", High);
        Assert.Equal("windows-elevated", await ReasonAsync(host));
    }

    [Theory]
    [InlineData("S-1-16-8192", false)]
    [InlineData("S-1-16-8448", false)] // medium plus
    [InlineData("S-1-16-12288", true)]
    [InlineData("S-1-16-16384", true)] // system
    [InlineData("S-1-5-32-544", null)]
    public void TheMandatoryLabel_SaysWhetherAShellIsAnAdministrators(string sid, bool? elevated) =>
        Assert.Equal(elevated, WindowsShellHost.IntegrityOf($"\"x\",\"Label\",\"{sid}\",\"\""));

    // ---- the start -------------------------------------------------------------------------------------------------

    [SkippableFact]
    public async Task AShellIsFoundByItsPath_WhereverWindowsIs_TheNewestPwshFirst()
    {
        LinuxOnly();
        using var fake = new FakeHost(windowsFolder: "WinNT");
        fake.AddPwsh("7-preview");
        var seven = fake.AddPwsh("7");

        var launch = await fake.Host().ResolveAsync(WindowsShellCommand.Pwsh, ["-NoProfile"], "/usr", CancellationToken.None);
        Assert.Equal(seven, launch.Executable);
        Assert.Equal(["-NoLogo", "-NoProfile"], launch.Args); // nothing about execution policy: Windows decides
        Assert.Equal("/usr", launch.Cwd);                      // interop gives it \\wsl.localhost\<distro>\usr

        var cmd = await fake.Host().ResolveAsync(WindowsShellCommand.Cmd, null, "/", CancellationToken.None);
        Assert.Equal(Path.Combine(fake.System32, "cmd.exe"), cmd.Executable);
        Assert.Equal("windows-unknown-shell", await ReasonAsync(fake.Host(), "windows:calc"));
    }

    [SkippableFact]
    public async Task Cmd_OpensInTheProfileFolder_ExceptOnADrive()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        var onDrive = Directory.CreateDirectory(Path.Combine(fake.Mount, "src")).FullName;
        Task<WindowsShellLaunch> In(string cwd) => fake.Host().ResolveAsync(WindowsShellCommand.Cmd, null, cwd, CancellationToken.None);
        Assert.Equal(Path.Combine(fake.Mount, "Users/dev"), (await In("/usr")).Cwd);
        Assert.Equal(onDrive, (await In(onDrive)).Cwd);
        Assert.Equal(Path.Combine(fake.Mount, "Users/dev"), (await In(onDrive + "/gone")).Cwd);
    }

    /// <summary>Interop starts nothing in a folder Windows cannot reach ("Invalid argument"), so the shell opens at home instead.</summary>
    [SkippableFact]
    public async Task AShell_OpensInTheProfileFolder_WhenWindowsCannotReachTheLinuxOne()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        fake.AddPwsh();
        Task<WindowsShellLaunch> In(string cwd) => fake.Host().ResolveAsync(WindowsShellCommand.Pwsh, null, cwd, CancellationToken.None);
        Assert.Equal("/usr", (await In("/usr")).Cwd);
        fake.Write("unreachable", "");
        Assert.Equal(Path.Combine(fake.Mount, "Users/dev"), (await In("/usr")).Cwd);
        Assert.Equal(fake.Mount, (await In(fake.Mount)).Cwd); // a drive's folder is never asked about
    }

    [SkippableFact]
    public async Task PsBash_IsOffered_WhenItsModuleIsInstalledInWindows()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        fake.AddPwsh();
        Assert.Equal("windows-no-ps-bash", await ReasonAsync(fake.Host(), WindowsShellCommand.PsBash));
        Directory.CreateDirectory(Path.Combine(fake.Mount, "Users/dev/Documents/PowerShell/Modules/PsBash/0.15.7"));
        var launch = await fake.Host().ResolveAsync(WindowsShellCommand.PsBash, null, "/", CancellationToken.None);
        Assert.Equal("Import-Module PsBash -DisableNameChecking", launch.Args[^1]);
        Assert.DoesNotContain(launch.Args, a => a.Contains("ExecutionPolicy", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>WSLENV is the only way a variable crosses: the terminal's own token and a stored secret never do.</summary>
    [Fact]
    public void Wslenv_KeepsOnlyWhatTheDaemonItselfWasStartedWith()
    {
        var daemon = new Dictionary<string, string> { ["GOPATH"] = "/go", ["BEAGLE_X"] = "1", ["API_KEY"] = "old" };
        var env = new Dictionary<string, string>
        {
            ["WSLENV"] = "GOPATH/p:BEAGLE_PROCESS_TOKEN:BEAGLE_X:API_KEY/w:OSC7577_TOKEN:MISSING",
            ["GOPATH"] = "/go", ["BEAGLE_PROCESS_TOKEN"] = "t", ["BEAGLE_X"] = "1", ["OSC7577_TOKEN"] = "o",
            ["API_KEY"] = "from the vault",
            ["WSL_INTEROP"] = "/run/WSL/4242_interop",
        };
        WindowsShellHost.ApplyEnvironment(env, "/run/WSL/1_interop", daemon.GetValueOrDefault);
        Assert.Equal("GOPATH/p", env["WSLENV"]);
        // Never the socket of the wsl.exe that started the daemon: the shell would end with it.
        Assert.Equal("/run/WSL/1_interop", env["WSL_INTEROP"]);

        var none = new Dictionary<string, string>();
        WindowsShellHost.ApplyEnvironment(none, null, _ => null);
        // Not empty: the PTY layer drops an empty value, and the child then inherits the daemon's own list.
        Assert.Equal(WindowsShellHost.NothingCrosses, none["WSLENV"]);
    }

    /// <summary>Interop waits for this answer before it starts anything: with no window attached, nobody else gives it.</summary>
    [Theory]
    [InlineData(new[] { "\u001b[6n" }, "", true)]
    [InlineData(new[] { "\u001b[6nPS>", "more \u001b[6n" }, "PS>more \u001b[6n", true)] // the program's own question is the window's
    [InlineData(new[] { "\u001b", "[6", "nPS>" }, "PS>", true)]
    [InlineData(new[] { "\u001b[", "31mred" }, "\u001b[31mred", false)]
    [InlineData(new[] { "PS>", "\u001b[6n" }, "PS>\u001b[6n", false)]
    public void InteropsOpeningQuestion_IsAnsweredOnce_AndNeverShown(string[] reads, string shown, bool answered)
    {
        var query = new OpeningCursorQuery();
        var output = new StringBuilder();
        var answers = 0;
        foreach (var read in reads)
        {
            var buffer = new byte[64];
            var n = query.Filter(buffer, Encoding.ASCII.GetBytes(read, buffer), out var answer);
            output.Append(Encoding.ASCII.GetString(buffer, 0, n));
            if (answer) answers++;
        }
        Assert.Equal(shown, output.ToString());
        Assert.Equal(answered ? 1 : 0, answers);
    }

    // ---- through the daemon ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData("windows:pwsh", "DEVBOX", "PowerShell 7 (Windows · DEVBOX)")]
    [InlineData("Windows:CMD", null, "Command Prompt (Windows)")]
    [InlineData("windows:calc", null, null)]
    [InlineData("pwsh", "DEVBOX", null)]
    public void AShellsTitle_SaysWindowsAndTheComputer(string command, string? computer, string? title) =>
        Assert.Equal(title, WindowsShellCommand.TitleOf(command, computer));

    [Fact]
    public void TheTerminal_IsNamedForIt_NeverAsThisDistrosPowerShell()
    {
        static TerminalNaming.Result Name(string? shellTitle, string? given = null) => TerminalNaming.Resolve(
            new TerminalNaming.Facts(given, "C:\\Windows\\System32\\cmd.exe", null, null, "demo", null, "windows:pwsh", [], shellTitle));
        Assert.Equal(("PowerShell 7 (Windows · DEVBOX)", TerminalNaming.SourceShell),
            (Name("PowerShell 7 (Windows · DEVBOX)").Name, Name("PowerShell 7 (Windows · DEVBOX)").Source));
        Assert.Equal("PowerShell 7 (Windows)", Name(null).Name); // adopted by a successor: the command still says
        Assert.Equal("deploys", Name("x", given: "deploys").Name);
    }

    [Fact]
    public void APaneSplit_PassesTheNameOn_InsteadOfTypingItIntoAShell() =>
        Assert.Equal(("windows:pwsh", 0), (ProcessRpcHandler.PaneCommand(["windows:pwsh"]).Command, ProcessRpcHandler.PaneCommand(["windows:pwsh"]).Args.Length));

    [SkippableFact]
    public async Task ShellList_IsTheDaemonsAnswer_OverTheWire()
    {
        LinuxOnly();
        using var fake = new FakeHost(High);
        var handler = new ProcessRpcHandler(new(), new()) { WindowsHost = fake.Host() };
        var sink = new MemoryStream();
        var client = new ServerClient(new StreamReader(Stream.Null), new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        await handler.HandleAsync("shell.list", client,
            JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, "shell.list", new { }))!, CancellationToken.None);
        var windows = JsonDocument.Parse(Encoding.UTF8.GetString(sink.ToArray())).RootElement.GetProperty("result").GetProperty("windows");
        Assert.Equal("windows-elevated", windows.GetProperty("reason").GetString());
        Assert.True(windows.GetProperty("elevated").GetBoolean());
        Assert.All(windows.GetProperty("shells").EnumerateArray(), s => Assert.False(s.GetProperty("available").GetBoolean()));
    }

    /// <summary>A real PTY and a real start: the program, its folder, its environment, its end.</summary>
    [SkippableFact]
    [Trait("Category", "Integration")]
    public async Task ASpawn_RunsTheWindowsProgram_WithNothingOfTheTerminalsNamedToCross()
    {
        LinuxOnly();
        using var fake = new FakeHost();
        fake.Write("1_interop", "");
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1") { WindowsHost = fake.Host() };
        PtyOptions? started = null;
        var spawn = sm.SpawnPtyAsync;
        sm.SpawnPtyAsync = (o, ct) => { started = o; return spawn(o, ct); };
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var managed = await sm.SpawnProcessAsync("windows:cmd", null, 80, 24, (_, _, code) => exited.TrySetResult(code), cwdOverride: "/usr");

        // Straight, not under the job-control bash, and recorded as asked so a restart resolves it again.
        Assert.Equal(Path.Combine(fake.System32, "cmd.exe"), started!.App);
        Assert.Equal(Path.Combine(fake.Mount, "Users/dev"), started.Cwd);
        Assert.Equal("windows:cmd", managed.Model.Command);
        Assert.Equal("Command Prompt (Windows · DEVBÖX)", managed.ShellTitle);
        // Nobody is attached: the daemon itself answers interop, or the program would wait for ever.
        managed.AttachAndStartReading(null);
        Assert.Equal(7, await exited.Task.WaitAsync(TestTimeouts.Hang));

        fake.Write("groups.txt", High);
        var refused = await Assert.ThrowsAsync<WindowsShellUnavailableException>(() => sm.SpawnProcessAsync("windows:cmd", null, 80, 24, null));
        Assert.Equal("windows-elevated", refused.Reason);
    }

    // ---- what the log says of a shell that ended as it started ----

    private const string Refusal = "This program is blocked by group policy.";
    private const string Secret = "s3cret-typed-ahead";

    private static async Task<string?> EndedAsItStarted(Action<ManagedProcess>? before = null, string[]? args = null,
        string prints = Refusal, int exitCode = 5, double ranSeconds = 1, string? title = "Command Prompt", bool interopAsks = false)
    {
        var pty = new FeedConnectionStandIn((interopAsks ? "\u001b[6n" : "") + prints);
        var start = DateTime.UtcNow;
        using var managed = new ManagedProcess(new ProcessModel
        {
            Id = "proc-win", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "windows:cmd", Args = args ?? [],
            Name = "cmd", Cols = 80, Rows = 24, StartedAt = start,
        }, pty, onExited: null) { ShellTitle = title, OpeningQuery = interopAsks ? new OpeningCursorQuery() : null };
        before?.Invoke(managed);
        managed.AttachAndStartReading(null);
        await EventWaiters.WaitForConditionAsync(() => managed.Preview()?.Contains(prints) == true, TestTimeouts.Hang, "its output on its screen");
        if (interopAsks) Assert.Equal(OpeningCursorQuery.Answer, ((MemoryStream)pty.WriterStream).ToArray());
        return managed.EndedAsItStarted(exitCode, start.AddSeconds(ranSeconds));
    }

    private static string Typed(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task AShellThatEndedAsItStarted_IsLoggedWithWhatItPrintedItself()
    {
        Assert.Contains(Refusal, await EndedAsItStarted());
        // The daemon's own answer to interop's opening question is not anyone's text: the reason is still given.
        Assert.Contains(Refusal, await EndedAsItStarted(interopAsks: true));

        Assert.Null(await EndedAsItStarted(exitCode: 0));
        Assert.Null(await EndedAsItStarted(ranSeconds: 4));
        Assert.Null(await EndedAsItStarted(title: null));
    }

    [Theory]
    [InlineData("the user's keys")]
    [InlineData("a paste")]
    [InlineData("another agent's text")]
    [InlineData("an agent's turn-start signal")]
    [InlineData("BeagleTerm's own line, then its Enter")]
    [InlineData("a Rerun line, typed")]
    [InlineData("a Rerun line, as arguments")]
    [InlineData("text after a terminal's reply")]
    [InlineData("a paste that looks like a terminal's reply")]
    [InlineData("a terminal's reply")] // looks like one: not proof that it is one
    [InlineData("a restored screen")]
    [InlineData("replayed output")]
    public async Task AScreenThatCanShowTheUsersText_IsNeverQuotedInTheLog(string how)
    {
        var said = await EndedAsItStarted(p =>
        {
            switch (how)
            {
                case "the user's keys": p.WriteInput(Typed(Secret + "\r"), fromUser: true); break;
                case "a paste": p.WriteInput(Typed($"\u001b[200~{Secret}\u001b[201~"), fromUser: true); break;
                case "another agent's text": p.WriteInput(Typed(Secret + "\r"), fromUser: false, "proc-agent"); break;
                case "an agent's turn-start signal": p.WriteTurnStart(Typed(Secret + "\r")); break;
                case "BeagleTerm's own line, then its Enter": p.WriteInput(Typed(Secret), fromUser: false); p.WriteInput(Typed("\r"), fromUser: false); break;
                case "a Rerun line, typed": p.WriteInput(Typed(Secret + "\r"), fromUser: false); break;
                case "text after a terminal's reply": p.WriteInput(Typed("\u001b[1;1R" + Secret), fromUser: true); break;
                case "a paste that looks like a terminal's reply": p.WriteInput(Typed($"\u001bP>|{Secret}\u001b\\"), fromUser: true); break;
                case "a terminal's reply": p.WriteInput(Typed("\u001b[1;1R"), fromUser: true); break;
                case "a restored screen": p.SeedScreen(Typed(Secret + "\r\n")); break;
                case "replayed output": p.SeedReplay([new ReplayPiece(0, Encoding.UTF8.GetBytes(Secret + "\r\n"))]); break;
            }
        }, how == "a Rerun line, as arguments" ? ["/k", Secret] : null, prints: $"'{Secret}' is not recognized");

        Assert.NotNull(said);
        Assert.DoesNotContain(Secret, said);
        Assert.DoesNotContain("recognized", said);
        Assert.Contains("exit code 5 after 1000 ms", said);
        Assert.Matches(@"\b[12] line\(s\)", said);
    }

    /// <summary>A terminal that prints one text and then waits, and takes whatever is written to it.</summary>
    private sealed class FeedConnectionStandIn(string prints) : IPtyConnection
    {
        private readonly OneText _reader = new(Encoding.UTF8.GetBytes(prints));
        public Stream ReaderStream => _reader;
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 4321;
        public int ExitCode => 0;
#pragma warning disable CS0067 // Not needed by these tests.
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int milliseconds) => _reader.Ended.Task.IsCompleted;
        public void Resize(int cols, int rows) { }
        public void Kill() => _reader.Ended.TrySetResult();
        public void Dispose() => _reader.Ended.TrySetResult();

        private sealed class OneText(byte[] text) : MemoryStream
        {
            private int _given;
            public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
            {
                if (Interlocked.Exchange(ref _given, 1) == 0) { text.CopyTo(buffer); return text.Length; }
                await Ended.Task.WaitAsync(ct);
                return 0;
            }
            public override Task<int> ReadAsync(byte[] b, int o, int c, CancellationToken ct) => ReadAsync(b.AsMemory(o, c), ct).AsTask();
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
        }
    }
}

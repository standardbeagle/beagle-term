using System.Diagnostics;
using System.Text;
using BeagleTerm.SessionServer.SmartCd;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Sessions;
using Xunit;

namespace BeagleTerm.Tests.SmartCd;

/// <summary>
/// The smart cd is on in every real daemon. It was created by the local daemon (<c>--local</c>) alone, so on every WSL
/// and SSH host, whose daemon is <c>--daemon</c>, cd and z were the plain cd: nothing recorded, nothing looked up.
/// </summary>
public class SmartCdDaemonModesTests
{
    [Theory]
    [InlineData("static async Task<int> RunDaemonAsync(string[] args)")]
    [InlineData("static async Task<int> RunLocalAsync(string[] args)")]
    public void EveryRealDaemon_HasTheSmartCd_BeforeItsServerIsBuilt(string signature)
    {
        var body = Body(ProgramSource(), signature);
        var engine = body.IndexOf("SmartCdEngine.StartForDaemon()", StringComparison.Ordinal);
        Assert.True(engine >= 0, "this daemon never starts the smart cd");
        // The server's constructor connects the engine to the projects and the other hosts.
        Assert.InRange(engine, 0, body.IndexOf("new SessionServer", StringComparison.Ordinal));
        // A live upgrade's donor saves its last visits before it hands over; the record is read when the engine is made.
        Assert.True(engine > body.IndexOf("ReceiveIfAskedAsync", StringComparison.Ordinal), "the record is read before the donor saved it");
    }

    /// <summary>
    /// The successor reads the record as soon as it hears "released", so the donor's file is saved and frozen before; and
    /// a donor that stays writes it again whatever else fails (docs/states/smart-cd-record-handover.md).
    /// </summary>
    [Fact]
    public void TheDonor_FreezesTheRecordBeforeItSaysReleased_AndThawsItFirst()
    {
        var source = DaemonSource("SessionServer.LiveUpgrade.cs");
        int At(string text)
        {
            var at = source.IndexOf(text, StringComparison.Ordinal);
            Assert.True(at >= 0 && at == source.LastIndexOf(text, StringComparison.Ordinal), $"not exactly once: {text}");
            return at;
        }
        var frozen = At("smartCd.Store.Freeze(");
        Assert.True(At("SaveState(handingOver: true)") < frozen, "the last visits are not saved before the freeze");
        Assert.True(frozen < At("SendAsync(\"released\""), "the successor may read a record the donor still writes");
        Assert.True(At("Store.Thaw()") < At("Mailboxes.Thaw()"), "a failing mailbox thaw would leave the record frozen");
    }

    private static string ProgramSource() => DaemonSource("Program.cs");

    private static string DaemonSource(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeagleTerm.sln"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir.FullName, "src", "BeagleTerm.SessionServer", file));
    }

    private static string Body(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        var next = source.IndexOf("\nstatic ", start, StringComparison.Ordinal);
        return next < 0 ? source[start..] : source[start..next];
    }
}

/// <summary>
/// The daemon a WSL or SSH host runs, as a real process with its own HOME, runtime and temp directories: what a cd typed
/// on such a host does. It reaches no developer daemon, socket, record or zoxide database.
/// </summary>
[Trait("Category", "Integration")]
[Collection("LiveUpgrade")]
public sealed class SmartCdDaemonProcessTests : IDisposable
{
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "BeagleTerm.SessionServer.dll");

    private readonly DirectoryInfo _root = TestTemp.CreateSubdirectory("smartcd-daemon-");
    private readonly ShortSocketDir _runtime = ShortSocketDir.Create("sc"); // counts against sun_path's 108 bytes
    private readonly StringBuilder _stderr = new();

    private string SocketPath => Path.Combine(_runtime.Path, "session-server.sock");
    private string Home => Path.Combine(_root.FullName, "home");

    public void Dispose()
    {
        _runtime.Dispose();
        try { _root.Delete(recursive: true); } catch (IOException) { }
    }

    [SkippableFact]
    public async Task ARemoteHostsDaemon_RecordsVisits_AndResolvesCdAndZ()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "--daemon serves a Unix host");
        Skip.IfNot(File.Exists(ServerDll), "the session server was not built beside the tests");
        if (!OperatingSystem.IsLinux()) return;
        _root.CreateSubdirectory("tmp");
        Directory.CreateDirectory(_runtime.Path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var from = Directory.CreateDirectory(Path.Combine(Home, "work", "core", "dev-setup")).FullName;
        var personal = Directory.CreateDirectory(Path.Combine(Home, "work", "personal")).FullName;
        var elsewhere = Directory.CreateDirectory(Path.Combine(Home, "attic", "keepsakes")).FullName;

        using var daemon = Start();
        try
        {
            await using var client = await ConnectAsync(daemon);
            var sm = LiveUpgradeTests.Result(await client.RequestAsync("sm.connect", new { connectionKind = "local" }), "sm.connect")
                .GetProperty("sessionManagerId").GetString()!;

            // Recorded: a visit reaches the host's record.
            await CdAsync(client, sm, $"cd {elsewhere}", elsewhere);
            await CdAsync(client, sm, $"cd {from}", from);
            var record = Path.Combine(Home, ".config", "beagleterm", "smart-cd.json");
            await UntilAsync(() => Task.FromResult(File.Exists(record) && ReadShared(record).Contains(elsewhere)), "the visit to be recorded");

            // On a machine with zoxide that is the database asked, and it hears of a visit after the built-in record does.
            if (ZoxideClient.Locate(Environment.GetEnvironmentVariable("PATH")) is not null)
            {
                var database = Path.Combine(_root.FullName, "zoxide", "db.zo");
                await UntilAsync(() => Task.FromResult(File.Exists(database) && ReadShared(database, Encoding.Latin1).Contains(elsewhere)), "zoxide to hear of it");
            }

            // Looked up: a visited folder by its name, and one beside an ancestor that nobody visited.
            await CdAsync(client, sm, "z keepsakes", elsewhere);
            foreach (var command in new[] { "cd personal", "z personal" })
            {
                await CdAsync(client, sm, $"cd {from}", from);
                await CdAsync(client, sm, command, personal);
            }
        }
        finally
        {
            try
            {
                daemon.Kill(entireProcessTree: true);
                daemon.WaitForExit(TestTimeouts.Hang);
            }
            catch (InvalidOperationException) { /* it is gone */ }
        }
    }

    private static string ReadShared(string path, Encoding? encoding = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, encoding ?? Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>Runs one command and asserts the directory its completion reports.</summary>
    private static async Task CdAsync(DaemonWireClient client, string sm, string command, string expected)
    {
        LiveUpgradeTests.Result(await client.RequestAsync("sm.exec", new { sessionId = sm, command, bashMode = true }), command);
        var done = (await client.WaitForNotificationAsync("sm.complete")).GetProperty("params");
        Assert.True(done.GetProperty("cwd").GetString() == expected, $"`{command}` should end in {expected}: {done}");
    }

    private async Task UntilAsync(Func<Task<bool>> done, string what)
    {
        var waited = Stopwatch.StartNew();
        while (!await done())
        {
            if (waited.Elapsed > TestTimeouts.Hang) Assert.Fail($"timed out waiting for {what}\n{Errors()}");
            await Task.Delay(50);
        }
    }

    private async Task<DaemonWireClient> ConnectAsync(Process starting)
    {
        await UntilAsync(() => starting.HasExited
            ? throw new InvalidOperationException($"the daemon exited before binding its socket:\n{Errors()}")
            : Task.FromResult(File.Exists(SocketPath) && File.Exists(SocketPath + ".key")), "the daemon's socket");
        var client = await DaemonWireClient.ConnectSocketAsync(SocketPath);
        LiveUpgradeTests.Result(await client.RequestAsync("auth", new { key = (await File.ReadAllTextAsync(SocketPath + ".key")).Trim() }), "auth");
        return client;
    }

    private string Errors() { lock (_stderr) return _stderr.ToString(); }

    private Process Start()
    {
        var psi = new ProcessStartInfo(BeagleTerm.Utilities.LaunchDirectory.Program("dotnet"))
        {
            WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { ServerDll, "--daemon" },
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var setting in BeagleTerm.Utilities.PathSettings.All) psi.Environment.Remove(setting.Variable);
        foreach (var name in new[] { "BEAGLETERM_INSTANCE", "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME" })
            psi.Environment.Remove(name);
        psi.Environment["HOME"] = Home;
        psi.Environment["TMPDIR"] = Path.Combine(_root.FullName, "tmp");
        psi.Environment["BEAGLE_RUNTIME_DIR"] = _runtime.Path;
        psi.Environment["BEAGLE_SERVER_LOG"] = Path.Combine(_root.FullName, "server.log");
        psi.Environment["BEAGLE_SPARE_HOST"] = "off";
        psi.Environment["BEAGLE_PTY_HOST"] = "off";
        psi.Environment["_ZO_DATA_DIR"] = Path.Combine(_root.FullName, "zoxide");

        var p = Process.Start(psi)!;
        p.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (_stderr) _stderr.AppendLine(line); };
        p.BeginErrorReadLine();
        p.OutputDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        return p;
    }
}

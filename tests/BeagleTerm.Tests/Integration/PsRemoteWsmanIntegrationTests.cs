using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.PowerShell;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.PowerShell.Types;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Services;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.RemoteTerminals;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.App;
using BeagleTerm.Tests.Helpers;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// <c>psremote://localhost?transport=wsman</c> against WinRM on the machine running the tests.
///
/// <para>
/// Needs a THROWAWAY Windows machine with remoting turned on, which is what the
/// <c>wsman-remoting</c> job of <c>.github/workflows/dotnet-tests.yml</c> makes of a hosted
/// <c>windows-latest</c> runner (<c>scripts/ci/setup-wsman-loopback.ps1</c>: Enable-PSRemoting, a
/// JEA-style restricted endpoint, an HTTPS listener with a self-signed certificate). Opt-in with
/// <c>BEAGLE_WSMAN_TESTS=1</c>; never on a developer's machine or a shared box, whose WinRM
/// configuration is theirs. The standing target is a throwaway Windows Server VM on buildhost3; the
/// hosted job is manual-only.
/// </para>
/// <para>
/// The account must be able to authenticate to WinRM on loopback. A Microsoft-account / Windows
/// Hello sign-in cannot with default credentials (Windows holds none — 0x8009030E), and a
/// UAC-filtered admin token is refused unless the user is in Remote Management Users; set
/// <c>BEAGLE_WSMAN_CREDENTIAL</c> (see <see cref="Cred"/>) for a password account on such a box.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "WSMan")]
public sealed class PsRemoteWsmanIntegrationTests
{
    /// <summary>The restricted endpoint the CI setup registers: only Get-Date and Get-Command are visible.</summary>
    internal const string JeaEndpoint = "BeagleTerm.Jea";

    /// <summary>The endpoint the setup registers with a one-hour maximum.</summary>
    internal const string CappedEndpoint = "BeagleTerm.OneHour";

    private readonly ITestOutputHelper _output;

    public PsRemoteWsmanIntegrationTests(ITestOutputHelper output) => _output = output;

    private static void RequireWsman()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "WinRM (WSMan) remoting is a Windows client");
        Skip.IfNot(Environment.GetEnvironmentVariable("BEAGLE_WSMAN_TESTS") == "1",
            "set BEAGLE_WSMAN_TESTS=1 on a throwaway machine with remoting enabled (the CI wsman-remoting job)");
    }

    /// <summary>
    /// The account the tests connect as: the signed-in user (default credentials) unless
    /// <c>BEAGLE_WSMAN_CREDENTIAL</c> names a file written by
    /// <c>Get-Credential | Export-Clixml &lt;file&gt;</c> — DPAPI-encrypted for the user who wrote it,
    /// so the password is never in plain text, in an environment variable or in a log. Needed on a
    /// machine whose user signs in with a Microsoft account and Windows Hello: such a logon holds no
    /// NTLM credentials, so a loopback Negotiate with default credentials fails (0x8009030e) — and
    /// on a VM whose test account is not the one running the tests.
    /// </summary>
    private static readonly System.Management.Automation.PSCredential? Cred = LoadCredential();

    private static System.Management.Automation.PSCredential? LoadCredential()
    {
        var file = Environment.GetEnvironmentVariable("BEAGLE_WSMAN_CREDENTIAL");
        if (string.IsNullOrEmpty(file) || !OperatingSystem.IsWindows()) return null;
        // Outside a runspace the deserializer hands back a Deserialized.PSCredential property bag;
        // its Password comes back as the SecureString (DPAPI-decrypted), so rebuild the credential.
        var o = System.Management.Automation.PSSerializer.Deserialize(File.ReadAllText(file));
        if (o is System.Management.Automation.PSObject { BaseObject: System.Management.Automation.PSCredential c }) return c;
        if (o is System.Management.Automation.PSObject bag
            && bag.Properties["UserName"]?.Value is string user
            && bag.Properties["Password"]?.Value is System.Security.SecureString password)
            return new System.Management.Automation.PSCredential(user, password);
        throw new InvalidOperationException("BEAGLE_WSMAN_CREDENTIAL does not hold an exported PSCredential");
    }

    private static PsRemoteTransportConfig Config(string options = "") =>
        (PsRemoteTransportConfig)TransportConfig.Parse("psremote://localhost?transport=wsman" + options)!;

    [SkippableFact]
    public async Task Open_GetProcess_ArrivesAsObjects()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var channel = await PsRemoteChannel.OpenAsync(Config(), Cred, "wsman-objects", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, Config().Uri!);

        Assert.True(channel.CanReattach);
        Assert.Null(channel.TerminalBlock);
        Assert.True(channel.Endpoint.WindowsBuild >= PsRemoteTerminalBlock.FirstBuildWithConPty, $"build {channel.Endpoint.WindowsBuild}");
        var objects = new List<ObjectData>();
        var errors = new List<string>();
        await sm.ExecuteAsync("Get-Process | Select-Object -First 3", _ => { }, objects.Add, errors.Add, cts.Token);

        Assert.Empty(errors);
        Assert.Equal(3, objects.Count);
        Assert.All(objects, o => Assert.NotEmpty(o.Properties));
        _output.WriteLine(string.Join(", ", objects.Select(o => o.DisplayName)));
    }

    /// <summary>A real terminal there, in a holder process of its own, while the session server that opened it goes and another comes.</summary>
    [SkippableTheory]
    [InlineData("", 7)] // PowerShell 7 is there, and is taken without being named
    [InlineData("&configuration=Microsoft.PowerShell", 5)]
    public async Task ATerminalInItsHolder_OutlivesTheServerThatOpenedIt(string endpoint, int major)
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        async Task<string> ReadUntilAsync(HostPtyConnection terminal, string what)
        {
            var seen = new StringBuilder();
            var buffer = new byte[4096];
            while (!seen.ToString().Contains(what, StringComparison.Ordinal))
            {
                var n = await terminal.ReaderStream.ReadAsync(buffer, cts.Token);
                Assert.True(n > 0, $"it ended ({terminal.State?.ToJsonString()}) after: {seen}");
                seen.Append(Encoding.UTF8.GetString(buffer, 0, n));
                terminal.Stored();
            }
            return seen.ToString();
        }

        var (first, info) = await RemoteHolderLauncher.ConnectAsync(Config(endpoint), Cred, mayCompile: major < 6, cts.Token);
        _output.WriteLine($"PowerShell {info.PsVersion}, Windows build {info.WindowsBuild}, kept for {info.KeptForSeconds} s");
        Assert.StartsWith($"{major}.", info.PsVersion);
        var options = new Porta.Pty.PtyOptions { App = "cmd.exe", CommandLine = [], Cwd = @"C:\", Cols = 100, Rows = 30 };
        var opened = await first.SpawnAsync(options, cts.Token, ownEnvironment: false);
        // cmd puts the two halves together, so the echo of the typing is not taken for the answer.
        opened.WriterStream.Write("set A=from-the-first& call echo it-is-%A%-server\r"u8);
        await ReadUntilAsync(opened, "it-is-from-the-first-server");
        var (session, at, holder) = (opened.Session, opened.Consumed, first.HostPid);
        Assert.True(await first.NoteAsync(session, "note", cts.Token)); // without one it ends with its server
        await first.DisposeAsync();

        var (second, _) = await RemoteHolderLauncher.ConnectAsync(Config(endpoint), Cred, mayCompile: major < 6, cts.Token);
        await using (second)
        {
            Assert.Equal(holder, second.HostPid);
            var again = await second.AttachAsync(session, at, 0, cts.Token);
            // The same cmd: it still has the variable.
            again.WriterStream.Write("call echo still-%A%-server\r"u8);
            await ReadUntilAsync(again, "still-from-the-first-server");
            again.Resize(132, 43);
            again.WriterStream.Write("mode con\r"u8);
            await ReadUntilAsync(again, "132");
            again.WriterStream.Write("exit 7\r"u8);
            Assert.True(await Task.Run(() => again.WaitForExit((int)TestTimeouts.Hang.TotalMilliseconds)));
            Assert.Equal(7, again.ExitCode);
            again.Dispose();
        }
    }

    [SkippableFact]
    public async Task JeaEndpoint_RefusesATerminal_AndSaysWhy()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var no = await Assert.ThrowsAsync<RemoteTerminalRefusedException>(() =>
            RemoteHolderLauncher.ConnectAsync(Config($"&configuration={JeaEndpoint}"), Cred, mayCompile: true, cts.Token));
        Assert.Contains($"endpoint {JeaEndpoint} runs only the commands", no.Message);
    }

    /// <summary>
    /// What Windows PowerShell's compiler leaves there: asked for first, in a folder of its own, gone as soon as the terminal can
    /// be opened; a crashed session's folder goes at the next connect, and nothing that is not ours.
    /// </summary>
    [SkippableFact]
    public async Task CompilingInWindowsPowerShell_IsAskedFor_AndLeavesNoFile()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var stock = Config("&configuration=Microsoft.PowerShell");
        string temp;
        using (var runspace = await PsRemoteConnector.OpenAsync(stock, Cred, cts.Token))
        using (var ask = System.Management.Automation.PowerShell.Create(runspace))
            temp = Assert.Single(await ask.AddScript("[IO.Path]::GetTempPath()").InvokeAsync().WaitAsync(cts.Token)).ToString();

        // No Windows process has the number 3, so these sessions are over.
        var left = Directory.CreateDirectory(Path.Combine(temp, WsmanTarget.FolderPrefix + "3-1"));
        var foreign = Directory.CreateDirectory(Path.Combine(temp, WsmanTarget.FolderPrefix + "3-2"));
        var named = Directory.CreateDirectory(Path.Combine(temp, WsmanTarget.FolderPrefix + "notes"));
        await File.WriteAllTextAsync(Path.Combine(left.FullName, "abcd1234.dll"), "", cts.Token);
        await File.WriteAllTextAsync(Path.Combine(left.CreateSubdirectory("abcd1234").FullName, "abcd1234.0.cs"), "", cts.Token);
        await File.WriteAllTextAsync(Path.Combine(foreign.FullName, "letter.docx"), "", cts.Token);
        await File.WriteAllTextAsync(Path.Combine(foreign.FullName, "abcd1234.dll"), "", cts.Token);
        var made = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var watch = new FileSystemWatcher(temp) { IncludeSubdirectories = true, InternalBufferSize = 64 * 1024 };
        FileSystemEventHandler note = (_, e) => made.Enqueue(e.Name ?? "");
        watch.Created += note;
        try
        {
            watch.EnableRaisingEvents = true;
            var question = await Assert.ThrowsAsync<RemoteTerminalRefusedException>(async () =>
            {
                await using var asking = new WsmanTarget(stock, Cred, mayCompile: false);
                await asking.OpenAsync(cts.Token);
            });
            Assert.Equal(RemoteTerminalRefusedException.CompileNotAgreed, question.Reason);
            Assert.DoesNotContain(made, name => name.EndsWith(".0.cs", StringComparison.OrdinalIgnoreCase));
            Assert.True(left.Exists);

            await using var target = new WsmanTarget(stock, Cred, mayCompile: true);
            await target.OpenAsync(cts.Token);
            await Task.Delay(TimeSpan.FromSeconds(1), cts.Token); // the watcher's last events
            foreach (var name in made) _output.WriteLine(name);
            foreach (var still in Directory.GetFileSystemEntries(temp, WsmanTarget.FolderPrefix + "*", SearchOption.TopDirectoryOnly)
                         .SelectMany(f => Directory.GetFileSystemEntries(f, "*", SearchOption.AllDirectories).Prepend(f)))
                _output.WriteLine($"still there: {still}");
            var sources = made.Where(n => n.EndsWith(".0.cs", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.NotEmpty(sources);
            Assert.All(sources, n => Assert.StartsWith(WsmanTarget.FolderPrefix, n));
            Assert.Equal([foreign.FullName, named.FullName],
                Directory.GetDirectories(temp, WsmanTarget.FolderPrefix + "*").Order(StringComparer.Ordinal));
            Assert.Equal(2, foreign.GetFiles().Length);
        }
        finally
        {
            watch.Created -= note;
            foreach (var folder in new[] { left, foreign, named })
                if (Directory.Exists(folder.FullName)) folder.Delete(recursive: true);
        }
    }

    [SkippableFact]
    public async Task JeaEndpoint_RefusesWhatItDoesNotExpose_Cleanly()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var config = Config($"&configuration={JeaEndpoint}");
        var channel = await PsRemoteChannel.OpenAsync(config, Cred, "wsman-jea", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, config.Uri!);

        Assert.True(channel.Endpoint.IsRestricted, $"language mode {channel.Endpoint.LanguageMode}");
        Assert.True(channel.Endpoint.CommandsOnly, $"language mode {channel.Endpoint.LanguageMode}");

        var terminal = await Assert.ThrowsAsync<PsRemoteException>(() => sm.SpawnProcessAsync("vim", null, 80, 24, null, cts.Token));
        Assert.Contains($"endpoint {JeaEndpoint} runs only the commands", terminal.Message);

        // What the endpoint exposes runs. NoLanguage refuses ANY script — AddScript("Get-Date") too —
        // so the line must go over as a plain invocation (PsRemoteCommandLine), parameters included.
        var allowed = new List<ObjectData>();
        var allowedText = new List<OutputBlock>();
        var allowedErrors = new List<string>();
        await sm.ExecuteAsync("Get-Date", allowedText.Add, allowed.Add, allowedErrors.Add, cts.Token);
        Assert.Empty(allowedErrors);
        Assert.True(allowed.Count + allowedText.Count > 0);
        var formatted = new List<string>();
        await sm.ExecuteAsync("Get-Date -Format yyyy", o => formatted.Add(o.Content), o => formatted.Add(o.DisplayName),
            allowedErrors.Add, cts.Token);
        Assert.Empty(allowedErrors);
        Assert.Contains(DateTime.Now.Year.ToString(), string.Join("\n", formatted));

        // A line that needs the language is refused HERE, with the reason, before it is sent.
        var language = await Assert.ThrowsAsync<PsRemoteException>(() =>
            sm.ExecuteAsync("$d = Get-Date; $d", _ => { }, _ => { }, _ => { }, cts.Token));
        Assert.Equal(PsRemoteFailure.Unsupported, language.Reason);
        Assert.Contains("runs commands only", PsRpcHandler.DescribeExecFault("sm.exec", language));

        // What it does not is refused, with the endpoint's own words, as a command error — the
        // session stays usable.
        // A remote endpoint reports it on the error stream, or as a terminating error: either way
        // the user reads the endpoint's own refusal, never the opaque internal error.
        var errors = new List<string>();
        string shown;
        try
        {
            await sm.ExecuteAsync("Get-Process", _ => { }, _ => { }, errors.Add, cts.Token);
            shown = string.Join("\n", errors);
        }
        catch (Exception ex)
        {
            shown = PsRpcHandler.DescribeExecFault("sm.exec", ex);
        }
        _output.WriteLine(shown);
        Assert.Contains("Get-Process", shown);
        Assert.NotEqual(RpcErrorScrub.PublicInternalError, shown);

        await sm.ExecuteAsync("Get-Date", _ => { }, _ => { }, _ => { }, cts.Token);
    }

    private async Task<PsRemoteException> FailureAsync(string uri, System.Management.Automation.PSCredential? credential)
    {
        using var hang = TestTimeouts.HangToken();
        var ex = await Assert.ThrowsAsync<PsRemoteException>(async () =>
            (await PsRemoteConnector.OpenAsync((PsRemoteTransportConfig)TransportConfig.Parse(uri)!, credential, hang.Token)).Dispose());
        _output.WriteLine($"{ex.Reason}: {ex.Message} | {ex.Detail}");
        return ex;
    }

    /// <summary>Nothing listens on that port: WinRM is stopped or was never enabled, which is not a firewall.</summary>
    [SkippableFact]
    public async Task AStoppedService_IsToldFromAFirewall_WithTheCommandThatStartsIt()
    {
        RequireWsman();
        var ex = await FailureAsync("psremote://localhost:5999?transport=wsman", Cred);
        Assert.Equal("Enable-PSRemoting -Force", ex.Setup?.Command);
        Assert.Contains("needs setup", ex.Message);
    }

    /// <summary>Real WinRM's refusal of a host named by its address, with TrustedHosts as Windows ships it (empty).</summary>
    [SkippableFact]
    public async Task AHostNotInTrustedHosts_IsItsOwnAnswer()
    {
        RequireWsman();
        var address = System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName())
            .First(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork).ToString();
        var secret = new System.Security.SecureString();
        foreach (var c in Guid.NewGuid().ToString("N")) secret.AppendChar(c);

        var ex = await FailureAsync($"psremote://{address}?transport=wsman", new System.Management.Automation.PSCredential("nobody", secret));

        Assert.Equal(PsRemoteFailure.NotTrusted, ex.Reason);
        Assert.Contains($"-Value '{address}' -Concatenate", ex.Setup!.Command);
        Assert.StartsWith("this computer", ex.Setup.RunOn);
    }

    [SkippableFact]
    public async Task MissingEndpoint_IsReportedByName()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ex = await Assert.ThrowsAsync<PsRemoteException>(() =>
            PsRemoteChannel.OpenAsync(Config("&configuration=No.Such.Endpoint"), Cred, "wsman-missing", null, cts.Token));
        _output.WriteLine($"{ex.Reason}: {ex.Message} | {ex.Detail}");
        Assert.Equal(PsRemoteFailure.EndpointUnavailable, ex.Reason);
        Assert.Contains("No.Such.Endpoint", ex.Message);
    }

    [SkippableFact]
    public async Task Disconnect_ThenReconnect_ResumesARunningCommandsOutput()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var runspace = await PsRemoteConnector.OpenAsync(Config(), Cred, cts.Token);
        using var host = PowerShellHost.ForRemoteRunspace(runspace, BeagleServices.Converters, "wsman-resume");

        var lines = new List<string>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLine(string s) { lock (lines) lines.Add(s); first.TrySetResult(); }
        var run = host.ExecuteAsync("1..6 | ForEach-Object { \"tick $_\"; Start-Sleep -Milliseconds 700 }",
            o => OnLine(o.Content), o => OnLine(o.DisplayName), _ => { }, cts.Token);

        await first.Task.WaitAsync(cts.Token);
        // The network goes away: the session, and the command in it, stay on the server.
        runspace.Disconnect();
        Assert.False(run.IsCompleted, "a disconnected command must not be reported finished");
        await Task.Delay(1500, cts.Token);

        runspace.Connect();
        Assert.True(host.ResumeDisconnected());
        await run.WaitAsync(cts.Token);

        lock (lines)
        {
            _output.WriteLine(string.Join(" | ", lines));
            for (var i = 1; i <= 6; i++) Assert.Contains($"tick {i}", lines);
        }
    }

    [SkippableFact]
    public async Task DaemonRestart_ReattachesTheSameSession_ByInstanceId()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var config = Config();

        // The daemon that started it lets go at exit (ReleaseForReattach), leaving it disconnected.
        var channel = await PsRemoteChannel.OpenAsync(config, Cred, "wsman-restart-a", null, cts.Token);
        var id = channel.InstanceId;
        using (var before = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, config.Uri!))
        {
            await before.ExecuteAsync("$global:kept = 'still here'", _ => { }, _ => { }, _ => { }, cts.Token);
            Assert.True(channel.ReleaseForReattach());
        }

        // It is listed among the user's sessions on the host...
        var listed = await PsRemoteConnector.ListDisconnectedAsync(config, Cred, cts.Token);
        Assert.Contains(listed, s => s.InstanceId == id);

        // ...and the next daemon picks the SAME session up, state intact.
        var again = await PsRemoteChannel.OpenAsync(config, Cred, "wsman-restart-b", id, cts.Token);
        using var after = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-2", again, config.Uri!);
        Assert.True(again.Reattached);
        Assert.Equal(id, again.InstanceId);
        var said = new List<string>();
        await after.ExecuteAsync("$global:kept", o => said.Add(o.Content), o => said.Add(o.DisplayName), _ => { }, cts.Token);
        Assert.Contains("still here", string.Join("\n", said));
    }

    /// <summary>
    /// A session found again while a command still runs in it: its output goes on at once, not only when the command has
    /// ended, and the session is not taken for a restricted one because it was busy when it was asked what it is.
    /// </summary>
    [SkippableFact]
    public async Task ASessionFoundAgain_WithACommandRunning_ReadsItOnAtOnce()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var config = Config();
        const int last = 45;

        var channel = await PsRemoteChannel.OpenAsync(config, Cred, "wsman-busy-a", null, cts.Token);
        var id = channel.InstanceId;
        var began = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Kept to the end: only the link goes, and nothing here stops the command.
        using var before = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, config.Uri!);
        var cutOff = before.ExecuteAsync($"1..{last} | ForEach-Object {{ \"tick $_\"; Start-Sleep -Seconds 1 }}",
            _ => began.TrySetResult(), _ => began.TrySetResult(), _ => { }, cts.Token);
        await began.Task.WaitAsync(cts.Token);
        Assert.True(channel.ReleaseForReattach());
        _ = cutOff.ContinueWith(t => t.Exception, TaskScheduler.Default); // how it ends here is not the point

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var again = await PsRemoteChannel.OpenAsync(config, Cred, "wsman-busy-b", id, cts.Token);
        _output.WriteLine($"found again after {clock.Elapsed.TotalSeconds:0.0} s, language {again.Endpoint.LanguageMode}, " +
            $"PowerShell {again.Endpoint.PsVersion}, folder {again.Host.GetCurrentDirectory()}");
        using var after = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-2", again, config.Uri!);
        Assert.True(again.Reattached);
        var running = again.TakeResumedCommand();
        Assert.NotNull(running);
        var reading = after.DrainResumedCommandAsync(running);
        while (!reading.IsCompleted && !after.Console.GetHistory().Any(e => e.Kind is HistoryEntryKind.Output or HistoryEntryKind.Object))
            await Task.Delay(100, cts.Token);
        var firstOutput = clock.Elapsed;
        var ended = reading.IsCompleted;
        await reading.WaitAsync(cts.Token);
        var shown = JsonSerializer.Serialize(after.Console.GetHistory());
        _output.WriteLine($"first output after {firstOutput.TotalSeconds:0.0} s, the command's end after {clock.Elapsed.TotalSeconds:0.0} s");

        Assert.Contains($"tick {last}", shown);
        Assert.False(ended, "the output came only when the command had ended");
        Assert.False(again.Endpoint.IsRestricted, $"language mode {again.Endpoint.LanguageMode}");
        Assert.True(firstOutput < TimeSpan.FromSeconds(last / 2), $"first output after {firstOutput.TotalSeconds:0.0} s");
        var said = new List<string>();
        await after.ExecuteAsync("$x = 'usable'; $x", o => said.Add(o.Content), o => said.Add(o.DisplayName), _ => { }, cts.Token);
        Assert.Contains("usable", string.Join("\n", said));
    }

    /// <summary>
    /// The host ended the session while the link was down (its time was over, or the host restarted). The connect of the
    /// same session then fails every time, so a new one has to take its place.
    /// </summary>
    [SkippableFact]
    public async Task ASessionThatEndedWhileTheLinkWasDown_IsReplaced()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        var config = Config();
        var channel = await PsRemoteChannel.OpenAsync(config, Cred, "wsman-ended", null, cts.Token);
        var id = channel.InstanceId;
        var process = 0;
        await channel.Host.ExecuteAsync("$PID", o => int.TryParse(o.Content, out process), o => int.TryParse(o.DisplayName, out process),
            _ => { }, cts.Token);
        Assert.NotEqual(0, process);
        Assert.NotEqual(Environment.ProcessId, process);

        // Before a session manager listens, whose own recovery would connect it again before the host has ended it.
        var runspace = channel.Host.GetRunspace();
        runspace.Disconnect();
        using (var there = System.Diagnostics.Process.GetProcessById(process))
        {
            there.Kill();
            await there.WaitForExitAsync(cts.Token);
        }
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try { _output.WriteLine($"first try: {await channel.RecoverAsync(mayReplaceHost: false, cts.Token)}"); }
        catch (PsRemoteException ex) { _output.WriteLine($"first try: {ex.Reason}, {ex.Detail}"); }
        _output.WriteLine($"after {clock.Elapsed.TotalSeconds:0.0} s the session is {runspace.RunspaceStateInfo.State}");

        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, config.Uri!);
        sm.RetryRemoteIfDown();
        while (channel.LinkDown && clock.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(100, cts.Token);
        _output.WriteLine($"after {clock.Elapsed.TotalSeconds:0.0} s the link is {(channel.LinkDown ? "still down" : "back")}");

        Assert.False(channel.LinkDown, "the session that ended was never replaced");
        Assert.NotEqual(id, channel.InstanceId);
        var said = new List<string>();
        await sm.ExecuteAsync("$x = 'usable'; $x", o => said.Add(o.Content), o => said.Add(o.DisplayName), _ => { }, cts.Token);
        Assert.Contains("usable", string.Join("\n", said));
    }

    /// <summary>What the host granted is what a connection reports, and what the listing shows after a disconnect.</summary>
    [SkippableFact]
    public async Task TheSessionIsKeptForADay_OrForAsLongAsTheHostAllows()
    {
        RequireWsman();
        using var hang = TestTimeouts.HangToken();
        using (var channel = await PsRemoteChannel.OpenAsync(Config(), Cred, "wsman-idle", null, hang.Token))
            Assert.Equal(86_400, channel.IdleLimit!.GrantedSeconds);

        var capped = Config($"&configuration={CappedEndpoint}");
        var limited = await PsRemoteChannel.OpenAsync(capped, Cred, "wsman-idle-capped", null, hang.Token);
        var id = limited.InstanceId;
        _output.WriteLine(limited.IdleLimit!.Sentence("the host"));
        Assert.Equal(3600, limited.IdleLimit.GrantedSeconds);
        Assert.True(limited.IdleLimit.Capped);
        Assert.True(limited.ReleaseForReattach());

        var listed = await PsRemoteConnector.ListDisconnectedAsync(capped, Cred, hang.Token);
        Assert.Equal(3600, Assert.Single(listed, s => s.InstanceId == id).KeptForSeconds);
        (await PsRemoteChannel.OpenAsync(capped, Cred, "wsman-idle-end", id, hang.Token)).Dispose();
    }

    /// <summary>A recorded session that is gone comes back as a new one that says so.</summary>
    [SkippableFact]
    public async Task ARecordedSessionThatIsGone_IsReplaced_AndSaysSo()
    {
        RequireWsman();
        using var hang = TestTimeouts.HangToken();
        using var channel = await PsRemoteChannel.OpenAsync(Config(), Cred, "wsman-gone", Guid.NewGuid(), hang.Token);
        Assert.True(channel.ReplacedLostSession);
        Assert.False(channel.Reattached);
    }

    [SkippableFact]
    public async Task Https_SelfSignedCertificate_IsRefusedByDefault_AndAcceptedOnlyWithTheOptIn()
    {
        RequireWsman();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));

        var refused = await Assert.ThrowsAsync<PsRemoteException>(() =>
            PsRemoteChannel.OpenAsync(Config("&ssl=1"), Cred, "wsman-https-default", null, cts.Token));
        _output.WriteLine($"{refused.Reason}: {refused.Message} | {refused.Detail}");
        Assert.Equal(PsRemoteFailure.CertificateRejected, refused.Reason);

        var insecure = Config("&ssl=1&skipca=1&skiprevocation=1");
        Assert.True(insecure.SkipsCertificateChecks);
        var channel = await PsRemoteChannel.OpenAsync(insecure, Cred, "wsman-https-optin", null, cts.Token);
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, insecure.Uri!);
        var objects = new List<ObjectData>();
        await sm.ExecuteAsync("Get-Process | Select-Object -First 1", _ => { }, objects.Add, _ => { }, cts.Token);
        Assert.Single(objects);
    }

    /// <summary>
    /// A tab over real WinRM: its commands run on the server, and the session server that carries them is this
    /// computer's. A file, Git or upload request for the tab must be refused by name in the window AND in the daemon
    /// (which is asked directly here, as a window that lost track of the host would), must leave the file of that path
    /// on this disk alone, and must leave the tab working. The server is this same machine, which is what makes a
    /// request served from the local disk visible: the file is really there.
    /// </summary>
    [SkippableFact]
    public async Task FilesGitAndUploads_AreRefusedNamingTheServer_AndTheTabGoesOnWorking()
    {
        RequireWsman();
        Skip.If(Cred is not null, "sm.connect signs in as the user running the tests; BEAGLE_WSMAN_CREDENTIAL names another");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(180));
        var ct = cts.Token;
        var config = Config();
        var refusal = config.HostWorkRefusal!;
        Assert.Contains("reaches localhost through PowerShell remoting", refusal);

        using var tmp = TestTempDir.Create("wsman-refusals");
        var file = Path.Combine(tmp.Path, "web.config");
        var upload = Path.Combine(tmp.Path, "upload.txt");
        var target = Directory.CreateDirectory(Path.Combine(tmp.Path, "target")).FullName;
        await File.WriteAllTextAsync(file, "mine", ct);
        await File.WriteAllTextAsync(upload, "to send", ct);

        var (server, bridge) = await InProcessSessionServer.CreateAsync();
        await using var daemon = server;
        var opened = await bridge.SendRequestAsync("sm.connect",
            new { connectionKind = "psremote", connectionUri = config.Uri, sessionKey = "wsman-refusals" }, ct);
        Assert.False(opened.IsError, $"sm.connect: {opened.Error?.Message}");
        var sm = opened.Result!.Value.GetProperty("sessionManagerId").GetString()!;

        var manager = new TestSessionBridgeManager(bridge);
        var bridges = new BridgeManagerSet(manager, manager, manager);
        using var contexts = new SessionContextManager(bridges, null);
        contexts.RegisterBridgeSession(sm, config);
        var registry = new SessionTransportRegistry();
        registry.Register(sm, config);
        var resolver = new SessionManagerBridgeResolver(manager, new TransportResolver(bridges), registry);
        var tab = contexts.GetContext(sm);

        // The tab is a live WinRM session: its commands run in WinRM's own host process.
        Assert.Equal("wsmprovhost", await MultiSessionTestHelpers.RunAsync(tab, "$global:kept = 'still here'; (Get-Process -Id $PID).ProcessName"));

        var transport = new CreateSessionDispatchTests.RecordingTransport();
        var sender = new MessageSender(transport, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var routes = new Dictionary<string, Func<JsonElement, Task>>();
        void Route(string type, Func<JsonElement, Task> handler) => routes[type] = handler;
        new FileMessageHandler(sender, contexts).Register(Route);
        new FileTreeMessageHandler(sender, contexts, resolver).Register(Route);
        new GitMessageHandler(sender, contexts).Register(Route);
        new TransferMessageHandler(sender, contexts).Register(Route);
        new FileTransferHandler(sender, resolver, () => null, () => "unused").Register(Route);

        foreach (var (type, fields) in new (string, object)[]
                 {
                     ("file:read", new { path = file }),
                     ("file:write", new { path = file, content = "theirs" }),
                     ("filetree:list", new { path = tmp.Path, depth = 1 }),
                     ("files:write", new { path = file, content = "theirs", expectedVersion = "v1" }),
                     ("git:statusRefresh", new { cwd = tmp.Path }),
                     ("files:uploadBegin", new { name = "upload.txt", size = 7 }),
                     ("transfer:uploadTree", new { localPaths = new[] { upload }, targetDir = target }),
                 })
        {
            var before = transport.Snapshot().Length;
            await routes[type](Merge(fields, new { sessionManagerId = sm, correlationId = "c-" + type })).WaitAsync(ct);
            var replies = transport.Snapshot()[before..];
            _output.WriteLine($"window {type}: {string.Join(" | ", replies)}");
            Assert.Contains(replies, r => Strings(r).Contains(refusal));
            Assert.Contains(replies, r => Strings(r).Contains("c-" + type));
        }

        foreach (var (method, parameters) in new (string, object)[]
                 {
                     ("file.read", new { path = file, sessionManagerId = sm }),
                     ("file.write", new { path = file, content = "theirs", sessionManagerId = sm }),
                     ("filetree.list", new { path = tmp.Path, depth = 1, throughSessionManagerId = sm }),
                     ("git.status", new { cwd = tmp.Path, throughSessionManagerId = sm }),
                     ("paste.fileBegin", new { name = "upload.txt", size = 7, throughSessionManagerId = sm }),
                 })
        {
            var answer = await bridge.SendRequestAsync(method, parameters, ct);
            _output.WriteLine($"daemon {method}: {answer.Error?.Message ?? "served"}");
            Assert.Equal(refusal, answer.Error?.Message);
        }

        Assert.Equal("mine", await File.ReadAllTextAsync(file, ct));
        Assert.Equal("to send", await File.ReadAllTextAsync(upload, ct));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
        Assert.Equal(3, Directory.EnumerateFileSystemEntries(tmp.Path).Count());

        // Same tab, same session, still in WinRM's process.
        Assert.Equal("still here wsmprovhost", await MultiSessionTestHelpers.RunAsync(tab, "\"$global:kept $((Get-Process -Id $PID).ProcessName)\""));

        // The write that was refused is one this daemon makes when no remoting tab is named: the file was within its reach.
        var own = await bridge.SendRequestAsync("file.write", new { path = file, content = "ours" }, ct);
        Assert.False(own.IsError, own.Error?.Message);
        Assert.Equal("ours", await File.ReadAllTextAsync(file, ct));
    }

    private static JsonElement Merge(object fields, object ids)
    {
        var all = new Dictionary<string, JsonElement>();
        foreach (var part in new[] { fields, ids })
            foreach (var p in JsonSerializer.SerializeToElement(part).EnumerateObject()) all[p.Name] = p.Value;
        return JsonSerializer.SerializeToElement(all);
    }

    /// <summary>Every string in a message, unescaped: the refusal has an apostrophe, which the wire writes as an escape.</summary>
    private static List<string> Strings(string json)
    {
        var found = new List<string>();
        void Walk(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.String) found.Add(e.GetString()!);
            else if (e.ValueKind == JsonValueKind.Array) foreach (var i in e.EnumerateArray()) Walk(i);
            else if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) Walk(p.Value);
        }
        Walk(JsonDocument.Parse(json).RootElement);
        return found;
    }
}

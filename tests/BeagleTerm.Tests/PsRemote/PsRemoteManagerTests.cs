using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.PowerShell.Remoting;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.PsRemote;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.PsRemote;

/// <summary>
/// A psremote:// session manager behind the daemon's own handlers, on a host that is a runspace of this process: what is
/// remembered of the remote session, and what a window is told about it.
/// </summary>
[Collection("PsRunspaceSerial")]
[Trait("Category", "Integration")]
public sealed class PsRemoteManagerTests : IAsyncLifetime
{
    private const string Uri = "psremote://ops@srv01?transport=wsman";
    private const string Key = "pane-1";
    private static readonly string s_indexKey = SessionManagerRegistry.IndexKeyFor(Key, null);

    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly FakeRemoteHost _host = new();
    private readonly TestTempDir _temp = TestTempDir.Create("psremote");
    private string _dir => _temp.Path;
    private readonly SmRpcHandler _handler;

    public PsRemoteManagerTests() => _handler = NewServer();

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        foreach (var sm in _managers.Values) sm.Dispose();
        _temp.Dispose();
        return Task.CompletedTask;
    }

    private SmRpcHandler NewServer() =>
        new(new SessionManagerRegistry(_managers, new(), new()))
        {
            RemoteLedger = PsRemoteLedger.In(_dir),
            OpenRemote = (config, credential, name, id, ct) =>
                PsRemoteChannel.OpenAsync(config, credential, name, id, _host.Dialer, ct),
            RemoteDialer = _host.Dialer,
        };

    private Guid? Remembered => PsRemoteLedger.In(_dir).Lookup(s_indexKey);

    private sealed class Window
    {
        private readonly MemoryStream _output = new();
        public ServerClient Client { get; }

        public Window() => Client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(Stream.Synchronized(_output), new UTF8Encoding(false)) { AutoFlush = true });

        public JsonElement[] Lines
        {
            get
            {
                byte[] bytes;
                try { bytes = _output.ToArray(); }
                catch (ArgumentException) { return []; }
                var text = Encoding.UTF8.GetString(bytes);
                // Only whole lines: one may be half written.
                return [.. text[..(text.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries)
                    .Select(line => JsonDocument.Parse(line).RootElement.Clone())];
            }
        }

        public JsonElement[] States => [.. Lines.Where(l => l.TryGetProperty("method", out var m)
            && m.GetString() == "sm.connectionState").Select(l => l.GetProperty("params"))];
    }

    private static long s_nextId;

    private Task<JsonElement> CallAsync(Window window, string method, object payload) => CallAsync(_handler, window, method, payload);

    private static async Task<JsonElement> CallAsync(SmRpcHandler server, Window window, string method, object payload)
    {
        var id = Interlocked.Increment(ref s_nextId);
        await server.HandleAsync(method, window.Client,
            new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);
        var reply = window.Lines.Single(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt64() == id);
        Assert.True(reply.TryGetProperty("result", out var result), reply.GetRawText());
        return result;
    }

    private Task<JsonElement> ConnectAsync(Window window) => CallAsync(window, "sm.connect",
        new { connectionKind = "psremote", connectionUri = Uri, sessionKey = Key });

    private SessionManagerInstance Manager => Assert.Single(_managers).Value;

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        using var bound = TestTimeouts.HangToken();
        while (!condition())
        {
            Assert.False(bound.IsCancellationRequested, "never: " + what);
            await Task.Delay(20);
        }
    }

    /// <summary>
    /// The session that took a lost one's place is the one a restarted server has to pick up. The record kept the lost
    /// one's id, so the restart opened a third session and left the live one on the host with nobody holding it.
    /// </summary>
    [Fact]
    public async Task ASessionThatReplacedALostOne_IsTheOneRemembered()
    {
        await ConnectAsync(new Window());
        var first = Assert.Single(_host.Opened);
        Assert.Equal(first, Remembered);

        FakeRemoteHost.Drop(Manager.Remote!);
        await UntilAsync(() => _host.Opened.Length == 2 && Remembered != first, "the new session's id is written");

        Assert.Equal(first, Assert.Single(_host.AskedFor));
        Assert.Equal(_host.Opened[1], Remembered);
    }

    /// <summary>
    /// The link came back by finding the session again, with a command still running in it. Nobody took that command, so its
    /// output was never read. The stand-in's command is a local one, which cannot be connected to: that it was taken up
    /// shows as an execution of its own, which ends with an error.
    /// </summary>
    [Fact]
    public async Task ACommandStillRunningInASessionFoundAgain_IsTakenUp()
    {
        await ConnectAsync(new Window());
        using var running = System.Management.Automation.PowerShell.Create();
        _host.StillRuns = running;
        var sm = Manager;

        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => sm.Console.GetHistory().Any(e => e.Kind == HistoryEntryKind.Complete), "the command is taken up");

        Assert.Contains(sm.Console.GetHistory(), e => e is { Kind: HistoryEntryKind.Command, Data: string line } && line.Contains("(resumed)"));
        Assert.Null(sm.Remote!.TakeResumedCommand());
        Assert.Single(_host.Opened);
    }

    /// <summary>
    /// A command typed while the link was down waits for its turn. It got it before the one still running in the session
    /// found again was read, and met a busy session.
    /// </summary>
    [Fact]
    public async Task ACommandTypedDuringTheDrop_WaitsForTheOneStillRunning()
    {
        await ConnectAsync(new Window());
        using var running = System.Management.Automation.PowerShell.Create();
        _host.StillRuns = running;
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Answers = answer.Task;
        var sm = Manager;
        var dials = _host.Dials;
        FakeRemoteHost.Drop(sm.Remote!);
        // Recovery holds the session's turn from before it asks the host.
        await UntilAsync(() => _host.Dials > dials, "the host is asked");

        bool? readBefore = null;
        void Said() => readBefore ??= sm.Console.GetHistory().Any(e => e.Kind == HistoryEntryKind.Complete);
        var typed = sm.ExecuteAsync("'typed'", _ => Said(), _ => Said(), _ => Said());
        Assert.False(typed.IsCompleted);
        answer.SetResult();
        await typed.WaitAsync(TestTimeouts.Hang);

        Assert.True(readBefore);
    }

    /// <summary>
    /// A session runs one thing at a time. Asked for its folder and its PowerShell as soon as it was found, it answered when
    /// the command in it had ended, and the command's output came no sooner. By a drop, and by a restart of the server.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionFoundAgain_IsAskedNothing_BeforeItsCommandIsRead(bool serverRestarts)
    {
        await ConnectAsync(new Window());
        var before = Manager;
        var endpoint = before.Remote!.Endpoint;
        var folder = before.Cwd;
        using var running = System.Management.Automation.PowerShell.Create();
        _host.StillRuns = running;
        var tooEarly = 0;
        var asked = 0;
        _host.Asked = () =>
        {
            Interlocked.Increment(ref asked);
            if (_managers.Values.SingleOrDefault() is not { } sm || !IsRead(sm)) Interlocked.Increment(ref tooEarly);
        };

        if (serverRestarts)
        {
            _managers.Clear();
            before.Dispose();
            // The record a stop forgets is what a server that only went away leaves.
            PsRemoteLedger.In(_dir).Record(s_indexKey, Guid.NewGuid());
            await CallAsync(NewServer(), new Window(), "sm.connect",
                new { connectionKind = "psremote", connectionUri = Uri, sessionKey = Key });
        }
        else FakeRemoteHost.Drop(before.Remote);
        await UntilAsync(() => _managers.Values.SingleOrDefault() is { IsExecuting: false } sm && IsRead(sm), "the command is read");

        var after = Manager.Remote!;
        Assert.Equal(0, tooEarly);
        Assert.True(asked > 0, "the folder is read once the command has ended");
        Assert.Equal(endpoint, after.Endpoint);
        Assert.Equal(folder, Manager.Cwd);
        Assert.False(after.AskWhatWasPutOff());

        static bool IsRead(SessionManagerInstance sm) =>
            sm.Console.GetHistory().Any(e => e is { Kind: HistoryEntryKind.Command, Data: string line } && line.Contains("(resumed)"));
    }

    /// <summary>
    /// The question that was put off meets a session that cannot take it. That is no refusal: taken for one, an ordinary
    /// endpoint stood as one that runs listed commands only, and every script typed there was refused.
    /// </summary>
    [Fact]
    public async Task AQuestionThatGotNoAnswer_IsAskedAgain_AndSaysNothingOfTheEndpoint()
    {
        using var running = System.Management.Automation.PowerShell.Create();
        _host.StillRuns = running;
        using var channel = await OpenRunningAsync();
        Assert.Null(channel.Endpoint.PsVersion);

        using var free = new ManualResetEventSlim();
        using (var busy = System.Management.Automation.PowerShell.Create())
        {
            busy.Runspace = channel.Host.GetRunspace();
            busy.AddScript("param($free) $free.Wait()").AddArgument(free);
            var turn = busy.BeginInvoke();
            await UntilAsync(() => busy.Runspace.RunspaceAvailability == System.Management.Automation.Runspaces.RunspaceAvailability.Busy, "the session is busy");
            Assert.False(channel.AskWhatWasPutOff());
            Assert.False(channel.Endpoint.IsRestricted);
            Assert.Null(channel.Host.CommandsOnlyFor);
            free.Set();
            busy.EndInvoke(turn);
        }

        Assert.True(channel.AskWhatWasPutOff());
        Assert.Equal("FullLanguage", channel.Endpoint.LanguageMode);
        Assert.False(channel.AskWhatWasPutOff());
    }

    /// <summary>What the endpoint allows decides how a line is sent, so it is known before the first one is.</summary>
    [Fact]
    public async Task WhatWasPutOff_IsAskedBeforeATypedCommandRuns()
    {
        using var running = System.Management.Automation.PowerShell.Create();
        _host.StillRuns = running;
        var channel = await OpenRunningAsync();
        using var sm = new SessionManagerInstance(Guid.NewGuid().ToString("N"), "client-1", channel, Uri);
        Assert.Null(channel.Endpoint.PsVersion);

        var knownBy = new List<bool>();
        await sm.ExecuteAsync("'typed'", _ => knownBy.Add(channel.Endpoint.PsVersion is not null),
            _ => knownBy.Add(channel.Endpoint.PsVersion is not null), _ => { }).WaitAsync(TestTimeouts.Hang);

        Assert.NotEmpty(knownBy);
        Assert.DoesNotContain(false, knownBy);
        Assert.Equal(channel.Endpoint.PsVersion, sm.ShellConfig.ShellVersion);
    }

    /// <summary>A session found by its id, with the command of <see cref="FakeRemoteHost.StillRuns"/> in it.</summary>
    private Task<PsRemoteChannel> OpenRunningAsync() => PsRemoteChannel.OpenAsync(
        (BeagleTerm.Pty.Transport.PsRemoteTransportConfig)BeagleTerm.Pty.Transport.TransportConfig.Parse(Uri)!,
        null, "x", Guid.NewGuid(), _host.Dialer, CancellationToken.None);

    /// <summary>The user ended the session: nothing is left on the host to look for.</summary>
    [Fact]
    public async Task ASessionTheUserEnded_IsForgotten()
    {
        var window = new Window();
        await ConnectAsync(window);
        Assert.NotNull(Remembered);

        await CallAsync(window, "sm.stop", new { sessionKey = Key, allProcesses = true });

        Assert.Empty(_managers);
        Assert.Null(Remembered);
    }

    /// <summary>A server started again holds no manager for the tab yet, and the user can end the tab all the same.</summary>
    [Fact]
    public async Task ATabEndedBeforeItWasConnectedAgain_IsForgotten()
    {
        PsRemoteLedger.In(_dir).Record(s_indexKey, Guid.NewGuid());
        var restarted = NewServer();
        var window = new Window();

        await restarted.HandleAsync("sm.stop", window.Client, new JsonRpcRequest(1L, "sm.stop",
            JsonSerializer.SerializeToElement(new { sessionKey = Key, processIds = new[] { Key } })), CancellationToken.None)
            .WaitAsync(TestTimeouts.Hang);

        Assert.Null(Remembered);
    }

    /// <summary>
    /// The URI of a tab opened on one particular session names that session for good. Once it was lost and replaced, the
    /// record names the one that is there, and it goes first.
    /// </summary>
    [Fact]
    public async Task TheRememberedSession_GoesBeforeTheOneTheAddressNames()
    {
        var named = Guid.NewGuid();
        var remembered = Guid.NewGuid();
        var config = (BeagleTerm.Pty.Transport.PsRemoteTransportConfig)
            BeagleTerm.Pty.Transport.TransportConfig.Parse($"{Uri}&session={named:D}")!;

        using var channel = await PsRemoteChannel.OpenAsync(config, null, "x", remembered, _host.Dialer, CancellationToken.None);

        Assert.Equal(remembered, Assert.Single(_host.AskedFor));
        Assert.True(channel.ReplacedLostSession);
        // With nothing recorded the address decides, and a session it names that is not there is an error, never a new one.
        var missing = await Assert.ThrowsAsync<PsRemoteException>(() =>
            PsRemoteChannel.OpenAsync(config, null, "x", null, _host.Dialer, CancellationToken.None));
        Assert.Equal(PsRemoteFailure.SessionNotFound, missing.Reason);
    }

    /// <summary>A tab closed while its link was being brought back: the session that opened a moment later is closed too.</summary>
    [Fact]
    public async Task ASessionOpenedForAChannelAlreadyLetGoOf_IsClosed()
    {
        var config = (BeagleTerm.Pty.Transport.PsRemoteTransportConfig)BeagleTerm.Pty.Transport.TransportConfig.Parse(Uri)!;
        var channel = await PsRemoteChannel.OpenAsync(config, null, "x", null, _host.Dialer, CancellationToken.None);
        channel.Host.GetRunspace().Close();
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.Answers = answer.Task;
        var recovering = channel.RecoverAsync(mayReplaceHost: true, CancellationToken.None);

        channel.Dispose();
        answer.SetResult();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => recovering.WaitAsync(TestTimeouts.Hang));
        Assert.Equal(2, _host.Opened.Length);
        Assert.NotEqual(System.Management.Automation.Runspaces.RunspaceState.Opened,
            channel.Host.GetRunspace().RunspaceStateInfo.State);
    }

    /// <summary>
    /// The session was replaced while no window was there. The next one to connect is told, and only that one: every
    /// reload connects again, and the news is old by then.
    /// </summary>
    [Fact]
    public async Task ALossNobodyHeard_IsToldToTheNextWindow_Once()
    {
        var gone = new Window();
        await ConnectAsync(gone);
        var sm = Manager;
        Assert.True(sm.MarkDisconnectedIf(gone.Client.Id));

        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => sm.RemoteLoss is not null, "the loss is kept");
        Assert.Empty(gone.States);

        var next = new Window();
        // Adopting the shell says it too and leaves it for the tab, which connects next.
        var attached = await CallAsync(next, "sm.attach", new { sessionManagerId = sm.Id });
        Assert.Contains("NEW one was opened", attached.GetProperty("psRemote").GetProperty("lost").GetString());
        var told = (await ConnectAsync(next)).GetProperty("psRemote");
        Assert.Contains("NEW one was opened", told.GetProperty("lost").GetString());
        Assert.Equal(sm.Remote!.InstanceId.ToString("D"), told.GetProperty("instanceId").GetString());

        Assert.False((await ConnectAsync(next)).GetProperty("psRemote").TryGetProperty("lost", out _));
    }

    /// <summary>A window that is there hears it as it happens, and no reply repeats it.</summary>
    [Fact]
    public async Task ALossAWindowHeard_IsNotSaidAgain()
    {
        var window = new Window();
        await ConnectAsync(window);

        FakeRemoteHost.Drop(Manager.Remote!);
        await UntilAsync(() => window.States.Any(s => s.GetProperty("state").GetString() == "connected"), "the link is back");

        Assert.Contains("NEW one was opened", window.States.Last().GetProperty("loss").GetString());
        Assert.False((await ConnectAsync(window)).GetProperty("psRemote").TryGetProperty("lost", out _));
    }

    /// <summary>
    /// A connect of the tab, or the user's Reconnect, finds the link down and tries at once. The link's own waits are a
    /// second and more here, and the first tries failed; after an hour they would be minutes.
    /// </summary>
    [Theory]
    [InlineData("sm.connect")]
    [InlineData("sm.reconnect")]
    public async Task ALinkThatEndedDown_IsTriedAgainWhenSomebodyComesBack(string method)
    {
        var window = new Window();
        await ConnectAsync(window);
        var sm = Manager;
        // An answer that ends the tries by itself: nothing but the request below can bring the link back.
        _host.Failure = new PsRemoteException(PsRemoteFailure.EndpointUnavailable, "no such endpoint");
        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => window.States.LastOrDefault() is { ValueKind: JsonValueKind.Object } s
            && s.GetProperty("state").GetString() == "failed", "the link is given up");
        Assert.True(sm.Remote!.LinkDown);
        _host.Failure = null;

        if (method == "sm.connect") await ConnectAsync(window);
        else Assert.Equal("reconnecting", (await CallAsync(window, method, new { sessionManagerId = sm.Id })).GetProperty("state").GetString());

        await UntilAsync(() => window.States.Last().GetProperty("state").GetString() == "connected", "the link is back");
        Assert.False(sm.Remote!.LinkDown);
        Assert.Equal(sm.Id, window.States.Last().GetProperty("sessionId").GetString());
    }

    /// <summary>The user's Cancel reaches the link: the window is told, and nothing is tried until Reconnect.</summary>
    [Fact]
    public async Task ACancelledReconnect_IsNotTriedAgain_UntilTheUserAsks()
    {
        var window = new Window();
        await ConnectAsync(window);
        var sm = Manager;
        _host.Failure = new PsRemoteException(PsRemoteFailure.HostUnreachable, "no answer");
        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => window.States.Any(s => s.GetProperty("state").GetString() == "reconnecting"), "it is tried");

        var cancelled = await CallAsync(window, "sm.cancelReconnect", new { sessionManagerId = sm.Id });

        Assert.Equal("failed", cancelled.GetProperty("state").GetString());
        Assert.Contains("Stopped reconnecting to srv01", cancelled.GetProperty("error").GetString());
        await UntilAsync(() => window.States.Last().GetProperty("state").GetString() == "failed", "the window is told");
        Assert.True(sm.Remote!.LinkDown);

        // A stop of the session that its caller gave up on brings back only what the stop itself had ended.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sm.StopAsync(new CancellationToken(true)));
        Assert.Equal(RemoteLinkPhase.Stopped, sm.RemoteRecoveryPhase);

        _host.Failure = null;
        Assert.Equal("reconnecting", (await CallAsync(window, "sm.reconnect", new { sessionManagerId = sm.Id })).GetProperty("state").GetString());
        await UntilAsync(() => window.States.Last().GetProperty("state").GetString() == "connected", "the link is back");
    }

    /// <summary>
    /// Cancel while the host is answering, then a stop of the session that its caller gave up on: the session that opens
    /// after all is told to the window, and its next drop is tried again.
    /// </summary>
    [Fact]
    public async Task ACancelledTryThatAGivenUpStopLetGoOf_StillTellsItsLink()
    {
        var window = new Window();
        await ConnectAsync(window);
        var sm = Manager;
        var handsOver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.HandsOver = handsOver.Task;
        var opened = _host.Opened.Length;
        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => _host.Opened.Length > opened, "the host answers");
        await CallAsync(window, "sm.cancelReconnect", new { sessionManagerId = sm.Id });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sm.StopAsync(new CancellationToken(true)));
        Assert.Equal(RemoteLinkPhase.Stopped, sm.RemoteRecoveryPhase);

        handsOver.SetResult();

        await UntilAsync(() => window.States.Last().GetProperty("state").GetString() == "connected", "the window is told");
        Assert.False(sm.Remote!.LinkDown);
        _host.Failure = new PsRemoteException(PsRemoteFailure.HostUnreachable, "no answer");
        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => window.States.Last().GetProperty("state").GetString() == "reconnecting", "the next drop is tried");
    }

    /// <summary>The refused password is not sent again by a reload or a press, and the user is told what to do instead.</summary>
    [Fact]
    public async Task ARefusedCredential_IsNotSentAgain_AndTheUserIsToldWhatToDo()
    {
        var window = new Window();
        await ConnectAsync(window);
        _host.Failure = new PsRemoteException(PsRemoteFailure.AuthFailed, "WinRM on srv01 refused the credentials for ops.");
        FakeRemoteHost.Drop(Manager.Remote!);
        await UntilAsync(() => window.States.Any(s => s.GetProperty("state").GetString() == "failed"), "the refusal is said");
        var dials = _host.Dials;

        await ConnectAsync(window);
        var pressed = await CallAsync(window, "sm.reconnect", new { sessionManagerId = Manager.Id });

        Assert.Equal("failed", pressed.GetProperty("state").GetString());
        Assert.Contains("open the connection in a new tab", pressed.GetProperty("error").GetString());
        Assert.Equal(dials, _host.Dials);
    }

    // ---- the session after a live upgrade (tests/Statewalk/models/checked/remote-manager-upgrade.kdl) ----

    private const string PromptUri = Uri + "&credential=prompt";

    private Task<SessionManagerInstance?> HandOverAsync(string? uri) => _handler.RebuildForHandoverAsync(
        new HandedManager("handed-1", s_indexKey, nameof(ConnectionKind.PsRemote), uri, @"C:\work"), [], CancellationToken.None);

    private Task<JsonElement> ConnectErrorAsync(Window window, object payload) => ErrorOfAsync(window, "sm.connect", payload);

    private async Task<JsonElement> ErrorOfAsync(Window window, string method, object payload)
    {
        var id = Interlocked.Increment(ref s_nextId);
        await _handler.HandleAsync(method, window.Client,
            new JsonRpcRequest(id, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return window.Lines.Single(l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt64() == id)
            .GetProperty("error");
    }

    /// <summary>
    /// It was rebuilt as a session of this computer under the same key: a command typed for the other one ran here.
    /// </summary>
    [Fact]
    public async Task ASessionTakenOver_RunsNothing_UntilAWindowConnectsIt()
    {
        var sm = (await HandOverAsync(Uri))!;
        Assert.Equal(ConnectionKind.PsRemote, sm.ConnectionKind);
        Assert.Equal(@"C:\work", sm.Cwd);
        var ran = false;

        var refused = await Assert.ThrowsAsync<PsRemoteException>(() =>
            sm.ExecuteAsync("$global:here = 1; 'ran'", _ => ran = true, _ => ran = true, _ => ran = true));
        await Assert.ThrowsAsync<PsRemoteException>(() => sm.RunInternalAsync("1", _ => ran = true, _ => ran = true, TimeSpan.Zero));
        await Assert.ThrowsAsync<PsRemoteException>(() => sm.SpawnProcessAsync("pwsh", [], 80, 24, null));
        Assert.Contains("srv01", refused.Message);
        Assert.False(ran);
        // Below every guard: the stand-in's runspace is closed for good.
        Assert.ThrowsAny<Exception>(() => sm.Remote!.Host.GetRunspace().Open());

        sm.RetryRemoteIfDown();
        var pressed = await CallAsync(new Window(), "sm.reconnect", new { sessionManagerId = sm.Id });
        Assert.Equal("failed", pressed.GetProperty("state").GetString());
        Assert.Equal(0, _host.Dials);
    }

    [Fact]
    public async Task ASessionTakenOver_IsConnectedInPlace_AndLooksForItsOldSessionFirst()
    {
        var last = Guid.NewGuid();
        PsRemoteLedger.In(_dir).Record(s_indexKey, last);
        var sm = (await HandOverAsync(Uri))!;

        var reply = await ConnectAsync(new Window());

        Assert.Equal(sm.Id, reply.GetProperty("sessionManagerId").GetString());
        Assert.Same(sm, Manager);
        Assert.Null(sm.WaitingFor);
        Assert.Equal(last, Assert.Single(_host.AskedFor));
        // The fake host has lost it, so this is a new one, and the user is told.
        Assert.Contains("NEW", reply.GetProperty("psRemote").GetProperty("lost").GetString());
        Assert.Equal(Assert.Single(_host.Opened), Remembered);
        var said = new List<string>();
        await sm.ExecuteAsync("'over there'", o => said.Add(o.ToString()!), _ => said.Add("object"), e => said.Add(e));
        Assert.NotEmpty(said);

        // From here on it is like any other: a drop is brought back.
        FakeRemoteHost.Drop(sm.Remote!);
        await UntilAsync(() => _host.Opened.Length == 2, "the dropped link is brought back");
    }

    [Fact]
    public async Task ASessionTakenOver_AsksForThePassword_AsOftenAsItIsRefused()
    {
        var sm = (await HandOverAsync(PromptUri))!;
        var window = new Window();
        object With(string? password) => new { connectionKind = "psremote", connectionUri = PromptUri, sessionKey = Key,
            credential = password is null ? null : new { user = "ops", password } };

        Assert.Equal(JsonRpcProtocol.CredentialRequired, (await ConnectErrorAsync(window, With(null))).GetProperty("code").GetInt32());
        Assert.Equal(0, _host.Dials); // never as whoever runs the server

        _host.Failure = new PsRemoteException(PsRemoteFailure.AuthFailed, "WinRM on srv01 refused the credentials for ops.");
        Assert.Equal(JsonRpcProtocol.CredentialRequired, (await ConnectErrorAsync(window, With("wrong"))).GetProperty("code").GetInt32());
        Assert.NotNull(sm.WaitingFor);
        Assert.Equal(1, _host.Dials);

        _host.Failure = null;
        await CallAsync(window, "sm.connect", With("right"));
        Assert.Null(sm.WaitingFor);
        Assert.Same(sm, Manager);
    }

    /// <summary>The tab's connection was changed after the update: its password was sent to the address from before.</summary>
    [Theory]
    [InlineData("psremote", "psremote://ops@srv02?credential=prompt")]
    [InlineData("psremote", PromptUri + "&ssl=1")]
    [InlineData("local", "local://")]
    public async Task ASessionTakenOver_GetsNoPasswordTypedForAnotherAddress(string kind, string uri)
    {
        var sm = (await HandOverAsync(PromptUri))!;

        var error = await ConnectErrorAsync(new Window(), new { connectionKind = kind, connectionUri = uri, sessionKey = Key,
            credential = new { user = "ops", password = "for the other one" } });

        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.Contains("srv01", error.GetProperty("message").GetString());
        Assert.Equal(0, _host.Dials);
        Assert.NotNull(sm.WaitingFor);
        Assert.Same(sm, Manager);
    }

    /// <summary>The host doesn't answer, and the user closes the tab: that waited for the connect, minutes at worst.</summary>
    [Theory]
    [InlineData("sm.stop")]
    [InlineData("sm.disconnect")]
    public async Task ASessionTakenOver_CanBeClosed_WhileItsHostDoesNotAnswer(string method)
    {
        var sm = (await HandOverAsync(Uri))!;
        _host.Answers = new TaskCompletionSource().Task;
        var window = new Window();
        var connecting = ConnectErrorAsync(window, new { connectionKind = "psremote", connectionUri = Uri, sessionKey = Key });
        await UntilAsync(() => _host.Dials == 1, "the host is asked");

        await CallAsync(new Window(), method, new { sessionManagerId = sm.Id, allProcesses = true });

        await connecting; // answered too, with an error
        Assert.Empty(_host.Opened);
        Assert.Empty(_managers);
    }

    /// <summary>Another window may not close it, so it may not end the connect either.</summary>
    [Fact]
    public async Task AStopThatIsRefused_LeavesTheConnectAlone()
    {
        var sm = (await HandOverAsync(Uri))!;
        var answers = new TaskCompletionSource();
        _host.Answers = answers.Task;
        var window = new Window();
        await CallAsync(window, "sm.attach", new { sessionManagerId = sm.Id });
        var connecting = ConnectAsync(window);
        await UntilAsync(() => _host.Dials == 1, "the host is asked");

        var refused = ErrorOfAsync(new Window(), "sm.stop", new { sessionManagerId = sm.Id, allProcesses = true });
        answers.SetResult();

        Assert.Equal(sm.Id, (await connecting).GetProperty("sessionManagerId").GetString());
        await refused;
        Assert.Null(sm.WaitingFor);
        Assert.Same(sm, Manager);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("local://")]
    [InlineData("psremote://")]
    public async Task ASessionWhoseAddressCannotBeRead_IsNotRebuiltAsOneOfThisComputer(string? uri)
    {
        Assert.Null(await HandOverAsync(uri));
        Assert.Empty(_managers);
    }

    [Fact]
    public async Task ASessionTakenOver_CanBeEnded_AndIsForgotten()
    {
        PsRemoteLedger.In(_dir).Record(s_indexKey, Guid.NewGuid());
        await HandOverAsync(Uri);

        await CallAsync(new Window(), "sm.stop", new { sessionKey = Key, allProcesses = true });

        Assert.Empty(_managers);
        Assert.Null(Remembered);
        Assert.Equal(0, _host.Dials);
    }

    /// <summary>Ending the tab while the host is being asked does not wait for the host.</summary>
    [Fact]
    public async Task EndingATabWhoseHostDoesNotAnswer_EndsTheTry()
    {
        var window = new Window();
        await ConnectAsync(window);
        _host.Answers = new TaskCompletionSource().Task;
        var dials = _host.Dials;
        FakeRemoteHost.Drop(Manager.Remote!);
        await UntilAsync(() => _host.Dials > dials, "the host is asked");

        await CallAsync(window, "sm.stop", new { sessionKey = Key, allProcesses = true });

        Assert.Empty(_managers);
        Assert.Single(_host.Opened);
        Assert.Null(Remembered);
    }
}

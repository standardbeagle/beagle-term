using System.Text.Json.Nodes;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// "Let paired phones open pages from this computer", with a tailscale and a web host that fail where a test says so. After every change
/// either of them makes, the rule of tests/Statewalk/models/checked/phone-pages-switch.kdl is looked at: the port is shared by us only
/// while the web host has it.
/// </summary>
public sealed class PhonePagesSwitchTests : IDisposable
{
    private const string Dns = "box.example.ts.net";
    private const int Port = PhonePagesSwitch.DefaultPort;

    private readonly TestTempDir _dir = TestTempDir.Create("phonepages");
    private readonly List<string> _changes = [];
    private readonly PhonePagesSwitch _switch;
    private string Choice => Path.Combine(_dir.Path, PhonePagesChoice.FileName);

    // What the machine is like.
    private JsonObject? _serve;
    private WebHostInfo? _host = new(1, 5290, "http://127.0.0.1:5290/");
    private bool _serveFails, _offFails, _statusFails, _notConnected, _portIsTaken, _ruleAtRest = true;
    private int _failedStarts;
    private string _complaint = "";
    private Action? _onRestart;
    private string _name = Dns;

    public PhonePagesSwitchTests()
    {
        _switch = new PhonePagesSwitch(new TailscaleCli(RunAsync, "tailscale"), () => _host, RestartAsync, Choice);
    }

    public void Dispose() => _dir.Dispose();

    private static JsonObject Share(string proxy, string name = Dns, int https = TailscaleCli.PagesPort) => new()
    {
        ["TCP"] = new JsonObject { [$"{https}"] = new JsonObject { ["HTTPS"] = true } },
        ["Web"] = new JsonObject { [$"{name}:{https}"] = new JsonObject { ["Handlers"] = new JsonObject { ["/"] = new JsonObject { ["Proxy"] = proxy } } } },
    };

    private bool SharedByUs => TailscaleCli.ParseShare(_serve?.ToJsonString() ?? "null", TailscaleCli.PagesPort, Port) == TailscaleShare.Ours;

    private void Changed(string what)
    {
        _changes.Add(what);
        if (_ruleAtRest) Assert.False(SharedByUs && _host?.PagesPort is null, $"shared without the pages after: {string.Join(", ", _changes)}");
    }

    private Task<(int, string)?> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        (int, string)? answer = (0, "");
        switch (string.Join(' ', args))
        {
            case "serve status --json":
                answer = _statusFails ? (1, "") : (0, _notConnected ? "null" : _serve?.ToJsonString() ?? "null");
                break;
            case "status --json":
                answer = (0, _notConnected ? """{"BackendState":"Starting"}""" : $$$"""{"BackendState":"Running","Self":{"DNSName":"{{{_name}}}."}}""");
                break;
            case "serve --bg --https=8444 http://127.0.0.1:5291":
                Assert.True(PhonePagesChoice.Read(Choice)?.Shared, "shared before it is on record");
                if (!_serveFails) _serve = Share($"http://127.0.0.1:{Port}");
                Changed("share");
                if (_serveFails) answer = (1, _complaint);
                break;
            case "serve --https=8444 off":
                if (!_offFails) _serve = null;
                Changed("take back");
                break;
            case var other:
                Assert.Fail($"tailscale {other}");
                break;
        }
        return Task.FromResult(answer);
    }

    private Task<(WebHostInfo?, string?)> RestartAsync(CancellationToken ct)
    {
        _onRestart?.Invoke();
        if (_failedStarts > 0)
        {
            _failedStarts--;
            _host = null;
            Changed("failed start");
            return Task.FromResult<(WebHostInfo?, string?)>((null, "It did not start."));
        }
        var choice = _portIsTaken || PhonePagesChoice.Read(Choice) is { Closed: true } ? null : PhonePagesChoice.Read(Choice);
        _host = new WebHostInfo(2, 5290, "http://127.0.0.1:5290/", choice?.Host, choice?.Port);
        Changed(choice is null ? "start" : "start with pages");
        return Task.FromResult<(WebHostInfo?, string?)>((_host, null));
    }

    private async Task<string> StateAsync() => (await _switch.StateAsync(Dns, default)).Name;

    [Fact]
    public async Task OnAndOffAgain()
    {
        Assert.Equal("off", await StateAsync());
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal("on", await StateAsync());
        Assert.Equal(new PhonePagesChoice($"{Dns}:8444", Port, Shared: true), PhonePagesChoice.Read(Choice));
        Assert.Equal(["start with pages", "share"], _changes);

        Assert.Null(await _switch.TurnOnAsync(Dns, default));   // already on: nothing to do
        Assert.Equal(2, _changes.Count);

        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal("off", await StateAsync());
        Assert.False(File.Exists(Choice));
        Assert.Equal(["start with pages", "share", "take back", "start"], _changes);
    }

    [Fact]
    public async Task PortsThatSomethingElseUsesAreLeftAlone()
    {
        _serve = Share("http://127.0.0.1:3000");
        foreach (var port in TailscaleCli.MorePagesPorts)
            foreach (var part in Share("http://127.0.0.1:3000", https: port))
                foreach (var entry in part.Value!.AsObject()) _serve[part.Key]!.AsObject()[entry.Key] = entry.Value!.DeepClone();
        var before = _serve.ToJsonString();
        Assert.Contains("all used for something else", await _switch.TurnOnAsync(Dns, default));
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal(before, _serve!.ToJsonString());
        Assert.Empty(_changes);
        Assert.Equal("taken", await StateAsync());
    }

    [Fact]
    public async Task NothingChangesWhenTailscaleDoesNotSayWhatItShares()
    {
        _statusFails = true;
        Assert.NotNull(await _switch.TurnOnAsync(Dns, default));
        Assert.NotNull(await _switch.TurnOffAsync(default));
        Assert.Empty(_changes);
        Assert.Equal("unknown", await StateAsync());
    }

    [Fact]
    public async Task ALoopbackPortThatIsTakenIsNeverShared()
    {
        _portIsTaken = true;
        Assert.Contains("could not use port", await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["start"], _changes);
        Assert.False(File.Exists(Choice));
        Assert.Equal("off", await StateAsync());
    }

    [Fact]
    public async Task AWebHostThatDoesNotStartWithPagesComesBackWithoutThem()
    {
        _failedStarts = 1;
        Assert.Contains("did not start", await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["failed start", "start"], _changes);
        Assert.NotNull(_host);
        Assert.False(File.Exists(Choice));
    }

    [Fact]
    public async Task AUserWhoMayNotShare_IsToldSo()
    {
        (_serveFails, _complaint) = (true, "sending serve config: Access denied: serve config denied");
        Assert.StartsWith(TailscaleCli.NotAllowed, await _switch.TurnOnAsync(Dns, default));
        Assert.Equal("off", await StateAsync());
    }

    [Fact]
    public async Task WhenSharingFailsThePagesEndAgain()
    {
        _serveFails = true;
        Assert.Contains("did not succeed", await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["start with pages", "share", "start"], _changes);
        Assert.False(File.Exists(Choice));
        Assert.Equal("off", await StateAsync());
    }

    [Fact]
    public async Task WhenTheShareCannotBeTakenBackThePagesStay()
    {
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        _offFails = true;
        Assert.Contains("still shares", await _switch.TurnOffAsync(default));
        Assert.Equal("on", await StateAsync());
        Assert.True(File.Exists(Choice));
    }

    [Fact]
    public async Task AShareWithoutThePagesIsSaidAndCanBeMendedOrEnded()
    {
        // The web host was started some other way while the share stayed: the one case the rule cannot cover.
        _ruleAtRest = false;
        _serve = Share($"http://127.0.0.1:{Port}");
        Assert.Equal("broken", await StateAsync());
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal("on", await StateAsync());

        _host = new WebHostInfo(3, 5290, "http://127.0.0.1:5290/");
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal("off", await StateAsync());

        // Another program has the port now: the share from before goes too.
        _serve = Share($"http://127.0.0.1:{Port}");
        _portIsTaken = true;
        Assert.NotNull(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal("off", await StateAsync());
    }

    private Task TakeBackAsync(TimeProvider? time = null, CancellationToken ct = default) =>
        PhonePagesSwitch.TakeBackAsync(new TailscaleCli(RunAsync, "tailscale"), Choice, time ?? TimeProvider.System, ct);

    /// <summary>Turned on, and then the web host started again while another program had the port.</summary>
    private async Task SharedAndThePortTakenAsync()
    {
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        (_ruleAtRest, _portIsTaken) = (false, true);
        await RestartAsync(default);
        _changes.Clear();
        Assert.True(PhonePagesChoice.Read(Choice)!.IsSharedWithout(_host!.PagesPort));
    }

    [Fact]
    public async Task AnotherProgramHasThePort_OurOwnShareGoes_AndComesBackOnlyWithTheUsersClick()
    {
        await SharedAndThePortTakenAsync();
        await TakeBackAsync();
        Assert.Equal(["take back"], _changes);
        Assert.False(SharedByUs);
        Assert.Equal("closed", await StateAsync());

        // The port is free again, and the web host starts: nothing is served or shared by that.
        _portIsTaken = false;
        await RestartAsync(default);
        await TakeBackAsync();
        Assert.Equal((false, null), (SharedByUs, _host!.PagesPort));
        var plain = new WebHostOptions(5290, [$"{Dns}:8443"], "wwwroot");
        Assert.Same(plain, WebHost.WithChosenPages(plain, PhonePagesChoice.Read(Choice)));

        _ruleAtRest = true;
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal("on", await StateAsync());
    }

    [Theory]
    [InlineData("http://127.0.0.1:3000", true)]    // something else is there now
    [InlineData("http://127.0.0.1:5291", false)]   // the same, but not on record: made by hand
    public async Task AShareThatIsNotKnownToBeOurs_Stays(string proxy, bool recorded)
    {
        new PhonePagesChoice($"{Dns}:8444", Port, Shared: recorded).Write(Choice);
        _serve = Share(proxy);
        var before = _serve.ToJsonString();
        await TakeBackAsync();
        Assert.Equal(before, _serve!.ToJsonString());
        Assert.Empty(_changes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileTailscaleDoesNotSay_OrDoesNotDoIt_ItIsAskedAgain(bool silent)
    {
        await SharedAndThePortTakenAsync();
        (_statusFails, _offFails) = (silent, !silent);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var done = TakeBackAsync(time);
        Assert.False(done.IsCompleted);
        Assert.True(SharedByUs);
        Assert.True(PhonePagesChoice.Read(Choice)!.Shared);
        (_statusFails, _offFails) = (false, false);
        time.Advance(PhonePagesSwitch.LookAgain);
        await done.WaitAsync(TestTimeouts.HangToken().Token);
        Assert.Equal("closed", await StateAsync());
    }

    /// <summary>Such a tailscale says that it shares nothing, and has the share again later.</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(false, "http://127.0.0.1:3000")]
    [InlineData(false, "http://127.0.0.1:5291")]   // made there by hand: not ours to end
    public async Task ATailscaleThatIsNotConnected_OrIsSomebodyElses_DoesNotCountAsNotShared(bool notConnected, string? theirs)
    {
        await SharedAndThePortTakenAsync();
        var serve = _serve;
        if (notConnected) _notConnected = true;
        else (_serve, _name) = (theirs is null ? null : Share(theirs, "box.other.ts.net"), "box.other.ts.net");
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var done = TakeBackAsync(time);
        Assert.NotNull(await _switch.TurnOffAsync(default));
        Assert.True(PhonePagesChoice.Read(Choice)!.Shared);
        Assert.False(done.IsCompleted);
        Assert.Empty(_changes);

        (_notConnected, _serve, _name) = (false, serve, Dns);
        time.Advance(PhonePagesSwitch.LookAgain);
        await done.WaitAsync(TestTimeouts.HangToken().Token);
        Assert.False(SharedByUs);
        Assert.Equal("closed", await StateAsync());
    }

    [Fact]
    public async Task TurningOn_WithoutThePort_KeepsTheRecordOfAShareThatStays()
    {
        await SharedAndThePortTakenAsync();
        _offFails = true;
        Assert.Contains("still shared", await _switch.TurnOnAsync(Dns, default));
        Assert.True(SharedByUs);
        Assert.True(PhonePagesChoice.Read(Choice)!.Shared);
        _offFails = false;
        await TakeBackAsync();
        Assert.False(SharedByUs);
    }

    [Fact]
    public async Task TurningOn_WhileTailscaleGoesAway_KeepsTheRecord()
    {
        await SharedAndThePortTakenAsync();
        _portIsTaken = false;
        _onRestart = () => _notConnected = true;
        Assert.Contains("did not say", await _switch.TurnOnAsync(Dns, default));
        Assert.True(PhonePagesChoice.Read(Choice)!.Shared);
        Assert.Equal(Port, _host!.PagesPort);
    }

    [Fact]
    public async Task TurningOn_UnderAnotherName_KeepsTheRecordOfTheFirstWhenItFails()
    {
        await SharedAndThePortTakenAsync();
        var made = PhonePagesChoice.Read(Choice);
        (_serve, _name) = (null, "box.other.ts.net");
        Assert.NotNull(await _switch.TurnOnAsync(_name, default));
        Assert.Equal(made, PhonePagesChoice.Read(Choice));
    }

    [Fact]
    public async Task TurningOn_UnderAnotherName_KeepsTheFirstRecord_WhenTailscaleGoesAway()
    {
        await SharedAndThePortTakenAsync();
        var made = PhonePagesChoice.Read(Choice);
        (_serve, _name, _portIsTaken) = (null, "box.other.ts.net", false);
        _onRestart = () => _notConnected = true;
        Assert.Contains("did not say", await _switch.TurnOnAsync(_name, default));
        Assert.Equal(made, PhonePagesChoice.Read(Choice));
    }

    [Fact]
    public async Task TurningOn_WithoutThePort_PutsAShareMadeByHandOnRecord_WhenItStays()
    {
        (_ruleAtRest, _portIsTaken, _offFails) = (false, true, true);
        _serve = Share($"http://127.0.0.1:{Port}");
        Assert.Contains("still shared", await _switch.TurnOnAsync(Dns, default));
        Assert.True(PhonePagesChoice.Read(Choice)!.Shared);
        _offFails = false;
        await TakeBackAsync();
        Assert.False(SharedByUs);
    }

    [Fact]
    public async Task AShareMadeByHand_IsOursAfterTheClick()
    {
        _ruleAtRest = false;
        _serve = Share($"http://127.0.0.1:{Port}");
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.True(PhonePagesChoice.Read(Choice)!.Shared);
    }

    [Fact]
    public async Task TakingItBack_EndsWithTheWebHost()
    {
        await SharedAndThePortTakenAsync();
        _statusFails = true;
        using var stop = new CancellationTokenSource();
        var done = TakeBackAsync(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(), stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => done);
        Assert.Empty(_changes);
    }

    [Fact]
    public void OnlyAShareOnRecord_WithoutItsPages_IsLookedAt()
    {
        var shared = new PhonePagesChoice($"{Dns}:8444", Port, Shared: true);
        Assert.True(shared.IsSharedWithout(null));
        Assert.True(shared.IsSharedWithout(Port + 1));
        Assert.False(shared.IsSharedWithout(Port));
        Assert.False((shared with { Shared = false }).IsSharedWithout(null));
    }

    [Theory]
    [InlineData("null", "Free")]
    [InlineData("{}", "Free")]
    [InlineData("""{"TCP":{"8443":{"HTTPS":true}},"Web":{"b.ts.net:8443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:5291"}}}}}""", "Free")]
    [InlineData("""{"TCP":{"8444":{"HTTPS":true}},"Web":{"b.ts.net:8444":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:5291"}}}}}""", "Ours")]
    [InlineData("""{"TCP":{"8444":{"HTTPS":true}},"Web":{"b.ts.net:8444":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:52910"}}}}}""", "Taken")]
    [InlineData("""{"TCP":{"8444":{"HTTPS":true}},"Web":{"b.ts.net:8444":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:5291"},"/x":{"Text":"hi"}}}}}""", "Taken")]
    [InlineData("""{"TCP":{"8444":{"HTTPS":true}},"Web":{"b.ts.net:8444":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:5291"}}}},"AllowFunnel":{"b.ts.net:8444":true}}""", "Taken")]
    [InlineData("""{"TCP":{"8444":{"TCPForward":"127.0.0.1:5291"}}}""", "Taken")]
    [InlineData("""{"Foreground":{"a":{"TCP":{"8444":{"HTTPS":true}},"Web":{"b.ts.net:8444":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:5291"}}}}}}}""", "Taken")]
    [InlineData("[]", "Unknown")]
    [InlineData("no json", "Unknown")]
    public void WhatTailscaleSaysAboutThePort(string status, string share) =>
        Assert.Equal(share, TailscaleCli.ParseShare(status, 8444, 5291).ToString());

    [Theory]
    [InlineData("b.ts.net:8444", "Ours")]
    [InlineData("B.ts.net:8444", "Ours")]
    [InlineData("old.ts.net:8444", "Taken")]
    [InlineData("new.ts.net:8444", "Free")]
    [InlineData(null, "Taken")]
    public void EachNameHasAShareOfItsOwn(string? host, string share) => Assert.Equal(share, TailscaleCli.ParseShare("{\"TCP\":{\"8444\":{\"HTTPS\":true}},\"Web\":{"
        + "\"b.ts.net:8444\":{\"Handlers\":{\"/\":{\"Proxy\":\"http://127.0.0.1:5291\"}}},"
        + "\"old.ts.net:8444\":{\"Handlers\":{\"/\":{\"Proxy\":\"http://127.0.0.1:3000\"}}}}}", 8444, 5291, host).ToString());

    [Fact]
    public void TheWebHostServesTheChosenPages_UnlessTheCommandLineSaysOtherwise()
    {
        var plain = new WebHostOptions(5290, [$"{Dns}:8443"], "wwwroot");
        var chosen = WebHost.WithChosenPages(plain, new PhonePagesChoice($"{Dns}:8444", 5299));
        Assert.Equal(($"{Dns}:8444", 5299), (chosen.PagesHost, chosen.PagesPort));
        Assert.Same(plain, WebHost.WithChosenPages(plain, null));
        // The app's own address would make a dev server's page the app.
        Assert.Same(plain, WebHost.WithChosenPages(plain, new PhonePagesChoice($"{Dns}:8443", 5299)));
        var said = plain with { PagesHost = "other.example:9000" };
        Assert.Same(said, WebHost.WithChosenPages(said, new PhonePagesChoice($"{Dns}:8444", 5299)));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"host":"box:8444"}""")]
    [InlineData("""{"host":"box:8444","port":0}""")]
    [InlineData("""{"host":"","port":5291}""")]
    public void AChoiceThatCannotBeReadIsNone(string text)
    {
        File.WriteAllText(Choice, text);
        Assert.Null(PhonePagesChoice.Read(Choice));
    }

    [Fact]
    public void TheWebHostPublishesWhereItServesPages()
    {
        var info = Path.Combine(_dir.Path, "web.json");
        using var held = WebHostLock.TryAcquire(Path.Combine(_dir.Path, "web.lock"))!;
        var control = new WebHostControl(info, Path.Combine(_dir.Path, "web.sock"));
        held.PublishInfo(info, 5290, ["--port", "5290"], ($"{Dns}:8444", Port));
        Assert.Equal(($"{Dns}:8444", (int?)Port), (control.Running()!.PagesHost, control.Running()!.PagesPort));
        Assert.False(control.Running()!.SeveralPages);
        held.PublishInfo(info, 5290, ["--port", "5290"], ($"{Dns}:8444", Port), severalPages: true);
        Assert.True(control.Running()!.SeveralPages);
        held.PublishInfo(info, 5290, ["--port", "5290"]);
        Assert.Null(control.Running()!.PagesPort);
    }
}

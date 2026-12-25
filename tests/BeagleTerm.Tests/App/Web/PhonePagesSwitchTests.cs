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
    private bool _serveFails, _offFails, _statusFails, _portIsTaken, _ruleAtRest = true;
    private int _failedStarts;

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
                answer = _statusFails ? (1, "") : (0, _serve?.ToJsonString() ?? "null");
                break;
            case "serve --bg --https=8444 http://127.0.0.1:5291":
                if (!_serveFails) _serve = Share($"http://127.0.0.1:{Port}");
                Changed("share");
                if (_serveFails) answer = (1, "");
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
        if (_failedStarts > 0)
        {
            _failedStarts--;
            _host = null;
            Changed("failed start");
            return Task.FromResult<(WebHostInfo?, string?)>((null, "It did not start."));
        }
        var choice = _portIsTaken ? null : PhonePagesChoice.Read(Choice);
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
        Assert.Equal(new PhonePagesChoice($"{Dns}:8444", Port), PhonePagesChoice.Read(Choice));
        Assert.Equal(["start with pages", "share"], _changes);

        Assert.Null(await _switch.TurnOnAsync(Dns, default));   // already on: nothing to do
        Assert.Equal(2, _changes.Count);

        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal("off", await StateAsync());
        Assert.False(File.Exists(Choice));
        Assert.Equal(["start with pages", "share", "take back", "start"], _changes);
    }

    [Fact]
    public async Task APortThatSomethingElseUsesIsLeftAlone()
    {
        _serve = Share("http://127.0.0.1:3000");
        var before = _serve.ToJsonString();
        Assert.Contains("already used", await _switch.TurnOnAsync(Dns, default));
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
        held.PublishInfo(info, 5290, ["--port", "5290"]);
        Assert.Null(control.Running()!.PagesPort);
    }
}

using System.Text.Json.Nodes;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// The four addresses of localhost pages, with a tailscale and a web host that fail where a test says so. After every change either of
/// them makes: none of the addresses leads to the pages' port while the web host does not have it, and each share of ours is on record.
/// The first address alone is <see cref="PhonePagesSwitchTests"/>.
/// </summary>
public sealed class PhonePagesAddressesTests : IDisposable
{
    private const string Dns = "box.example.ts.net", Pages = "http://127.0.0.1:5291", Another = "http://127.0.0.1:3000";
    private const int Port = PhonePagesSwitch.DefaultPort;

    private readonly TestTempDir _dir = TestTempDir.Create("phoneaddresses");
    private readonly List<string> _changes = [];
    private readonly SortedDictionary<int, string> _shared = [];
    private readonly HashSet<int> _serveFails = [], _offFails = [];
    private readonly List<System.Net.IPEndPoint> _listeners = [];
    private readonly PhonePagesSwitch _switch;
    private WebHostInfo? _host = new(1, 5290, "http://127.0.0.1:5290/");
    private string _name = Dns;
    private string? _earlier;
    private Action<string>? _after;
    private bool _notConnected, _portIsTaken, _knowsOne, _ruleAtRest = true, _onRecordAtRest = true;

    private string Choice => Path.Combine(_dir.Path, PhonePagesChoice.FileName);
    private (int, string)[] Shares => [.. _shared.Select(s => (s.Key, s.Value))];
    private bool OnRecord(int httpsPort) =>
        PhonePagesChoice.Read(httpsPort == TailscaleCli.PagesPort ? Choice : PhonePagesChoice.PathFor(Choice, httpsPort)) is { Shared: true };

    public PhonePagesAddressesTests() =>
        _switch = new PhonePagesSwitch(new TailscaleCli(RunAsync, "tailscale", () => _listeners), () => _host, RestartAsync, Choice);

    public void Dispose() => _dir.Dispose();

    private void Changed(string what)
    {
        _changes.Add(what);
        var ours = _shared.Where(s => s.Value == Pages).Select(s => s.Key).ToArray();
        if (_onRecordAtRest) Assert.All(ours, p => Assert.True(OnRecord(p), $"{p} is not on record after: {string.Join(", ", _changes)}"));
        if (_ruleAtRest) Assert.False(ours.Length > 0 && _host?.PagesPort is null, $"shared without the pages after: {string.Join(", ", _changes)}");
    }

    private Task<(int, string)?> RunAsync(string file, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        (int, string)? answer = (0, "");
        if (args is ["serve", "status", "--json"]) answer = (0, _notConnected ? "null" : Status());
        else if (args is ["status", "--json"])
            answer = (0, _notConnected ? """{"BackendState":"Starting"}""" : $$$"""{"BackendState":"Running","Self":{"DNSName":"{{{_name}}}."}}""");
        else if (args is ["serve", "--bg", var share, Pages] && PortOf(share) is { } on)
        {
            Assert.Equal(Pages, _shared.GetValueOrDefault(on, Pages));   // never replaces another one
            if (_serveFails.Contains(on)) answer = (1, "");
            else _shared[on] = Pages;
            Changed($"share {on}");
            _after?.Invoke($"share {on}");
        }
        else if (args is ["serve", var end, "off"] && PortOf(end) is { } off)
        {
            Assert.Equal(Pages, _shared[off]);
            if (!_offFails.Contains(off)) _shared.Remove(off);
            Changed($"end {off}");
        }
        else Assert.Fail($"tailscale {string.Join(' ', args)}");
        return Task.FromResult(answer);
    }

    private static int? PortOf(string arg) => arg.StartsWith("--https=844", StringComparison.Ordinal) ? int.Parse(arg["--https=".Length..]) : null;

    private string Status()
    {
        var (tcp, web) = (new JsonObject(), new JsonObject());
        foreach (var (port, to) in _shared)
        {
            tcp[$"{port}"] = new JsonObject { ["HTTPS"] = true };
            web[$"{_name}:{port}"] = new JsonObject { ["Handlers"] = new JsonObject { ["/"] = new JsonObject { ["Proxy"] = to } } };
        }
        if (_earlier is not null)
            foreach (var port in new[] { 8444, 8445, 8446, 8447 })
            {
                tcp[$"{port}"] = new JsonObject { ["HTTPS"] = true };
                web[$"{_earlier}:{port}"] = new JsonObject { ["Handlers"] = new JsonObject { ["/"] = new JsonObject { ["Proxy"] = Pages } } };
            }
        return new JsonObject { ["TCP"] = tcp, ["Web"] = web }.ToJsonString();
    }

    private Task<(WebHostInfo?, string?)> RestartAsync(CancellationToken ct)
    {
        var choice = _portIsTaken || PhonePagesChoice.Read(Choice) is { Closed: true } ? null : PhonePagesChoice.Read(Choice);
        _host = new WebHostInfo(2, 5290, "http://127.0.0.1:5290/", choice?.Host, choice?.Port, SeveralPages: choice is not null && !_knowsOne);
        Changed(choice is null ? "start" : "start with pages");
        return Task.FromResult<(WebHostInfo?, string?)>((_host, null));
    }

    private async Task StateIsAsync(string name, int[] open, int[] more)
    {
        var state = await _switch.StateAsync(Dns, default);
        Assert.Equal(name, state.Name);
        Assert.Equal(open, state.Open);
        Assert.Equal(more, state.More);
    }

    private Task TakeBackAsync() =>
        PhonePagesSwitch.TakeBackAsync(new TailscaleCli(RunAsync, "tailscale"), Choice, TimeProvider.System, default, _host?.PagesPort);

    private async Task AllOnAsync()
    {
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        await StateIsAsync("on", [8444, 8445, 8446, 8447], []);
        _changes.Clear();
    }

    /// <summary>What the version that knows one address leaves when the user turns the pages off there.</summary>
    private async Task TurnedOffByTheEarlierVersionAsync()
    {
        _ruleAtRest = false;
        _shared.Remove(TailscaleCli.PagesPort);
        File.Delete(Choice);
        _knowsOne = true;
        await RestartAsync(default);
        _changes.Clear();
    }

    [Fact]
    public async Task OnAndOff_ThePagesAreThereBeforeTheFirstShare_AndUntilTheLastIsGone()
    {
        await StateIsAsync("off", [], [8444, 8445, 8446, 8447]);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["start with pages", "share 8444", "share 8445", "share 8446", "share 8447"], _changes);
        await AllOnAsync();   // already on: nothing to do

        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal(["end 8445", "end 8446", "end 8447", "end 8444", "start"], _changes);
        await StateIsAsync("off", [], [8444, 8445, 8446, 8447]);
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task AnAddressThatSomethingElseUses_IsLeftOutAndLeftAlone()
    {
        _shared[8446] = Another;
        await StateIsAsync("off", [], [8444, 8445, 8447]);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        await StateIsAsync("on", [8444, 8445, 8447], []);
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal((8446, Another), Assert.Single(Shares));
    }

    [Fact]
    public async Task TheFirstAddressIsUsedBySomethingElse_ThePagesAreAtTheOthers_AndItIsLeftAlone()
    {
        _shared[8444] = Another;
        await StateIsAsync("off", [], [8445, 8446, 8447]);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["start with pages", "share 8445", "share 8446", "share 8447"], _changes);
        await StateIsAsync("on", [8445, 8446, 8447], []);
        var options = WebHost.WithChosenPages(new WebHostOptions(5290, [$"{Dns}:8443"], "wwwroot"), PhonePagesChoice.Read(Choice), Choice);
        Assert.False(options.PagesHostIsShared!($"{Dns}:8444"));
        Assert.True(options.PagesHostIsShared($"{Dns}:8445"));

        // Free later: one press adds it, without another start.
        _shared.Remove(8444);
        _changes.Clear();
        await StateIsAsync("on", [8445, 8446, 8447], [8444]);
        _serveFails.Add(8444);
        Assert.Contains("The pages are on, but", await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["share 8444"], _changes);
        await StateIsAsync("on", [8445, 8446, 8447], [8444]);
        Assert.False(options.PagesHostIsShared($"{Dns}:8444"));
        _serveFails.Clear();
        _changes.Clear();
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["share 8444"], _changes);
        Assert.True(options.PagesHostIsShared($"{Dns}:8444"));
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Empty(_shared);
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task WithoutTheFirstAddress_TurnOffEndsOursAndNoOther()
    {
        _shared[8444] = Another;
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal((8444, Another), Assert.Single(Shares));
        Assert.Null(_host!.PagesPort);
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task WhenEveryAddressIsUsed_ItIsRefusedAndNothingChanges()
    {
        for (var port = 8444; port <= 8447; port++) _shared[port] = Another;
        var before = Shares;
        await StateIsAsync("taken", [], []);
        Assert.Contains("all used for something else", await _switch.TurnOnAsync(Dns, default));
        Assert.Empty(_changes);
        Assert.Equal(before, Shares);
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Theory]
    [InlineData(8444)]
    [InlineData(8446)]
    public async Task AnAddressAProgramListensOnWithoutTailscale_IsLeftOut(int port)
    {
        _listeners.Add(new(System.Net.IPAddress.Parse("100.64.0.2"), port));
        int[] rest = [.. new[] { 8444, 8445, 8446, 8447 }.Where(p => p != port)];
        await StateIsAsync("off", [], rest);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        await StateIsAsync("on", rest, []);
        Assert.False(_shared.ContainsKey(port));
    }

    [Fact]
    public async Task WithoutTheFirstAddress_WhenTheOthersFail_ThePagesEndAgain()
    {
        _shared[8444] = Another;
        _serveFails.Add(8445);
        Assert.Contains("did not succeed", await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["start with pages", "share 8445", "start"], _changes);
        Assert.Equal((8444, Another), Assert.Single(Shares));
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task WithoutTheFirstAddress_AnotherProgramHasThePort_TheOthersGoAndSettingsSaysWhy()
    {
        _shared[8444] = Another;
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        (_ruleAtRest, _portIsTaken) = (false, true);
        await RestartAsync(default);
        Assert.True(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await TakeBackAsync();
        Assert.Equal((8444, Another), Assert.Single(Shares));
        await StateIsAsync("closed", [], [8445, 8446, 8447]);
        // The port is free again: nothing is served before the user's click.
        _portIsTaken = false;
        await RestartAsync(default);
        Assert.Null(_host!.PagesPort);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheWebHostEndsWhileItIsTurnedOn_EveryShareStaysOnRecord(bool withoutTheFirst)
    {
        if (withoutTheFirst) _shared[8444] = Another;
        _ruleAtRest = false;
        _after = _ => _host = null;
        Assert.Contains("The web host ended", await _switch.TurnOnAsync(Dns, default));
        var ours = Shares.Where(s => s.Item2 == Pages).Select(s => s.Item1).ToArray();
        Assert.NotEmpty(ours);
        Assert.All(ours, p => Assert.True(OnRecord(p)));
        Assert.True(PhonePagesSwitch.MustTakeBack(Choice, null));
    }

    [Fact]
    public async Task SomethingElseComesInBetween_ItIsLeftAloneAndWhatMayBeOursIsOnRecord()
    {
        _after = what => { if (what is "share 8444" or "share 8446") _shared[int.Parse(what[^4..])] = Another; };
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        await StateIsAsync("on", [8445, 8447], []);
        Assert.True(File.Exists(PhonePagesChoice.PathFor(Choice, 8444)));
        Assert.True(File.Exists(PhonePagesChoice.PathFor(Choice, 8446)));
        Assert.False(OnRecord(8444));
        Assert.False(OnRecord(8446));
    }

    [Theory]
    [InlineData(8444)]
    [InlineData(8446)]
    public async Task AnAddressThatSomethingElseTookLater_IsSaid_AndLeftOutWithAPress(int port)
    {
        await AllOnAsync();
        _shared[port] = Another;
        Assert.Equal([port], (await _switch.StateAsync(Dns, default)).Lost);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Empty((await _switch.StateAsync(Dns, default)).Lost);
        Assert.False(OnRecord(port));
        Assert.Empty(_changes);
    }

    [Fact]
    public async Task UnderANewName_TailscalesOwnListenersAreNoOtherProgram()
    {
        await AllOnAsync();
        foreach (var port in new[] { 8444, 8445, 8446, 8447 }) _listeners.Add(new(System.Net.IPAddress.Parse("100.64.0.2"), port));
        // The shares under the old name are still in what tailscale says.
        (_earlier, _name) = (_name, "box.other.ts.net");
        _shared.Clear();
        Assert.Null(await _switch.TurnOnAsync(_name, default));
        Assert.Equal([8444, 8445, 8446, 8447], (await _switch.StateAsync(_name, default)).Open);
    }

    [Fact]
    public async Task TurnOff_WithoutTheFirstAddress_DoesNotStopAtARecordOfAnEarlierName()
    {
        _shared[8444] = Another;
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        _shared[8446] = Another;
        new PhonePagesChoice("box.other.ts.net:8446", Port, Shared: true).Write(PhonePagesChoice.PathFor(Choice, 8446));
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Equal([(8444, Another), (8446, Another)], Shares);
        Assert.Null(_host!.PagesPort);
    }

    [Fact]
    public async Task ARecordOfAnotherName_DoesNotStandForTheShareOfThisOne()
    {
        await AllOnAsync();
        new PhonePagesChoice("box.other.ts.net:8444", Port, Shared: true).Write(Choice);
        _shared.Remove(8444);
        // Ours from before is there under this name, and not on record.
        await StateIsAsync("on", [8445, 8446, 8447], [8444]);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["share 8444"], _changes);
        Assert.Equal($"{Dns}:8444", PhonePagesChoice.Read(Choice)!.Host);
        await StateIsAsync("on", [8444, 8445, 8446, 8447], []);
    }

    [Fact]
    public async Task WhoHasOneAddress_KeepsIt_AndGetsThreeMoreWithTheClickAndWithoutAnotherStart()
    {
        new PhonePagesChoice($"{Dns}:8444", Port, Shared: true).Write(Choice);
        _shared[8444] = Pages;
        await RestartAsync(default);
        _changes.Clear();
        Assert.False(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await StateIsAsync("on", [8444], [8445, 8446, 8447]);
        Assert.Empty(_changes);
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["share 8445", "share 8446", "share 8447"], _changes);
    }

    [Fact]
    public async Task AWebHostThatKnowsOneAddress_GetsNoMore()
    {
        _knowsOne = true;
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(["start with pages", "share 8444"], _changes);
        await StateIsAsync("on", [8444], []);
    }

    [Fact]
    public async Task WhenOneMoreFails_ThePagesStayOnWithTheOthers_AndItCanBePressedAgain()
    {
        _serveFails.Add(8446);
        Assert.Contains("8446", await _switch.TurnOnAsync(Dns, default));
        await StateIsAsync("on", [8444, 8445], [8446, 8447]);
        Assert.False(OnRecord(8446));
        _serveFails.Clear();
        await AllOnAsync();
    }

    [Theory]
    [InlineData(8446)]
    [InlineData(8444)]
    public async Task WhenOneCannotBeEnded_ThePagesStay(int stays)
    {
        await AllOnAsync();
        _offFails.Add(stays);
        Assert.Contains($"still shares the pages on port {stays}", await _switch.TurnOffAsync(default));
        Assert.Equal(Port, _host!.PagesPort);
        Assert.Equal("on", (await _switch.StateAsync(Dns, default)).Name);
        _offFails.Clear();
        Assert.Null(await _switch.TurnOffAsync(default));
        Assert.Empty(_shared);
    }

    [Fact]
    public async Task AnotherProgramHasThePort_EveryShareOfOursGoes_AndNoOther()
    {
        _shared[8447] = Another;
        Assert.Null(await _switch.TurnOnAsync(Dns, default));
        (_ruleAtRest, _portIsTaken) = (false, true);
        await RestartAsync(default);
        Assert.True(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await TakeBackAsync();
        Assert.Equal((8447, Another), Assert.Single(Shares));
        Assert.False(PhonePagesSwitch.MustTakeBack(Choice, null));
        await StateIsAsync("closed", [], [8444, 8445, 8446]);
    }

    [Fact]
    public async Task OneThatCannotBeTakenBackYet_DoesNotKeepTheOthers_AndIsTriedAgain()
    {
        await AllOnAsync();
        (_ruleAtRest, _portIsTaken) = (false, true);
        await RestartAsync(default);
        _offFails.Add(8444);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var done = PhonePagesSwitch.TakeBackAsync(new TailscaleCli(RunAsync, "tailscale"), Choice, time, default);
        Assert.False(done.IsCompleted);
        Assert.Equal((8444, Pages), Assert.Single(Shares));
        _offFails.Clear();
        time.Advance(PhonePagesSwitch.LookAgain);
        await done.WaitAsync(TestTimeouts.HangToken().Token);
        Assert.Empty(_shared);
    }

    [Fact]
    public async Task AfterAnEarlierVersionInBetween_TheSharesAreKnownAgain()
    {
        await AllOnAsync();
        // It writes the choice anew with what it knows, and leaves the rest.
        _knowsOne = true;
        PhonePagesChoice.Read(Choice)!.Write(Choice);
        await RestartAsync(default);
        _knowsOne = false;
        await RestartAsync(default);
        Assert.False(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await StateIsAsync("on", [8444, 8445, 8446, 8447], []);
    }

    [Fact]
    public async Task TurnedOffByAnEarlierVersion_TheOtherSharesGoWithTheNextStart()
    {
        await AllOnAsync();
        await TurnedOffByTheEarlierVersionAsync();
        Assert.Equal([(8445, Pages), (8446, Pages), (8447, Pages)], Shares);
        await StateIsAsync("broken", [8445, 8446, 8447], [8444]);

        _knowsOne = false;
        await RestartAsync(default);
        Assert.True(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await TakeBackAsync();
        Assert.Empty(_shared);
        Assert.Empty(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task TurningOn_WhereThePortIsTaken_EndsWhatAnEarlierVersionLeft()
    {
        await AllOnAsync();
        await TurnedOffByTheEarlierVersionAsync();
        (_knowsOne, _portIsTaken) = (false, true);
        Assert.Contains("could not use port", await _switch.TurnOnAsync(Dns, default));
        Assert.Empty(_shared);
        await StateIsAsync("off", [], [8444, 8445, 8446, 8447]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheFirstFails_TheOthersGoBeforeThePages_OrThePagesStay(bool oneStays)
    {
        await AllOnAsync();
        await TurnedOffByTheEarlierVersionAsync();
        _knowsOne = false;
        _serveFails.Add(8444);
        if (oneStays) _offFails.Add(8445);
        Assert.Contains("did not succeed", await _switch.TurnOnAsync(Dns, default));
        Assert.Equal(oneStays ? 1 : 0, _shared.Count);
        Assert.Equal(oneStays, _shared.ContainsKey(8445));
        Assert.Equal(oneStays ? (int?)Port : null, _host!.PagesPort);
        // The one that stays works, and is what Settings shows.
        Assert.Equal(oneStays ? "on" : "off", (await _switch.StateAsync(Dns, default)).Name);
    }

    [Fact]
    public async Task WhileTailscaleIsNotConnected_NothingIsLostFromTheRecord()
    {
        await AllOnAsync();
        _notConnected = true;
        Assert.NotNull(await _switch.TurnOffAsync(default));
        Assert.Empty(_changes);
        Assert.All(new[] { 8444, 8445, 8446, 8447 }, p => Assert.True(OnRecord(p)));
    }

    [Fact]
    public async Task UnderANewName_WhenTurningOnFails_TheSharesOfTheOldOneStayOnRecord()
    {
        await AllOnAsync();
        // tailscale has the shares again when it has the old name again; until then it says nothing of them.
        _shared.Clear();
        _name = "box.other.ts.net";
        _serveFails.Add(8444);
        Assert.Contains("did not succeed", await _switch.TurnOnAsync(_name, default));
        foreach (var port in new[] { 8444, 8445, 8446, 8447 })
        {
            Assert.True(OnRecord(port));
            Assert.Equal($"{Dns}:{port}", PhonePagesChoice.Read(port == 8444 ? Choice : PhonePagesChoice.PathFor(Choice, port))!.Host);
        }
    }

    [Fact]
    public async Task ARecordForAnotherPort_IsTakenBack_AndTheSharesThatAreServedStay()
    {
        await AllOnAsync();
        new PhonePagesChoice($"{Dns}:8446", Port + 1, Shared: true).Write(PhonePagesChoice.PathFor(Choice, 8446));
        _shared.Remove(8446);
        Assert.True(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await TakeBackAsync();
        Assert.Equal([(8444, Pages), (8445, Pages), (8447, Pages)], Shares);
        Assert.False(PhonePagesSwitch.MustTakeBack(Choice, _host!.PagesPort));
        await StateIsAsync("on", [8444, 8445, 8447], [8446]);
    }

    [Theory]
    [InlineData(8445, false)]
    [InlineData(8445, true)]
    [InlineData(8444, false)]
    [InlineData(8444, true)]
    public async Task AShareSomethingElseJoined_StaysOnRecordUntilOursIsGone(int joined, bool turnedOff)
    {
        await AllOnAsync();
        _shared[joined] = Another;
        if (turnedOff)
        {
            Assert.Null(await _switch.TurnOffAsync(default));
            Assert.Null(_host!.PagesPort);
            Assert.Equal((joined, Another), Assert.Single(Shares));
        }
        else
        {
            Assert.Null(await _switch.TurnOnAsync(Dns, default));
            Assert.False(OnRecord(joined));   // no page gets it
        }
        // The rest is gone and ours is left, while another program has the port.
        _shared[joined] = Pages;
        (_ruleAtRest, _portIsTaken) = (false, true);
        _host = new WebHostInfo(3, 5290, "http://127.0.0.1:5290/");
        Assert.True(PhonePagesSwitch.MustTakeBack(Choice, null));
        _onRecordAtRest = false;
        await TakeBackAsync();
        Assert.Empty(_shared);
        Assert.False(PhonePagesSwitch.MustTakeBack(Choice, null));
    }

    [Fact]
    public void TheWebHostUsesAnAddress_WhileItsShareIsOnRecord()
    {
        var choice = new PhonePagesChoice($"{Dns}:8444", Port, Shared: true);
        choice.Write(Choice);
        var options = WebHost.WithChosenPages(new WebHostOptions(5290, [$"{Dns}:8443"], "wwwroot"), choice, Choice);
        Assert.Equal([$"{Dns}:8445", $"{Dns}:8446", $"{Dns}:8447"], options.MorePagesHosts);
        Assert.True(options.PagesHostIsShared!($"{Dns}:8444"));
        Assert.False(options.PagesHostIsShared($"{Dns}:8445"));

        var record = PhonePagesChoice.PathFor(Choice, 8445);
        new PhonePagesChoice($"{Dns}:8445", Port, Shared: true).Write(record);
        Assert.True(options.PagesHostIsShared($"{Dns}:8445"));
        Assert.False(options.PagesHostIsShared($"{Dns}:8446"));
        // Made for another port, or under another name: no phone gets to these pages by it.
        new PhonePagesChoice($"{Dns}:8445", Port + 1, Shared: true).Write(record);
        Assert.False(options.PagesHostIsShared($"{Dns}:8445"));
        new PhonePagesChoice("box.other.ts.net:8445", Port, Shared: true).Write(record);
        Assert.False(options.PagesHostIsShared($"{Dns}:8445"));

        // The app's own address is never one of a page's.
        var own = WebHost.WithChosenPages(new WebHostOptions(5290, [$"{Dns}:8446"], "wwwroot"), choice, Choice);
        Assert.Equal([$"{Dns}:8445", $"{Dns}:8447"], own.MorePagesHosts);
    }
}

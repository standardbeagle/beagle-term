using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.App.Telemetry;
using BeagleTerm.Telemetry;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.TelemetryData;

/// <summary>Records every request instead of opening a socket; answers with a chosen status.</summary>
internal sealed class FakeTelemetryTransport : ITelemetryTransport
{
    public List<(string Method, Uri Url, string? Body)> Calls { get; } = [];
    public Func<Uri, int?> Answer { get; set; } = _ => 202;

    public Task<int?> PostAsync(Uri url, string json, CancellationToken ct)
    {
        lock (Calls) Calls.Add(("POST", url, json));
        return Task.FromResult(Answer(url));
    }

    public Task<int?> DeleteAsync(Uri url, CancellationToken ct)
    {
        lock (Calls) Calls.Add(("DELETE", url, null));
        return Task.FromResult(Answer(url));
    }
}

public class TelemetryPolicyTests
{
    private static readonly TelemetryEnvironment Release = new() { Available = true, VersionStamped = true, IsDefaultInstance = true };
    private const string Fp = "fingerprint-a";

    private static TelemetryMode Mode(TelemetryEnvironment env, TelemetryState? state = null, int major = 1, string fp = Fp) =>
        TelemetryPolicy.Decide(env, state ?? new TelemetryState(), major, fp).Mode;

    private static TelemetryState Said(string decision, int major = 1, string fp = Fp) =>
        new() { Decision = decision, DecidedMajor = major, DecidedFingerprint = fp };

    [Fact]
    public void AReleaseBuildAsksUntilAnswered()
    {
        Assert.Equal(TelemetryMode.Ask, Mode(Release));
        Assert.Equal(TelemetryMode.On, Mode(Release, Said(TelemetryState.Allowed)));
        Assert.Equal(TelemetryMode.Off, Mode(Release, Said(TelemetryState.Declined)));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("OFF")]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("no")]
    public void BeagleTelemetryOffWinsOverAYes(string value)
    {
        var d = TelemetryPolicy.Decide(Release with { Switch = value }, Said(TelemetryState.Allowed), 1, Fp);
        Assert.Equal(TelemetryMode.Disabled, d.Mode);
        Assert.Equal("env", d.DisabledReason);
        Assert.False(d.Recording);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    public void DoNotTrackWinsOverAYesAndOverDryRun(string value)
    {
        Assert.Equal(TelemetryMode.Disabled, Mode(Release with { DoNotTrack = value }, Said(TelemetryState.Allowed)));
        Assert.Equal(TelemetryMode.Disabled, Mode(Release with { DoNotTrack = value, Switch = "dry-run" }));
    }

    [Fact]
    public void DoNotTrackZeroDoesNotTurnItOff() =>
        Assert.Equal(TelemetryMode.On, Mode(Release with { DoNotTrack = "0" }, Said(TelemetryState.Allowed)));

    [Theory]
    [InlineData("debug")]
    [InlineData("unstamped")]
    [InlineData("named-instance")]
    [InlineData("ci")]
    [InlineData("test-host")]
    public void DevTestAndCiBuildsNeverCollectEvenAfterAYes(string build)
    {
        var env = build switch
        {
            "debug" => Release with { IsDebugBuild = true },
            "unstamped" => Release with { VersionStamped = false },
            "named-instance" => Release with { IsDefaultInstance = false },
            "ci" => Release with { IsCi = true },
            _ => Release with { IsTestHost = true },
        };
        var d = TelemetryPolicy.Decide(env, Said(TelemetryState.Allowed), 1, Fp);
        Assert.Equal(TelemetryMode.Disabled, d.Mode);
        Assert.Equal("dev", d.DisabledReason);
    }

    [Fact]
    public void ThisTestHostIsOff()
    {
        // The real environment of this process: a test host is never a release.
        var env = TelemetryEnvironment.FromProcess("1.4.2");
        Assert.True(env.IsTestHost);
        Assert.Equal(TelemetryMode.Disabled, Mode(env, Said(TelemetryState.Allowed)));
    }

    [Fact]
    public void DryRunRunsTheConsentFlowInADevBuild()
    {
        var d = TelemetryPolicy.Decide(Release with { IsDebugBuild = true, Switch = "dry-run" }, new TelemetryState(), 1, Fp);
        Assert.Equal(TelemetryMode.Ask, d.Mode);
        Assert.True(d.DryRun);
    }

    [Fact]
    public void ANoIsAskedAgainOnlyOnceAfterAMajorVersionThatChangedTheFields()
    {
        var no = Said(TelemetryState.Declined, major: 1, fp: "fields-v1");
        Assert.Equal(TelemetryMode.Off, Mode(Release, no, major: 1, fp: "fields-v2"));   // same major
        Assert.Equal(TelemetryMode.Off, Mode(Release, no, major: 2, fp: "fields-v1"));   // nothing changed
        Assert.Equal(TelemetryMode.Ask, Mode(Release, no, major: 2, fp: "fields-v2"));   // both
        // Asked again and said no again: recorded against the new major and fields, so never again for it.
        var again = Said(TelemetryState.Declined, major: 2, fp: "fields-v2");
        Assert.Equal(TelemetryMode.Off, Mode(Release, again, major: 2, fp: "fields-v2"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("http://collector.example.com", null)]
    [InlineData("https://user:pw@collector.example.com", null)]
    [InlineData("ftp://collector.example.com", null)]
    [InlineData("https://collector.example.com/v1/batch", "https://collector.example.com/")]
    [InlineData("https://collector.example.com", "https://collector.example.com/")]
    [InlineData("http://127.0.0.1:8787", "http://127.0.0.1:8787/")]
    [InlineData("http://localhost:8787/", "http://localhost:8787/")]
    public void TheCollectorIsHttpsOrThisMachineAndTheDefaultIsNotLiveYet(string? url, string? expected)
    {
        Assert.False(TelemetryPolicy.DefaultCollectorLive);
        Assert.Equal(expected, TelemetryPolicy.CollectorBase(Release with { Url = url })?.ToString());
    }
}

public sealed class TelemetryServiceTests : IDisposable
{
    private readonly string _dir = TestTemp.CreateSubdirectory("telemetry-").FullName;
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeTelemetryTransport _net = new();
    private static readonly TelemetryEnvironment Release = new()
    {
        Available = true, VersionStamped = true, IsDefaultInstance = true, Url = "https://collector.example.com",
    };

    public TelemetryServiceTests() => _time.SetLocalTimeZone(TimeZoneInfo.Utc);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private TelemetryService Make(TelemetryEnvironment? env = null)
    {
        var s = new TelemetryService(env ?? Release, TelemetrySchemaTests.Facts, new TelemetryStore(_dir), _net, _time);
        s.Initialize();
        return s;
    }

    private async Task NextDayAndTick(TelemetryService s, int days = 1)
    {
        _time.Advance(TimeSpan.FromDays(days));
        await s.TickAsync(CancellationToken.None);
    }

    private List<JsonObject> Batches() =>
        _net.Calls.Where(c => c.Method == "POST" && c.Url.AbsolutePath == "/v1/batch")
            .Select(c => JsonNode.Parse(c.Body!)!.AsObject()).ToList();

    [Fact]
    public async Task NothingIsSentOrWrittenBeforeTheUserAnswers()
    {
        var s = Make();
        Assert.Equal(TelemetryMode.Ask, s.Decision.Mode);
        s.Count("session.local");
        await NextDayAndTick(s, 3);
        Assert.Empty(_net.Calls);
        Assert.False(Directory.Exists(Path.Combine(_dir, "queue")));
        Assert.False(File.Exists(Path.Combine(_dir, "current.json")));
        Assert.False(File.Exists(Path.Combine(_dir, "state.json")));
    }

    [Fact]
    public async Task NothingIsSentAfterNoThanks_AndTheAnswerIsRemembered()
    {
        var s = Make();
        s.Count("session.local");
        s.Decide(false);
        s.Count("session.local");
        await NextDayAndTick(s, 2);
        Assert.Empty(_net.Calls);

        var again = Make();
        Assert.Equal(TelemetryMode.Off, again.Decision.Mode);
        Assert.Null(again.Status()["installId"]);
    }

    [Fact]
    public async Task NothingIsSentAfterAnX_AndItIsNoAnswer_AlsoAfterARestart()
    {
        var s = Make();
        s.Count("session.local");
        s.Close();
        foreach (var now in new[] { s, Make() })
        {
            Assert.Equal(new TelemetryDecision(TelemetryMode.Ask, null, false, Closed: true), now.Decision);
            Assert.Null(now.Status()["installId"]);
            Assert.Null(now.Status()["decidedAt"]);
            now.Count("session.local");
            now.Error(new InvalidOperationException());
            var preview = await now.PreviewAsync(CancellationToken.None);
            Assert.Null(preview["features"]);
            Assert.Null(preview["errors"]);
            await NextDayAndTick(now, 2);
        }
        Assert.Empty(_net.Calls);
        Assert.False(Directory.Exists(Path.Combine(_dir, "queue")));
        Assert.False(File.Exists(Path.Combine(_dir, "current.json")));
        // Nor asked again when what is collected changes, which a "no" would be.
        Assert.True(TelemetryPolicy.Decide(Release, new TelemetryStore(_dir).LoadState(), 99, "other-fields").Closed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterAnX_SettingsStillTakesEitherAnswer(bool allow)
    {
        var mode = allow ? TelemetryMode.On : TelemetryMode.Off;
        Make().Close();
        var s = Make();
        s.Decide(allow);
        Assert.Equal(mode, s.Decision.Mode);
        s.Count("session.wsl");
        await NextDayAndTick(s);
        Assert.Equal(allow ? 1 : 0, Batches().Count);
        Assert.Equal(mode, Make().Decision.Mode);
    }

    /// <summary>What was counted before an X or a no, here or in the session server, is not in what a later yes sends.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AYesAfterAnXOrANo_StartsAtZero(bool restarted)
    {
        foreach (var close in new Action<TelemetryService>[] { s => s.Close(), s => s.Decide(false) })
        {
            _net.Calls.Clear();
            var daemon = new TelemetryTally();
            daemon.Count("daemon.start");
            var s = Make();
            s.Count("session.local");
            close(s);
            if (restarted) s = Make();
            s.DaemonSource = _ => Task.FromResult<TallySnapshot?>(daemon.Drain());
            s.Decide(true);
            daemon.Count("client.phone");
            s.Count("session.wsl");
            await NextDayAndTick(s);
            await NextDayAndTick(s);
            var sent = Batches().SelectMany(b => b["features"]?.AsObject().Select(f => f.Key) ?? []).ToHashSet();
            Assert.Contains("session.wsl", sent);
            Assert.Contains("client.phone", sent);
            Assert.DoesNotContain("session.local", sent);
            Assert.DoesNotContain("daemon.start", sent);
            s.Dispose();
            Directory.Delete(_dir, recursive: true);
            Directory.CreateDirectory(_dir);
        }
    }

    /// <summary>Two windows' processes ask at once.</summary>
    [Fact]
    public void AnXInOneWindow_StandsInTheOther()
    {
        var (one, other) = (Make(), Make());
        one.Close();
        Assert.Equal(true, other.Status()["closed"]);
    }

    [Fact]
    public void AnXInAWindowThatStillAsks_DoesNotUndoAnAnswerGivenInAnother()
    {
        var (one, other) = (Make(), Make());
        one.Decide(true);
        other.Close();
        Assert.Equal(TelemetryState.Allowed, new TelemetryStore(_dir).LoadState().Decision);
        Assert.Equal(TelemetryMode.On, other.Decision.Mode);
    }

    [Fact]
    public async Task NothingIsSentWhenTheEnvironmentSaysNo_EvenAfterAYes()
    {
        Make().Decide(true);
        foreach (var env in new[] { Release with { Switch = "off" }, Release with { DoNotTrack = "1" }, Release with { IsCi = true } })
        {
            var s = Make(env);
            Assert.Equal(TelemetryMode.Disabled, s.Decision.Mode);
            s.Count("session.local");
            await NextDayAndTick(s);
            await s.SendQueuedAsync(CancellationToken.None);
        }
        Assert.Empty(_net.Calls);
    }

    [Fact]
    public async Task AfterAYesEachDayIsSentOnceTheNextDay_AsThePreviewShowedIt()
    {
        var s = Make();
        s.Count("session.wsl");
        s.Count("session.wsl");
        s.Time("connect.wsl", TimeSpan.FromSeconds(3));
        var preview = await s.PreviewAsync(CancellationToken.None);
        s.Decide(true);
        Assert.Equal((string?)preview["installId"], (string?)s.Status()["installId"]);

        await s.TickAsync(CancellationToken.None);
        Assert.Empty(_net.Calls);                       // today is not finished

        await NextDayAndTick(s);
        var sent = Assert.Single(Batches());
        Assert.Equal(preview.ToJsonString(), sent.ToJsonString());
        Assert.Equal("2-4", (string?)sent["features"]!["session.wsl"]);
        Assert.Empty(TelemetrySchema.Current.ValidateBatch(JsonDocument.Parse(sent.ToJsonString()).RootElement));

        await NextDayAndTick(s);                        // nothing new: nothing sent
        Assert.Single(Batches());
        var log = s.Log();
        Assert.Contains(log, e => (string?)e["outcome"] == "sent");
    }

    [Fact]
    public async Task ARestartKeepsTheDaysCounts()
    {
        var s = Make();
        s.Decide(true);
        s.Count("agent.claude");
        s.Dispose();                                    // writes current.json

        var restarted = Make();
        await NextDayAndTick(restarted);
        var sent = Assert.Single(Batches());
        Assert.Equal("1", (string?)sent["features"]!["agent.claude"]);
    }

    [Fact]
    public async Task DryRunNeverTouchesTheNetwork()
    {
        var s = Make(Release with { IsDebugBuild = true, Switch = "dry-run" });
        Assert.Equal(TelemetryMode.Ask, s.Decision.Mode);
        s.Decide(true);
        s.Count("session.local");
        await NextDayAndTick(s);
        await s.DeleteMyDataAsync(CancellationToken.None);
        Assert.Empty(_net.Calls);
    }

    [Fact]
    public async Task WithNoCollectorDeployedAYesSendsNothing_AndTheLogSaysWhatWouldHaveGone()
    {
        var s = Make(Release with { Url = null });
        s.Decide(true);
        s.Count("session.ssh");
        await NextDayAndTick(s);
        Assert.Empty(_net.Calls);
        var entry = Assert.Single(s.Log());
        Assert.Equal("not-sent-no-collector", (string?)entry["outcome"]);
        Assert.NotNull(entry["payload"]);
    }

    [Fact]
    public async Task AFailedSendIsTriedAtMostThreeTimes_ThenDropped()
    {
        _net.Answer = _ => null;                        // offline
        var s = Make();
        s.Decide(true);
        s.Count("session.local");
        await NextDayAndTick(s);
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        await s.TickAsync(CancellationToken.None);
        Assert.Equal(TelemetryService.MaxAttempts, Batches().Count);
        Assert.Contains(s.Log(), e => (string?)e["outcome"] == "dropped-after-retries");
        Assert.Equal(0, (int)s.Status()["queued"]!);
    }

    [Fact]
    public async Task ARefusedBatchIsNeverRetried()
    {
        _net.Answer = _ => 400;
        var s = Make();
        s.Decide(true);
        s.Count("session.local");
        await NextDayAndTick(s);
        await s.TickAsync(CancellationToken.None);
        Assert.Single(Batches());
    }

    [Fact]
    public void TheQueueKeepsAtMostFourteenDays()
    {
        var store = new TelemetryStore(_dir);
        for (var d = 1; d <= 30; d++)
            store.Enqueue(new DateOnly(2026, 11, d), new JsonObject { ["schema"] = 1 });
        var queued = store.ListQueue();
        Assert.Equal(TelemetryStore.MaxQueuedDays, queued.Count);
        Assert.Equal(new DateOnly(2026, 11, 17), queued[0].Day);   // the newest fourteen
    }

    [Fact]
    public void TheLogIsBounded()
    {
        var store = new TelemetryStore(_dir);
        var payload = new JsonObject { ["pad"] = new string('x', 2000) };
        for (var i = 0; i < 1000; i++)
            store.Append(new SentEntry(DateTimeOffset.UnixEpoch.AddMinutes(i), "batch", "sent", "2026-12-11", 202, payload));
        Assert.True(store.ReadLog().Count <= TelemetryStore.MaxLogEntries);
        Assert.True(new FileInfo(Path.Combine(_dir, "sent.jsonl")).Length <= TelemetryStore.MaxLogBytes);
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(999).ToString("o"), (string?)store.ReadLog()[0]["at"]);
    }

    [Fact]
    public async Task DeleteMyDataNamesEveryIdAndClearsEverythingLocal()
    {
        var s = Make();
        s.Decide(true);
        var first = (string)s.Status()["installId"]!;
        s.ResetInstallId();
        var second = (string)s.Status()["installId"]!;
        Assert.NotEqual(first, second);
        s.Count("session.local");
        await NextDayAndTick(s);
        _net.Calls.Clear();

        var result = await s.DeleteMyDataAsync(CancellationToken.None);

        var deletes = _net.Calls.Where(c => c.Method == "DELETE").Select(c => c.Url.AbsolutePath).OrderBy(p => p).ToList();
        Assert.Equal(new[] { "/v1/install/" + first, "/v1/install/" + second }.OrderBy(p => p), deletes);
        Assert.Equal(2, result.Deleted);
        Assert.Null(s.Status()["installId"]);
        Assert.False(Directory.EnumerateFiles(Path.Combine(_dir, "queue")).Any());
        var log = Assert.Single(s.Log());                // only the record of the delete itself
        Assert.Equal("delete", (string?)log["kind"]);
        Assert.Equal(TelemetryMode.On, s.Decision.Mode);   // the answer stays; the next batch gets a new id
    }

    [Fact]
    public async Task DeleteKeepsTheIdsTheCollectorDidNotConfirm()
    {
        var s = Make();
        s.Decide(true);
        var id = (string)s.Status()["installId"]!;
        _net.Answer = _ => null;
        var result = await s.DeleteMyDataAsync(CancellationToken.None);
        Assert.Equal(1, result.Failed);
        _net.Answer = _ => 204;
        _net.Calls.Clear();
        await s.DeleteMyDataAsync(CancellationToken.None);
        Assert.Contains(_net.Calls, c => c.Url.AbsolutePath == "/v1/install/" + id);
    }

    [Fact]
    public async Task TheInstallIdIsReplacedEveryNinetyDays()
    {
        var s = Make();
        s.Decide(true);
        var first = (string)s.Status()["installId"]!;
        _time.Advance(TimeSpan.FromDays(91));
        await s.TickAsync(CancellationToken.None);
        Assert.NotEqual(first, (string)s.Status()["installId"]!);
        _net.Calls.Clear();
        await s.DeleteMyDataAsync(CancellationToken.None);
        Assert.Contains(_net.Calls, c => c.Url.AbsolutePath == "/v1/install/" + first);   // still named while its rows may exist
    }

    [Fact]
    public void TheE2eResetIsRefusedOnTheDefaultInstanceAndWithoutTheHook()
    {
        Assert.False(Make(Release with { E2eHook = true }).ResetForE2e());
        Assert.False(Make(Release with { IsDefaultInstance = false }).ResetForE2e());
        var e2e = Make(Release with { IsDefaultInstance = false, E2eHook = true });
        Assert.True(e2e.ResetForE2e());
        Assert.Equal(TelemetryMode.Ask, e2e.Decision.Mode);
        Assert.True(e2e.Decision.DryRun);
    }

    [Fact]
    public void ADisabledBuildNeverReadsOrWritesTheDirectory()
    {
        var empty = Path.Combine(_dir, "never-made");
        var s = new TelemetryService(Release with { IsTestHost = true }, TelemetrySchemaTests.Facts, new TelemetryStore(empty), _net, _time);
        s.Initialize();
        s.Count("app.start");
        s.Decide(true);
        s.Dispose();
        Assert.False(Directory.Exists(empty));
    }
}

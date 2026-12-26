using System.Net;
using System.Text.Json;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web.Auth;
using BeagleTerm.Web.Push;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// A push service that is not one: it records every request and answers with whatever status the test says. No
/// test sends a real push to a real push service.
/// </summary>
internal sealed class FakePushService : HttpMessageHandler
{
    public sealed record Received(Uri Uri, Dictionary<string, string> Headers, byte[] Body);

    private readonly object _lock = new();
    private readonly List<Received> _received = [];
    public HttpStatusCode Status { get; set; } = HttpStatusCode.Created;

    public IReadOnlyList<Received> Requests { get { lock (_lock) return [.. _received]; } }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in request.Headers) headers[h.Key] = string.Join(",", h.Value);
        if (request.Content is not null)
            foreach (var h in request.Content.Headers) headers[h.Key] = string.Join(",", h.Value);
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        lock (_lock) _received.Add(new Received(request.RequestUri!, headers, body));
        return new HttpResponseMessage(Status);
    }
}

/// <summary>
/// When the web host pushes a phone (W6): the daemon's own activity facts, a 10 s delay an answer cancels, one item
/// per terminal (Topic), the RFC 8030 headers, catch-up as one push, the name only for a device that opted in, and
/// subscriptions pruned on 404/410 and removed with their device.
/// </summary>
public sealed class PushNotifierTests : IDisposable
{
    internal static readonly PushEndpointPolicy TestPolicy = new(["push.test"]);
    private static readonly DateTime T0 = new(2026, 12, 6, 9, 0, 0, DateTimeKind.Utc);

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(T0));
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakePushService _service = new();
    private readonly HttpClient _http;
    private readonly WebPushService _push;
    private readonly List<TestPushReceiver> _receivers = [];

    public PushNotifierTests()
    {
        _http = new HttpClient(_service);
        _push = new WebPushService(_store, VapidKey.Create(), _time, _http, TestPolicy);
    }

    public void Dispose()
    {
        _push.Dispose();
        _http.Dispose();
        _store.Dispose();
        foreach (var r in _receivers) r.Dispose();
    }

    private static string DeviceId(char c) => "d_" + new string(c, 26);

    /// <summary>A paired device with a subscription; returns its receiver (the phone's keys).</summary>
    private TestPushReceiver Subscribe(string deviceId, bool includeName = false)
    {
        Assert.True(_store.AddWebDevice(new WebDevice(deviceId, "Phone", """{"crv":"P-256","kty":"EC","x":"a","y":"b"}""", "ABCD-EFGH",
            ["observe", "respond"], T0, T0, null, null)));
        var receiver = new TestPushReceiver();
        _receivers.Add(receiver);
        Assert.Null(_push.Subscribe(deviceId, $"https://fcm.push.test/send/{deviceId}", receiver.P256dh, receiver.AuthB64, includeName));
        return receiver;
    }

    private void Frame(string type, object payload) =>
        _push.Notifier.Observe(type, JsonSerializer.Serialize(new { type, payload }));

    private void Activity(string pid, string state, object? outcome = null, string? host = null, string? title = null, object? attention = null, string? evidence = null) =>
        Frame("process:activity", new Dictionary<string, object?>
        {
            ["processId"] = pid, ["state"] = state, ["outcome"] = outcome, ["title"] = title, ["agent"] = "claude",
            ["sessionId"] = host, ["attention"] = attention, ["evidence"] = evidence,
        });

    private async Task Advance(TimeSpan by)
    {
        // In steps under the wake check's threshold, so advancing a test's clock never reads as the computer sleeping.
        for (var left = by; left > TimeSpan.Zero; left -= TimeSpan.FromSeconds(5))
            _time.Advance(left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5));
        await _push.Notifier.DrainAsync();
    }

    /// <summary>Past the start-up catch-up window, with nothing pending: the steady state.</summary>
    private Task Settled() => Advance(PushNotifier.CatchUpWindow + TimeSpan.FromSeconds(1));

    [Fact]
    public async Task NeedsInput_IsPushedAfterTenSeconds_WithTheRfc8030Headers_AndNoScreenContent()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();

        Activity("p1", "needs-input", title: "Refactor the parser");
        await Advance(TimeSpan.FromSeconds(9));
        Assert.Empty(_service.Requests);
        await Advance(TimeSpan.FromSeconds(1));

        var r = Assert.Single(_service.Requests);
        Assert.Equal("3600", r.Headers["TTL"]);
        Assert.Equal("high", r.Headers["Urgency"]);
        Assert.Equal(PushSender.TopicFor("p1"), r.Headers["Topic"]);
        Assert.True(r.Headers["Topic"].Length <= 32);
        Assert.Equal("aes128gcm", r.Headers["Content-Encoding"]);
        var auth = r.Headers["Authorization"];
        Assert.StartsWith("vapid t=", auth);
        var jwt = auth["vapid t=".Length..auth.IndexOf(',')];
        Assert.True(VapidKey.VerifyJwt(jwt, _push.Sender.Vapid.PublicKey));
        var claims = JsonDocument.Parse(Base64Url.Decode(jwt.Split('.')[1])!).RootElement;
        Assert.Equal("https://fcm.push.test", claims.GetProperty("aud").GetString());
        Assert.InRange(claims.GetProperty("exp").GetInt64() - _time.GetUtcNow().ToUnixTimeSeconds(), 1, 24 * 3600);

        var payload = phone.DecryptJson(r.Body);
        Assert.Equal("needs-input", payload.GetProperty("kind").GetString());
        Assert.Equal("term:p1", payload.GetProperty("ref").GetString());
        Assert.Equal(1, payload.GetProperty("count").GetInt32());
        Assert.False(payload.TryGetProperty("name", out _));   // no opt-in: nothing that names the terminal
        Assert.Equal(3, payload.EnumerateObject().Count());
    }

    [Fact]
    public async Task AnAnswerWithinTheDelay_CancelsThePush()
    {
        Subscribe(DeviceId('a'));
        await Settled();

        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(5));
        Activity("p1", "working");   // answered at the computer
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(_service.Requests);

        // An agent question answered in time: the same.
        Frame("post:changed", new { post = Post("q1", "p2", open: true) });
        await Advance(TimeSpan.FromSeconds(3));
        Frame("post:changed", new { post = Post("q1", "p2", open: false) });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task AQuestionAnsweredElsewhere_AfterItWasPushed_IsTakenBackOffThePhone_UnderItsTopic()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        Frame("post:changed", new { post = Post("q1", "p2", open: true) });
        await Advance(TimeSpan.FromSeconds(11));
        var asked = Assert.Single(_service.Requests);
        Assert.Equal("ask", phone.DecryptJson(asked.Body).GetProperty("kind").GetString());

        // Answered at the desktop (or in another window, or on another phone): the shown notification is closed.
        Frame("post:changed", new { post = Post("q1", "p2", open: false) });
        await _push.Notifier.DrainAsync();
        Assert.Equal(2, _service.Requests.Count);
        var clear = phone.DecryptJson(_service.Requests[1].Body);
        Assert.Equal(PushNotifier.ClearKind, clear.GetProperty("kind").GetString());
        Assert.Equal("term:p2", clear.GetProperty("ref").GetString());
        Assert.Equal(0, clear.GetProperty("count").GetInt32());
        Assert.Equal(asked.Headers["Topic"], _service.Requests[1].Headers["Topic"]);

        // Settled once is cleared once.
        Frame("post:changed", new { post = Post("q1", "p2", open: false) });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(2, _service.Requests.Count);
    }

    [Theory]
    [InlineData(null, 1)]    // a daemon from before it said so
    [InlineData(true, 1)]
    [InlineData(false, 0)]   // it wants something done and asks nothing: the inbox lists nothing either
    public async Task AMessageThatTakesAReply_IsPushed_UnlessTheDaemonSaysItNeedsNobody(bool? needsYou, int pushes)
    {
        Subscribe(DeviceId('a'));
        await Settled();
        var post = new Dictionary<string, object?>
        {
            ["id"] = "a1", ["state"] = "open", ["replyable"] = true, ["answerable"] = true, ["from"] = new { processId = "p2", name = "Claude", agent = "claude" },
        };
        if (needsYou is { } says) post["needsYou"] = says;
        Frame("post:changed", new { post });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(pushes, _service.Requests.Count);
    }

    [Fact]
    public async Task AQuestionClearedInAWindow_TakesItsPushBack_AndIsNotPushedWhileItStaysUnanswered()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        Frame("post:changed", new { post = Post("q1", "p2", open: true) });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Single(_service.Requests);

        // Cleared is read, never answered: it is still open and answerable in its project's messages.
        Frame("post:changed", new { post = Post("q1", "p2", open: true, readAt: "2026-12-01T10:00:00Z") });
        await _push.Notifier.DrainAsync();
        Assert.Equal(PushNotifier.ClearKind, phone.DecryptJson(_service.Requests[1].Body).GetProperty("kind").GetString());

        Frame("post:changed", new { post = Post("q1", "p2", open: true, readAt: "2026-12-01T10:00:00Z") });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task ASnoozedQuestion_TakesItsPushBack_AndIsPushedAgainWhenItComesBack()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        Frame("post:changed", new { post = Post("q1", "p2", open: true) });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Single(_service.Requests);

        Frame("post:changed", new { post = Post("q1", "p2", open: true, readAt: "2026-12-01T10:00:00Z", snoozedUntil: "2026-12-01T11:00:00Z") });
        await _push.Notifier.DrainAsync();
        Assert.Equal(PushNotifier.ClearKind, phone.DecryptJson(_service.Requests[1].Body).GetProperty("kind").GetString());

        Frame("post:changed", new { post = Post("q1", "p2", open: true) });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(3, _service.Requests.Count);
        Assert.Equal("ask", phone.DecryptJson(_service.Requests[2].Body).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task ATerminalThatStopsWaiting_AfterItsPush_IsCleared_AndOneThatEndsToo()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        Activity("p1", "needs-input");
        Activity("p3", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, _service.Requests.Count);

        Activity("p1", "working");   // the user answered from any client, or typed at the terminal
        Frame("process:exited", new { processId = "p3" });
        await _push.Notifier.DrainAsync();
        var clears = _service.Requests.Skip(2).Select(r => phone.DecryptJson(r.Body)).ToList();
        Assert.Equal(2, clears.Count);
        Assert.All(clears, c => Assert.Equal(PushNotifier.ClearKind, c.GetProperty("kind").GetString()));
        Assert.Equal(["term:p1", "term:p3"], clears.Select(c => c.GetProperty("ref").GetString()).Order().ToArray());
    }

    [Fact]
    public async Task AClearedAsk_TakesItsPushBack_AndTheNextAskIsPushed()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        Activity("p1", "needs-input", attention: new { ask = 7, cleared = false, ignored = false });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Single(_service.Requests);

        Activity("p1", "needs-input", attention: new { ask = 7, cleared = true, ignored = false });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(PushNotifier.ClearKind, phone.DecryptJson(_service.Requests.Skip(1).Single().Body).GetProperty("kind").GetString());

        Activity("p1", "needs-input", attention: new { ask = 8, cleared = false, ignored = false });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("needs-input", phone.DecryptJson(_service.Requests.Skip(2).Single().Body).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task TypingAtAPrompt_IsNotAnotherPush_ButAnotherQuestionIs()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        Activity("p1", "needs-input", attention: new { ask = 7, cleared = false, ignored = false }, evidence: "Name?");
        await Advance(TimeSpan.FromSeconds(11));
        Activity("p1", "needs-input", attention: new { ask = 8, cleared = false, ignored = false }, evidence: "Name?");
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Single(_service.Requests);

        Activity("p1", "needs-input", attention: new { ask = 9, cleared = false, ignored = false }, evidence: "Overwrite it?");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task AnIgnoredTerminal_IsNeverPushed()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        Activity("p1", "needs-input", attention: new { ask = 7, cleared = false, ignored = true });
        Activity("p2", "ready", outcome: new { at = 5, said = "Which one?", kind = "asked" }, attention: new { ask = (long?)null, cleared = false, ignored = true });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task WhatWasNeverPushed_IsNeverCleared()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(3));
        Activity("p1", "working");
        Frame("process:exited", new { processId = "p1" });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public async Task OneItemPerTerminal_IsPushedOnce_AndANewFactOnItReusesItsTopic()
    {
        Subscribe(DeviceId('a'));
        await Settled();

        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));
        // The daemon re-sends the same state (another tick, a reconnect): not news.
        Activity("p1", "needs-input");
        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(30));
        Assert.Single(_service.Requests);

        // A consent question on the same terminal: one more push, collapsed under the terminal's Topic.
        Frame("surface:changed", new { surface = new { id = "beagle-consent-7", ownerProcessId = "p1" } });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, _service.Requests.Count);
        Assert.Equal(_service.Requests[0].Headers["Topic"], _service.Requests[1].Headers["Topic"]);

        // Another terminal: its own Topic.
        Activity("p2", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(3, _service.Requests.Count);
        Assert.Equal(PushSender.TopicFor("p2"), _service.Requests[2].Headers["Topic"]);
    }

    [Fact]
    public async Task TheKinds_ComeFromTheDaemonsFacts()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();

        Activity("p1", "idle", outcome: new { at = 1765011600000L, said = "Done.", kind = "finished" });
        Frame("surface:changed", new { surface = new { id = "beagle-consent-1", ownerProcessId = "p2" } });
        Frame("post:changed", new { post = Post("q1", "p3", open: true) });
        Activity("p4", "working");   // nobody is needed
        Frame("surface:changed", new { surface = new { id = "agent-note", ownerProcessId = "p5" } });   // an agent's note: not a question
        await Advance(TimeSpan.FromSeconds(11));

        var kinds = _service.Requests.Select(r => phone.DecryptJson(r.Body))
            .ToDictionary(p => p.GetProperty("ref").GetString()!, p => p.GetProperty("kind").GetString());
        Assert.Equal(new Dictionary<string, string?> { ["term:p1"] = "turn-ended", ["term:p2"] = "consent", ["term:p3"] = "ask" }, kinds);
        Assert.All(_service.Requests.Select(r => phone.DecryptJson(r.Body)), p => Assert.Equal(3, p.GetProperty("count").GetInt32()));
    }

    [Fact]
    public async Task AtStart_EverythingThatNeedsYou_IsOneCatchUpPush()
    {
        var phone = Subscribe(DeviceId('a'));
        // The session server replays every terminal's activity to the new window.
        Activity("p1", "needs-input");
        Activity("p2", "needs-input");
        Activity("p3", "idle", outcome: new { at = 1L, kind = "finished" });
        Activity("p4", "working");
        await Advance(TimeSpan.FromSeconds(30));

        var r = Assert.Single(_service.Requests);
        var payload = phone.DecryptJson(r.Body);
        Assert.Equal("catch-up", payload.GetProperty("kind").GetString());
        Assert.Equal(3, payload.GetProperty("count").GetInt32());
        Assert.Equal(PushNotifier.CatchUpTopic, r.Headers["Topic"]);
    }

    [Fact]
    public async Task OnWake_TheReplayIsOneCatchUpPush_AndWhatWasAlreadyPushedIsNotRepeated()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Single(_service.Requests);

        // The computer slept for an hour: the clock jumped.
        _push.Notifier.CheckForWake(_time.GetUtcNow() + TimeSpan.FromHours(1));
        Assert.True(_push.Notifier.CatchingUp);
        Activity("p1", "needs-input");   // already pushed: not news
        Activity("p2", "needs-input");
        Activity("p3", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));

        Assert.Equal(2, _service.Requests.Count);
        var payload = phone.DecryptJson(_service.Requests[1].Body);
        Assert.Equal("catch-up", payload.GetProperty("kind").GetString());
        Assert.Equal(3, payload.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task ClearingOneOfTwoThings_DoesNotPushTheOtherAgain()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        Frame("post:changed", new { post = Post("q1", "p1", open: true) });
        Activity("p1", "needs-input", attention: new { ask = 7, cleared = false, ignored = false }, evidence: "Name?");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Single(_service.Requests);

        Frame("post:changed", new { post = Post("q1", "p1", open: false) });
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Single(_service.Requests);

        // Asked again, it is news.
        Frame("post:changed", new { post = Post("q1", "p1", open: true) });
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task APromptTypedAt_StaysTheSameNews_AcrossAHostDrop_AndWhenItsWordsChange()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        const string Box = "host:me@box:22";
        void Link(string state) => Frame("hosts:changed", new { hosts = new[] { new { sessionManagerId = Box, state } } });
        void Ask(long ask, string words) =>
            Activity("p1", "needs-input", host: Box, attention: new { ask, cleared = false, ignored = false }, evidence: words);
        Link("online");
        await Advance(TimeSpan.FromSeconds(11));
        Ask(7, "Name?");
        await Advance(TimeSpan.FromSeconds(11));
        Ask(8, "Name?");
        Link("offline");
        Link("online");
        Ask(8, "Name? · 1 shell running");
        await Advance(TimeSpan.FromSeconds(20));
        Link("offline");
        Link("online");
        Ask(9, "Name? · 1 shell running");
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Single(_service.Requests);

        Ask(10, "Overwrite it?");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal(2, _service.Requests.Count);
    }

    [Fact]
    public async Task AWaitThatEndedWhileItsHostWasAway_IsTakenOffThePhone()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        const string Box = "host:me@box:22";
        void Link(string state) => Frame("hosts:changed", new { hosts = new[] { new { sessionManagerId = Box, state } } });
        Link("online");
        await Advance(TimeSpan.FromSeconds(11));
        Activity("p1", "needs-input", host: Box);
        await Advance(TimeSpan.FromSeconds(11));
        Link("offline");
        Link("online");
        Activity("p1", "ready", host: Box);
        await Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(2, _service.Requests.Count);
        Assert.Equal(PushNotifier.ClearKind, phone.DecryptJson(_service.Requests[1].Body).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task ARemoteHost_ThatDropsAndReplays_DoesNotRenotify_AndItsNewItemsCatchUp()
    {
        var phone = Subscribe(DeviceId('a'));
        await Settled();
        const string Box = "host:me@box:22";
        Frame("hosts:changed", new { hosts = new[] { new { sessionManagerId = Box, state = "online" } } });
        await Advance(TimeSpan.FromSeconds(11));
        Activity("p9", "needs-input", host: Box);
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Equal("term:p9", phone.DecryptJson(Assert.Single(_service.Requests).Body).GetProperty("ref").GetString());

        Frame("hosts:changed", new { hosts = new[] { new { sessionManagerId = Box, state = "offline" } } });
        Assert.Equal(0, _push.Notifier.AttentionCount);   // nobody can answer what an offline host holds
        await Advance(TimeSpan.FromSeconds(30));
        Frame("hosts:changed", new { hosts = new[] { new { sessionManagerId = Box, state = "online" } } });
        Activity("p9", "needs-input", host: Box);    // the same question, replayed
        Activity("p10", "needs-input", host: Box);   // a new one
        await Advance(TimeSpan.FromSeconds(11));

        Assert.Equal(2, _service.Requests.Count);
        var second = phone.DecryptJson(_service.Requests[1].Body);
        Assert.Equal("needs-input", second.GetProperty("kind").GetString());   // one new item: pushed as itself
        Assert.Equal("term:p10", second.GetProperty("ref").GetString());
    }

    [Fact]
    public async Task TheTerminalsName_GoesOnlyToADeviceThatOptedIn()
    {
        var plain = Subscribe(DeviceId('a'));
        var named = Subscribe(DeviceId('b'), includeName: true);
        await Settled();

        Activity("p1", "needs-input", title: "Refactor the parser");
        await Advance(TimeSpan.FromSeconds(11));

        Assert.Equal(2, _service.Requests.Count);
        var byDevice = _service.Requests.ToDictionary(r => r.Uri.AbsolutePath.Split('/')[^1]);
        Assert.False(plain.DecryptJson(byDevice[DeviceId('a')].Body).TryGetProperty("name", out _));
        Assert.Equal("Refactor the parser", named.DecryptJson(byDevice[DeviceId('b')].Body).GetProperty("name").GetString());

        Assert.True(_push.SetIncludeName(DeviceId('a'), true));
        Assert.True(_store.GetWebPushSubscription(DeviceId('a'))!.IncludeName);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task ASubscriptionThePushServiceDropped_IsRemoved(HttpStatusCode status)
    {
        Subscribe(DeviceId('a'));
        await Settled();
        _service.Status = status;
        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));

        Assert.Single(_service.Requests);
        Assert.Null(_store.GetWebPushSubscription(DeviceId('a')));
        Assert.Empty(_store.ListWebPushSubscriptions());
    }

    [Fact]
    public async Task AnyOtherRefusal_KeepsTheSubscription_AndMarksItFailing_UntilASendLands()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        _service.Status = HttpStatusCode.TooManyRequests;
        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));
        var s = _store.GetWebPushSubscription(DeviceId('a'))!;
        Assert.Equal("failing", s.State);
        Assert.Equal(429, s.LastStatus);

        _service.Status = HttpStatusCode.Created;
        var (outcome, status) = await _push.Notifier.SendTestAsync(DeviceId('a'), CancellationToken.None);
        Assert.Equal(PushOutcome.Delivered, outcome);
        Assert.Equal(201, status);
        Assert.Equal("subscribed", _store.GetWebPushSubscription(DeviceId('a'))!.State);
    }

    [Fact]
    public async Task ARevokedOrExpiredDevice_LosesItsSubscription_AndIsNeverPushed()
    {
        Subscribe(DeviceId('a'));
        Subscribe(DeviceId('b'));
        await Settled();

        Assert.True(_store.RevokeWebDevice(DeviceId('a'), T0));
        Assert.Null(_store.GetWebPushSubscription(DeviceId('a')));
        using var stranger = new TestPushReceiver();
        Assert.Equal("unknown-device", _push.Subscribe(DeviceId('a'), "https://fcm.push.test/x", stranger.P256dh, stranger.AuthB64, false));
        Assert.Equal("unknown-device", _push.Subscribe(DeviceId('c'), "https://fcm.push.test/x", stranger.P256dh, stranger.AuthB64, false));

        // 'b' idles past the device expiry: the sweep revokes it and its subscription goes with it.
        _store.PruneWebDevices(T0 + SessionStore.WebDeviceIdleExpiry + TimeSpan.FromDays(1));
        Assert.Empty(_store.ListWebPushSubscriptions());

        Activity("p1", "needs-input");
        await Advance(TimeSpan.FromSeconds(11));
        Assert.Empty(_service.Requests);
    }

    [Fact]
    public void ASubscription_MustNameAKnownPushServiceOverHttps_AndRealKeys()
    {
        Assert.True(_store.AddWebDevice(new WebDevice(DeviceId('a'), "Phone", "{}", "ABCD-EFGH", ["observe"], T0, T0, null, null)));
        using var phone = new TestPushReceiver();
        Assert.Equal("bad-endpoint", _push.Subscribe(DeviceId('a'), "http://fcm.push.test/x", phone.P256dh, phone.AuthB64, false));
        Assert.Equal("bad-endpoint", _push.Subscribe(DeviceId('a'), "https://127.0.0.1/x", phone.P256dh, phone.AuthB64, false));
        Assert.Equal("bad-endpoint", _push.Subscribe(DeviceId('a'), "https://intranet.local/x", phone.P256dh, phone.AuthB64, false));
        Assert.Equal("bad-endpoint", _push.Subscribe(DeviceId('a'), "https://fcm.push.test:8443/x", phone.P256dh, phone.AuthB64, false));
        Assert.Equal("bad-endpoint", _push.Subscribe(DeviceId('a'), "https://evilpush.test/x", phone.P256dh, phone.AuthB64, false));
        Assert.Equal("bad-key", _push.Subscribe(DeviceId('a'), "https://fcm.push.test/x", phone.P256dh[..20], phone.AuthB64, false));
        Assert.Equal("bad-key", _push.Subscribe(DeviceId('a'), "https://fcm.push.test/x", phone.P256dh, Base64Url.Encode(new byte[8]), false));
        Assert.Null(_push.Subscribe(DeviceId('a'), "https://fcm.push.test/x", phone.P256dh, phone.AuthB64, false));

        Assert.True(PushEndpointPolicy.Default.Allows("https://fcm.googleapis.com/fcm/send/abc"));
        Assert.True(PushEndpointPolicy.Default.Allows("https://web.push.apple.com/QGx"));
        Assert.True(PushEndpointPolicy.Default.Allows("https://updates.push.services.mozilla.com/wpush/v2/x"));
        Assert.False(PushEndpointPolicy.Default.Allows("https://push.apple.com.evil.example/x"));
    }

    [Fact]
    public async Task ASubscriptionMadeUnderAnotherKey_IsStale_AndNotSentTo()
    {
        Subscribe(DeviceId('a'));
        await Settled();
        using var other = new WebPushService(_store, VapidKey.Create(), _time, _http, TestPolicy);
        Assert.Equal("none", JsonSerializer.SerializeToElement(other.Describe(DeviceId('a'))).GetProperty("state").GetString());
        var (outcome, _) = await other.Notifier.SendTestAsync(DeviceId('a'), CancellationToken.None);
        Assert.Equal(PushOutcome.Failed, outcome);
        Assert.Empty(_service.Requests);
    }

    private static object Post(string id, string? processId, bool open, string? readAt = null, string? snoozedUntil = null) => new
    {
        id,
        state = open ? "open" : "answered",
        dismissedAt = (string?)null,
        readAt,
        snoozedUntil,
        resolved = (object?)null,
        question = new { options = new[] { new { id = "y", label = "Yes" } } },
        answerable = open,
        from = new { processId, name = "Claude", agent = "claude" },
    };
}

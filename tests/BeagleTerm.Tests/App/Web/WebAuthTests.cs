using System.Security.Cryptography;
using System.Text.Json;
using BeagleTerm.Store;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Web;
using BeagleTerm.Web.Auth;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>A device key as a phone's WebCrypto makes one: P-256, raw r‖s signatures.</summary>
internal sealed class TestDevice : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public JsonElement Jwk
    {
        get
        {
            var p = _key.ExportParameters(false);
            return JsonSerializer.SerializeToElement(new { kty = "EC", crv = "P-256", x = Base64Url.Encode(p.Q.X), y = Base64Url.Encode(p.Q.Y) });
        }
    }

    public DeviceKey Key => DeviceKey.FromJwk(Jwk)!;

    public string Sign(string nonce, string origin) =>
        Base64Url.Encode(_key.SignData(DeviceKey.SessionMessage(nonce, origin), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    public void Dispose() => _key.Dispose();
}

/// <summary>
/// Answers the approval question with whatever the test says, when it says. An answer given before the question
/// is asked waits for it (the question is asked on a background task, so a test can get there first).
/// </summary>
internal sealed class FakeApprover : IDeviceApprover
{
    private readonly object _lock = new();
    private readonly Queue<string> _answers = new();
    private readonly Queue<TaskCompletionSource<string>> _waiting = new();
    public int Asked;
    public string? LastFingerprint;
    public string? LastLabel;
    public string? Fixed { get; init; }

    /// <summary>The Full terminal box the user ticks with an Allow.</summary>
    public bool FullTerminal { get; set; }

    /// <summary>The Approve box (consent cards with Face ID) the user ticks with an Allow.</summary>
    public bool Approve { get; set; }

    public async Task<DeviceApproval> AskAsync(string label, string fingerprint, CancellationToken ct)
    {
        Interlocked.Increment(ref Asked);
        LastLabel = label;
        LastFingerprint = fingerprint;
        Task<string> next;
        if (Fixed is not null) next = Task.FromResult(Fixed);
        else
            lock (_lock)
            {
                if (_answers.TryDequeue(out var early)) next = Task.FromResult(early);
                else
                {
                    var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiting.Enqueue(tcs);
                    next = tcs.Task.WaitAsync(ct);
                }
            }
        return new DeviceApproval(await next.ConfigureAwait(false), FullTerminal, Approve);
    }

    public void Answer(string outcome)
    {
        lock (_lock)
        {
            while (_waiting.TryDequeue(out var waiter))
                if (waiter.TrySetResult(outcome)) return;
            _answers.Enqueue(outcome);
        }
    }
}

public sealed class DeviceKeyTests
{
    // The P-256 base point: a key everyone can recompute. vitest holds device-auth.ts to the same vector.
    private const string GX = "axfR8uEsQkf4vOblY6RA8ncDfYEt6zOg9KE5RdiYwpY";
    private const string GY = "T-NC4v4af5uO5-tKfA-eFivOM1drMV7Oy7ZAaDe_UfU";

    private static JsonElement Jwk(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void TheFingerprint_IsTheRfc7638Thumbprint_InCrockford_AsTheBrowserComputesIt()
    {
        var key = DeviceKey.FromJwk(Jwk(new { kty = "EC", crv = "P-256", x = GX, y = GY, ext = true, key_ops = new[] { "verify" } }))!;
        Assert.Equal($$"""{"crv":"P-256","kty":"EC","x":"{{GX}}","y":"{{GY}}"}""", key.Canonical);
        Assert.Equal("RWEG-2W0F", key.Fingerprint);
        Assert.Equal(key.Canonical, DeviceKey.FromCanonical(key.Canonical)!.Canonical);
    }

    [Fact]
    public void AnythingButAValidP256PublicKey_IsRefused()
    {
        Assert.Null(DeviceKey.FromJwk(Jwk(new { kty = "RSA", crv = "P-256", x = GX, y = GY })));
        Assert.Null(DeviceKey.FromJwk(Jwk(new { kty = "EC", crv = "P-384", x = GX, y = GY })));
        Assert.Null(DeviceKey.FromJwk(Jwk(new { kty = "EC", crv = "P-256", x = GX, y = GY, d = GX })));   // a private key
        Assert.Null(DeviceKey.FromJwk(Jwk(new { kty = "EC", crv = "P-256", x = GX, y = GX })));          // off the curve
        Assert.Null(DeviceKey.FromJwk(Jwk(new { kty = "EC", crv = "P-256", x = "AAAA", y = GY })));
        Assert.Null(DeviceKey.FromJwk(Jwk("not an object")));
    }

    [Fact]
    public void ASignature_VerifiesOnlyForItsNonce_AndItsOrigin()
    {
        using var device = new TestDevice();
        var sig = Base64Url.Decode(device.Sign("n1", "https://a.ts.net:8443"));
        Assert.True(device.Key.Verify(DeviceKey.SessionMessage("n1", "https://a.ts.net:8443"), sig));
        Assert.False(device.Key.Verify(DeviceKey.SessionMessage("n2", "https://a.ts.net:8443"), sig));
        Assert.False(device.Key.Verify(DeviceKey.SessionMessage("n1", "https://evil.example"), sig));
        Assert.False(device.Key.Verify(DeviceKey.SessionMessage("n1", "https://a.ts.net:8443"), new byte[64]));
        Assert.False(device.Key.Verify(DeviceKey.SessionMessage("n1", "https://a.ts.net:8443"), null));
    }
}

public sealed class RateLimiterTests
{
    [Fact]
    public void TheLimit_HoldsPerKey_AndASlotReturnsWhenTheWindowPasses()
    {
        var time = new FakeTimeProvider();
        var limiter = new RateLimiter(5, TimeSpan.FromMinutes(1), time);
        for (var i = 0; i < 5; i++) Assert.True(limiter.TryTake("a", out _));
        Assert.False(limiter.TryTake("a", out var wait));
        Assert.InRange(wait, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryTake("b", out _));
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryTake("a", out _));
    }

    [Fact]
    public void ItsKeys_AreBounded_AndPruned()
    {
        var time = new FakeTimeProvider();
        var limiter = new RateLimiter(1, TimeSpan.FromMinutes(1), time);
        for (var i = 0; i < RateLimiter.MaxKeys; i++) Assert.True(limiter.TryTake("k" + i, out _));
        Assert.False(limiter.TryTake("one-more", out _));   // full: refused, not grown
        time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(limiter.TryTake("one-more", out _));
        limiter.Prune();
        Assert.Equal(1, limiter.KeyCount);
    }
}

public sealed class PairingTests : IDisposable
{
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task AnApprovedPairing_AddsTheDevice_WithObserveAndRespondOnly_AndUsesTheCode()
    {
        var approver = new FakeApprover { Fixed = "allowed" };
        var pairing = new Pairing(_store, approver, _time);
        using var device = new TestDevice();
        var (code, _) = pairing.CreateCode()!.Value;

        var start = pairing.Start(code, device.Key, "  Andy's\u0007 iPhone ", "a:1");
        Assert.Equal(201, start.Status);
        Assert.Equal(device.Key.Fingerprint, start.Fingerprint);
        await pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);

        var state = pairing.Status(start.PairingId)!.Value;
        Assert.Equal("approved", state.State);
        Assert.Equal(device.Key.Fingerprint, approver.LastFingerprint);
        var row = _store.GetWebDevice(state.DeviceId!)!;
        Assert.Equal(["observe", "respond"], row.Scopes);
        Assert.Equal(device.Key.Canonical, row.PublicKeyJwk);
        Assert.DoesNotContain('\u0007', row.Label);

        // The code worked once.
        using var other = new TestDevice();
        Assert.Equal(403, pairing.Start(code, other.Key, "Other", "a:2").Status);
    }

    [Fact]
    public async Task FullTerminal_TickedWithTheAllow_AddsTheTerminalScope_AndNothingElse()
    {
        var pairing = new Pairing(_store, new FakeApprover { Fixed = "allowed", FullTerminal = true }, _time);
        using var device = new TestDevice();
        var start = pairing.Start(pairing.CreateCode()!.Value.Code, device.Key, "Phone", "a:1");
        await pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        var state = pairing.Status(start.PairingId)!.Value;
        Assert.Equal(["observe", "respond", "terminal"], _store.GetWebDevice(state.DeviceId!)!.Scopes);

        // The device row is the record: turned off at the computer, the scope goes.
        Assert.True(_store.SetWebDeviceScopes(state.DeviceId!, ["observe", "respond"]));
        Assert.Equal(["observe", "respond"], _store.GetWebDevice(state.DeviceId!)!.Scopes);
        Assert.False(_store.SetWebDeviceScopes("no-such-device", ["observe"]));
    }

    [Theory]
    [InlineData("denied", "denied")]
    [InlineData("no-answer", "expired")]
    [InlineData("busy", "denied")]
    public async Task ARefusedOrUnansweredPairing_AddsNothing(string outcome, string state)
    {
        var pairing = new Pairing(_store, new FakeApprover { Fixed = outcome }, _time);
        using var device = new TestDevice();
        var start = pairing.Start(pairing.CreateCode()!.Value.Code, device.Key, "Phone", "a:1");
        await pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(state, pairing.Status(start.PairingId)!.Value.State);
        Assert.Empty(_store.ListWebDevices());
    }

    [Fact]
    public void AWrongCode_IsBadCode_AndAMalformedRequest_IsBadRequest()
    {
        var pairing = new Pairing(_store, new FakeApprover { Fixed = "allowed" }, _time);
        using var device = new TestDevice();
        pairing.CreateCode();
        Assert.Equal(403, pairing.Start(new string('0', 26), device.Key, "Phone", "a:1").Status);
        Assert.Equal(403, pairing.Start("NOT-THE-SHAPE", device.Key, "Phone", "a:1").Status);
        Assert.Equal(400, pairing.Start(null, device.Key, "Phone", "a:1").Status);
        Assert.Equal(400, pairing.Start(new string('0', 26), null, "Phone", "a:1").Status);
        Assert.Equal(400, pairing.Start(new string('0', 26), device.Key, "   ", "a:1").Status);
    }

    [Fact]
    public void Pairing_IsRateLimited_FivePerMinutePerPeer()
    {
        var pairing = new Pairing(_store, new FakeApprover { Fixed = "allowed" }, _time);
        using var device = new TestDevice();
        for (var i = 0; i < 5; i++) Assert.Equal(403, pairing.Start(new string('0', 26), device.Key, "Phone", "f:1.2.3.4").Status);
        var limited = pairing.Start(new string('0', 26), device.Key, "Phone", "f:1.2.3.4");
        Assert.Equal(429, limited.Status);
        Assert.True(limited.RetryAfter > TimeSpan.Zero);
        Assert.Equal(403, pairing.Start(new string('0', 26), device.Key, "Phone", "f:5.6.7.8").Status);
    }

    [Fact]
    public async Task ACodeBeingAnswered_IsBusy_AndCodesAreBoundedAndExpire()
    {
        var approver = new FakeApprover();   // never answers on its own
        var pairing = new Pairing(_store, approver, _time);
        using var a = new TestDevice();
        using var b = new TestDevice();
        var code = pairing.CreateCode()!.Value.Code;
        Assert.Equal(201, pairing.Start(code, a.Key, "A", "a:1").Status);
        Assert.Equal(409, pairing.Start(code, b.Key, "B", "a:2").Status);
        approver.Answer("denied");
        await pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);

        for (var i = pairing.CodeCount; i < Pairing.MaxCodes; i++) Assert.NotNull(pairing.CreateCode());
        Assert.Null(pairing.CreateCode());
        _time.Advance(Pairing.CodeLifetime + TimeSpan.FromSeconds(1));
        pairing.Sweep();
        Assert.Equal(0, pairing.CodeCount);
    }

    [Fact]
    public async Task AtTheDeviceCap_PairingIsRefusedBeforeAskingAnyone()
    {
        for (var i = 0; i < SessionStore.MaxActiveWebDevices; i++)
            _store.AddWebDevice(new WebDevice("d" + i, "x", "{}", "AAAA-AAAA", ["observe"], DateTime.UtcNow, DateTime.UtcNow, null, null));
        var approver = new FakeApprover { Fixed = "allowed" };
        var pairing = new Pairing(_store, approver, _time);
        using var device = new TestDevice();
        Assert.Equal(503, pairing.Start(pairing.CreateCode()!.Value.Code, device.Key, "Phone", "a:1").Status);
        await pairing.WhenSettled().WaitAsync(TestTimeouts.Hang);
        Assert.Equal(0, approver.Asked);
    }
}

public sealed class DeviceSessionsTests : IDisposable
{
    private const string Origin = "https://mybox.tail1234.ts.net:8443";
    private readonly SessionStore _store = TempStore.Create();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));
    private readonly TestDevice _device = new();
    private readonly string _id = "d_" + new string('a', 26);

    public DeviceSessionsTests()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        _store.AddWebDevice(new WebDevice(_id, "Phone", _device.Key.Canonical, _device.Key.Fingerprint, ["observe", "respond"], now, now, null, null));
    }

    public void Dispose()
    {
        _device.Dispose();
        _store.Dispose();
    }

    private string SignIn(DeviceSessions sessions)
    {
        var nonce = sessions.Challenge(_id).Value!;
        var r = sessions.SignIn(_id, nonce, _device.Sign(nonce, Origin), Origin);
        Assert.Equal(200, r.Status);
        return r.Value!;
    }

    [Fact]
    public void ASignedNonce_BecomesA12HourSession_AndTheNonceIsSingleUse()
    {
        var sessions = new DeviceSessions(_store, _time);
        var nonce = sessions.Challenge(_id).Value!;
        var sig = _device.Sign(nonce, Origin);
        var ok = sessions.SignIn(_id, nonce, sig, Origin);
        Assert.Equal(200, ok.Status);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromHours(12), ok.ExpiresAt);
        Assert.Equal(401, sessions.SignIn(_id, nonce, sig, Origin).Status);   // replay

        var session = sessions.Validate(ok.Value)!;
        Assert.Equal(_id, session.DeviceId);
        _time.Advance(TimeSpan.FromHours(12));
        Assert.Null(sessions.Validate(ok.Value));
    }

    [Fact]
    public void ASignatureForAnotherOrigin_OrAnotherKey_IsRefused_AndBurnsTheNonce()
    {
        var sessions = new DeviceSessions(_store, _time);
        var nonce = sessions.Challenge(_id).Value!;
        Assert.Equal("bad-signature", sessions.SignIn(_id, nonce, _device.Sign(nonce, "https://evil.example"), Origin).Error);
        Assert.Equal("bad-nonce", sessions.SignIn(_id, nonce, _device.Sign(nonce, Origin), Origin).Error);

        using var stranger = new TestDevice();
        var n2 = sessions.Challenge(_id).Value!;
        Assert.Equal("bad-signature", sessions.SignIn(_id, n2, stranger.Sign(n2, Origin), Origin).Error);
        _time.Advance(DeviceSessions.NonceLifetime + TimeSpan.FromSeconds(1));
        var n3 = sessions.Challenge(_id).Value!;
        _time.Advance(DeviceSessions.NonceLifetime + TimeSpan.FromSeconds(1));
        Assert.Equal("bad-nonce", sessions.SignIn(_id, n3, _device.Sign(n3, Origin), Origin).Error);
    }

    [Fact]
    public void ARevokedDevice_LosesItsSessions_AndCannotBeChallenged()
    {
        var sessions = new DeviceSessions(_store, _time);
        var token = SignIn(sessions);
        _store.RevokeWebDevice(_id, _time.GetUtcNow().UtcDateTime);
        Assert.Null(sessions.Validate(token));
        Assert.Equal(401, sessions.Challenge(_id).Status);
        Assert.Equal(400, sessions.Challenge("../etc").Status);
    }

    [Fact]
    public void Challenges_AreRateLimited_ThirtyPerMinutePerDevice_AndNoncesAreBounded()
    {
        var sessions = new DeviceSessions(_store, _time);
        for (var i = 0; i < 30; i++) Assert.Equal(200, sessions.Challenge(_id).Status);
        Assert.Equal(429, sessions.Challenge(_id).Status);
        Assert.Equal(DeviceSessions.MaxNoncesPerDevice, sessions.NonceCount);
    }

    [Fact]
    public void SessionsPerDevice_AreBounded_TheOldestGoesFirst_AndEndForgetsOne()
    {
        var sessions = new DeviceSessions(_store, _time);
        var tokens = new List<string>();
        for (var i = 0; i < DeviceSessions.MaxSessionsPerDevice + 2; i++)
        {
            tokens.Add(SignIn(sessions));
            _time.Advance(TimeSpan.FromSeconds(3));
        }
        Assert.Equal(DeviceSessions.MaxSessionsPerDevice, sessions.SessionCount);
        Assert.Null(sessions.Validate(tokens[0]));
        Assert.NotNull(sessions.Validate(tokens[^1]));
        sessions.End(tokens[^1]);
        Assert.Null(sessions.Validate(tokens[^1]));
    }
}

public sealed class DeviceGateTests
{
    private static readonly string[] Phone = [DeviceGate.Observe, DeviceGate.Respond];
    private static JsonElement P(object o) => JsonSerializer.SerializeToElement(o);

    [Theory]
    [InlineData("surface:list")]
    [InlineData("notice:list")]
    [InlineData("desktop:list")]
    [InlineData("process:listActivity")]
    [InlineData("process:messages")]
    [InlineData("notice:answer")]
    [InlineData("post:answer")]
    [InlineData("project:answerPrompt")]
    [InlineData("screen:watch")]
    [InlineData("screen:unwatch")]
    [InlineData("screen:input")]
    [InlineData("screen:resume")]
    [InlineData("msg:send")]
    [InlineData("delivery:give")]
    [InlineData("delivery:takeBack")]
    [InlineData("delivery:given")]
    public void WhatThePhoneNeeds_IsAllowed(string type) => Assert.Null(DeviceGate.Refuse(Phone, type, P(new { })));

    // "Never" (DESIGN.md): secrets, SSH credentials, file.*, settings, plugins, spawn, desktop shutdown,
    // server replace, layout writes — and in W3, typing into a terminal.
    [Theory]
    [InlineData("secret:list")]
    [InlineData("secret:put")]
    [InlineData("auth:response")]
    [InlineData("file:read")]
    [InlineData("file:write")]
    [InlineData("settings:set")]
    [InlineData("plugin:run")]
    [InlineData("process:spawn")]
    [InlineData("process:input")]
    [InlineData("process:take-unread")]
    [InlineData("process:run-command")]
    [InlineData("savedScreens:get")]
    [InlineData("savedScreens:set")]
    [InlineData("process:typing")]
    [InlineData("sm:exec")]
    [InlineData("desktop:shutdown")]
    [InlineData("desktop:addProcess")]
    [InlineData("connection:replaceServer")]
    [InlineData("webdevice:answer")]
    [InlineData("remote:pairCode")]
    [InlineData("delivery:accept")]
    [InlineData("delivery.courier")]
    [InlineData("delivery.pending")]
    [InlineData("delivery.accept")]
    [InlineData("delivery.claim")]
    [InlineData("delivery.settle")]
    [InlineData("delivery.give")]
    [InlineData("delivery:cancelDevice")]
    [InlineData("msg.relay")]
    public void TheNeverList_IsRefused_EvenForEveryScope(string type)
    {
        string[] all = [DeviceGate.Observe, DeviceGate.Respond, DeviceGate.Approve, DeviceGate.Terminal, DeviceGate.Agents];
        Assert.NotNull(DeviceGate.Refuse(all, type, P(new { })));
        Assert.False(WebHost.Gate.Allows(type));
    }

    /// <summary>
    /// W5: observe watches a terminal; respond types into an agent's (the daemon holds it there); typing into a
    /// plain shell is its own type, and only the Full terminal scope sends it.
    /// </summary>
    [Fact]
    public void TerminalViews_AreObserve_AgentInputIsRespond_ShellInputIsFullTerminal()
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], "screen:watch", P(new { })));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "screen:input", P(new { })));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "msg:send", P(new { })));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "screen:resume", P(new { })));
        Assert.Equal("scope", DeviceGate.Refuse(Phone, "screen:inputAny", P(new { })));
        Assert.Null(DeviceGate.Refuse([.. Phone, DeviceGate.Terminal], "screen:inputAny", P(new { })));
        Assert.True(DeviceGate.MaySend("screen:event"));
        Assert.True(DeviceGate.MaySend("screen:input:error"));
        Assert.True(DeviceGate.MaySend("msg:send:result"));
    }

    /// <summary>
    /// A console prompt (Read-Host, PromptForChoice, -Confirm): reading what it asks is observe's, answering it is typing
    /// into that shell, so Full terminal's. A secret one is refused on the socket by the session server and answered only
    /// over /api/prompt with a fresh assertion (WebApprovalsApiTests).
    /// </summary>
    [Fact]
    public void AConsolePrompt_IsReadWithObserve_AndAnsweredOnlyWithFullTerminal()
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], "prompt:get", P(new { promptId = "p" })));
        Assert.Equal("scope", DeviceGate.Refuse(Phone, "prompt:answer", P(new { promptId = "p", values = new { name = "x" } })));
        Assert.Equal("scope", DeviceGate.Refuse([.. Phone, DeviceGate.Approve], "prompt:answer", P(new { promptId = "p" })));
        Assert.Null(DeviceGate.Refuse([.. Phone, DeviceGate.Terminal], "prompt:answer", P(new { promptId = "p", cancel = true })));
        Assert.True(DeviceGate.MaySend("prompt:get:result"));
        Assert.True(DeviceGate.MaySend("prompt:answer:error"));
    }

    /// <summary>Removing a device takes back what it gave for hosts that are away: until the daemon has taken it, and also for one removed with no web host running.</summary>
    [Fact]
    public async Task ARemovedDevice_HasWhatItGaveTakenBack_UntilTheDaemonTookIt()
    {
        using var store = TempStore.Create();
        var now = DateTime.UtcNow;
        foreach (var id in new[] { "kept", "removed-before", "removed-now" })
            Assert.True(store.AddWebDevice(new WebDevice(id, id, "{}", "fp-" + id, [DeviceGate.Observe], now, now, null, null)));
        Assert.True(store.RevokeWebDevice("removed-before", now));
        using var auth = new WebAuth(store, new FakeApprover());
        var asked = new List<string>();
        var reached = false;
        auth.CancelGiven = id => { asked.Add(id); return Task.FromResult(reached); };
        Assert.True(auth.Revoke("removed-now").Revoked);
        Assert.Single(asked);
        reached = true;
        asked.Clear();
        auth.Sweep();
        Assert.Equal(["removed-before", "removed-now"], asked.Order());
        asked.Clear();
        auth.Sweep();
        Assert.Empty(asked);
        await auth.CancelGivenAsync();
        Assert.Empty(asked);
    }

    [Fact]
    public void ObserveAlone_CannotAnswer()
    {
        Assert.Null(DeviceGate.Refuse([DeviceGate.Observe], "surface:list", P(new { })));
        Assert.Equal("scope", DeviceGate.Refuse([DeviceGate.Observe], "notice:answer", P(new { })));
    }

    [Fact]
    public void ADaemonQuestion_ConsentOrOveruse_CannotBeActedOnFromThePhone_ButCanBeDismissed()
    {
        Assert.Equal("approve", DeviceGate.Refuse(Phone, "surface:action", P(new { id = "beagle-consent-12" })));
        Assert.Equal("approve", DeviceGate.Refuse(Phone, "surface:action", P(new { id = "beagle-overuse-3" })));
        Assert.Equal("approve", DeviceGate.Refuse(Phone, "surface:action", P(new { })));
        Assert.Null(DeviceGate.Refuse(Phone, "surface:action", P(new { id = "agent-plan-7" })));
        Assert.Null(DeviceGate.Refuse(Phone, "surface:dismiss", P(new { id = "beagle-consent-12" })));
        // The approve scope answers a consent card only over /api/consent with a verified assertion — never a frame.
        Assert.Equal("approve", DeviceGate.Refuse([.. Phone, DeviceGate.Approve], "surface:action", P(new { id = "beagle-consent-12" })));
        Assert.Equal("approve", DeviceGate.Refuse([.. Phone, DeviceGate.Approve, DeviceGate.Terminal], "surface:action", P(new { id = "beagle-overuse-3" })));
    }

    [Fact]
    public void AddOns_AreReadByAnyPhone_SwitchedByOneThatMayStartPrograms_AndNeverAddedOrRemoved()
    {
        Assert.Null(DeviceGate.Refuse(Phone, "addon:hooked", P(new { })));
        Assert.NotNull(DeviceGate.Refuse(Phone, "addon:switch", P(new { id = "program:x", on = true })));
        foreach (var scope in new[] { DeviceGate.Agents, DeviceGate.Terminal })
            Assert.Null(DeviceGate.Refuse([.. Phone, scope], "addon:switch", P(new { id = "program:x", on = true })));
        string[] every = [.. DeviceGate.Scopes.Keys];
        foreach (var type in new[] { "addon:add", "addon:remove", "addon:enable", "addon:disable", "addon:offers" })
            Assert.NotNull(DeviceGate.Refuse(every, type, P(new { name = "x" })));
        Assert.True(DeviceGate.IsPrivateReply("addon:hooked:result"));
    }

    [Fact]
    public void Services_AreReadByAnyPhone_StartedAndStoppedByOneThatMayStartPrograms_AndNeverAddedOrRemoved()
    {
        Assert.Null(DeviceGate.Refuse(Phone, "service:list", P(new { })));
        foreach (var type in new[] { "service:start", "service:stop", "service:restart" })
        {
            Assert.NotNull(DeviceGate.Refuse(Phone, type, P(new { name = "x" })));
            foreach (var scope in new[] { DeviceGate.Agents, DeviceGate.Terminal })
                Assert.Null(DeviceGate.Refuse([.. Phone, scope], type, P(new { name = "x" })));
        }
        string[] every = [.. DeviceGate.Scopes.Keys];
        foreach (var type in new[] { "service:add", "service:remove", "service:attach" })
            Assert.NotNull(DeviceGate.Refuse(every, type, P(new { name = "x" })));
        Assert.True(DeviceGate.IsPrivateReply("service:list:result"));
    }

    [Fact]
    public void TheRoutersGate_IsExactlyTheUnionOfTheScopes()
    {
        var union = DeviceGate.Scopes.Values.SelectMany(s => s).ToHashSet();
        Assert.Equal(union.OrderBy(t => t), WebHost.Gate.AllowedTypes!.OrderBy(t => t));
        Assert.Empty(DeviceGate.Scopes[DeviceGate.Approve]);
        Assert.Equal(["addon:switch", "process:spawnInProject", "prompt:answer", "screen:inputAny", "service:restart", "service:start", "service:stop", "shell:list"], DeviceGate.Scopes[DeviceGate.Terminal].Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("auth:request", false)]
    [InlineData("secret:consentRequested", false)]
    [InlineData("dialog:open", false)]
    [InlineData("webdevice:changed", false)]
    [InlineData("remote:status:result", false)]
    [InlineData("process:output", false)]
    [InlineData("sm:output", false)]
    [InlineData("filetree:event", false)]
    [InlineData("secret:list:result", false)]
    [InlineData("process:spawned", false)]
    [InlineData("post:list:result", true)]
    [InlineData("post:answer:error", true)]
    [InlineData("process:listActivity:result", true)]
    [InlineData("desktop:listed", true)]
    [InlineData("error", true)]
    [InlineData("rpc:progress", true)]
    [InlineData("surface:changed", true)]
    [InlineData("process:activity", true)]
    [InlineData("process:exited", true)]
    [InlineData("sm:daemon-stopped", true)]
    [InlineData("sm:connected", false)]
    [InlineData("post:changed", true)]
    [InlineData("notice:removed", true)]
    public void OnlyRepliesToWhatADeviceMayAsk_AndTheListedPushes_AreSent(string type, bool sent) => Assert.Equal(sent, DeviceGate.MaySend(type));

    [Theory]
    [InlineData("""{"type":"notice:list","payload":{}}""", "notice:list")]
    [InlineData("""{ "type" : "a:b" , "payload":1}""", "a:b")]
    [InlineData("""{"payload":{},"type":"late:type"}""", "late:type")]
    [InlineData("""{"payload":{}}""", null)]
    [InlineData("not json", null)]
    public void TheTypeOfAFrame_IsRead(string json, string? type) => Assert.Equal(type, DeviceGate.TypeOf(json));
}

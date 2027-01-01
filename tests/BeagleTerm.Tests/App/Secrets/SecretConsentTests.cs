using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Secrets;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App.Secrets;

/// <summary>
/// Consent (SPEC §6.2): what the broker lends a host, and what it asks, for secrets that reach the
/// host only through <c>hosts:*</c>.
/// </summary>
public sealed class SecretConsentTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string Host = "buildhost3";

    private static WslTransportConfig Config(string distro = Host) => new() { Distro = distro };

    [Fact]
    public async Task ExplicitScopes_AreLentWithoutAQuestion()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false);
        var asker = new ScriptedAsker();
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        var host = new RecordingHost();

        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);

        Assert.Equal(["NAMED"], host.LastLentNames());
        Assert.Empty(asker.Asked);
    }

    [Fact]
    public async Task WildcardOnly_IsWithheldAndAskedOnce_ExplicitOnesStillGo()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false).With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.NotNow);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        var host = new RecordingHost();

        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        Assert.Equal(["NAMED"], host.LastLentNames());
        var (key, names) = Assert.Single(asker.Asked);
        Assert.Equal(Host, key);
        Assert.Equal(["WILD"], names);
    }

    [Fact]
    public async Task NotNow_LendsNothing_AndAsksAgainOnTheNextConnect()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.NotNow, SecretConsentAnswer.NotNow);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);

        var first = new RecordingHost();
        broker.OnBridgeConnected(first, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);
        Assert.Empty(first.LastLentNames());

        var reconnect = new RecordingHost();
        broker.OnBridgeConnected(reconnect, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        Assert.Empty(reconnect.LastLentNames());
        Assert.Equal(2, asker.Asked.Count);
        Assert.Empty(vault.Updates);
    }

    [Fact]
    public async Task Deny_IsRemembered_NoSecondQuestion()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.Deny);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);

        broker.OnBridgeConnected(new RecordingHost(), Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        var reconnect = new RecordingHost();
        broker.OnBridgeConnected(reconnect, Config());
        await broker.LastLend.WaitAsync(Bound);

        Assert.Empty(reconnect.LastLentNames());
        Assert.Single(asker.Asked);
        Assert.Empty(vault.Updates);

        // Another host was not denied.
        broker.OnBridgeConnected(new RecordingHost(), Config("other"));
        await broker.LastLend.WaitAsync(Bound);
        Assert.Equal(2, asker.Asked.Count);
    }

    [Fact]
    public async Task AllowOnce_LendsOverThisConnectionOnly_PolicyUnchanged()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.AllowOnce, SecretConsentAnswer.NotNow);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        var host = new RecordingHost();

        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);
        Assert.Equal(["WILD"], host.LastLentNames());

        // A renewal of the same connection keeps lending it without asking.
        await broker.RefreshAllAsync().WaitAsync(Bound);
        Assert.Equal(["WILD"], host.LastLentNames());
        Assert.Single(asker.Asked);
        Assert.Empty(vault.Updates);

        // A reconnect is a new connection: asked again.
        var reconnect = new RecordingHost();
        broker.OnBridgeConnected(reconnect, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);
        Assert.Empty(reconnect.LastLentNames());
        Assert.Equal(2, asker.Asked.Count);
    }

    [Fact]
    public async Task AllowHost_AddsAHostScope_KeepingTheOthers()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true, scopes: ["hosts:*", "local"]);
        var asker = new ScriptedAsker(SecretConsentAnswer.AllowHost);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        var host = new RecordingHost();

        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        var (name, scopes) = Assert.Single(vault.Updates);
        Assert.Equal("WILD", name);
        Assert.Equal(["hosts:*", "local", "host:" + Host], scopes);
        // The fake vault now reports it as explicit, and the re-lend sent it.
        await broker.LastLend.WaitAsync(Bound);
        Assert.Equal(["WILD"], host.LastLentNames());
        Assert.Single(asker.Asked);
    }

    [Fact]
    public async Task NoAsker_IsNotNow()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault));
        var host = new RecordingHost();

        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);

        Assert.Empty(host.LastLentNames());
    }

    // --- What stays held back after the question is gone ---

    [Fact]
    public async Task AnUnansweredQuestion_StaysKnown_AndAskingAgainCanBeAnswered()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false).With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.NotNow, SecretConsentAnswer.AllowHost);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        IReadOnlyList<SecretWaiting> told = [];
        broker.WaitingChanged = w => told = w;
        var host = new RecordingHost();

        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        var waiting = Assert.Single(broker.Waiting);
        Assert.Equal((Host, "WILD", false), (waiting.ConnectionKey, waiting.Name, waiting.Denied));
        Assert.Equal(broker.Waiting, told);

        Assert.True(await broker.AskAgainAsync(Host, "WILD").WaitAsync(Bound));
        await broker.LastConsent.WaitAsync(Bound);

        Assert.Equal(2, asker.Asked.Count);
        Assert.Equal(["NAMED", "WILD"], host.LastLentNames());
        Assert.Empty(broker.Waiting);
        Assert.Empty(told);
    }

    [Fact]
    public async Task ADeniedSecret_IsListedAsDenied_AndAskedAboutOnlyWhenNamed()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.Deny, SecretConsentAnswer.AllowOnce);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        IReadOnlyList<SecretWaiting> told = [];
        broker.WaitingChanged = w => told = w;
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);
        Assert.True(Assert.Single(told).Denied);

        await broker.AskAgainAsync(Host, null).WaitAsync(Bound);
        Assert.Single(asker.Asked);
        Assert.Empty(host.LastLentNames());

        await broker.AskAgainAsync(Host, "WILD").WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);
        Assert.Equal(["WILD"], host.LastLentNames());
        Assert.Empty(told);
    }

    [Fact]
    public async Task AHostThatWentAway_WaitsForNothing_AndCannotBeAskedAbout()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var asker = new ScriptedAsker();
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        host.Travelling = _ => throw new IOException("the connection ended");
        Assert.False(await broker.AskAgainAsync(Host, "WILD").WaitAsync(Bound));

        Assert.Empty(broker.Waiting);
        Assert.Single(asker.Asked);
    }

    [Fact]
    public async Task AConnectionThatEnds_TakesItsListWithIt_WithoutALend()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new ScriptedAsker());
        IReadOnlyList<SecretWaiting> told = [];
        broker.WaitingChanged = w => told = w;
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);
        Assert.Single(told);

        host.Close();

        Assert.Empty(told);
        Assert.Equal(0, broker.HostCount);
    }

    [Fact]
    public async Task AskingAgainThatFails_KeepsTheRefusal()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var asker = new ScriptedAsker(SecretConsentAnswer.Deny);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        broker.OnBridgeConnected(new RecordingHost(), Config());
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);

        vault.Travelling = _ => throw new IOException("the vault's daemon is away");
        Assert.False(await broker.AskAgainAsync(Host, "WILD").WaitAsync(Bound));
        Assert.True(Assert.Single(broker.Waiting).Denied);

        vault.Travelling = null;
        await broker.RefreshAllAsync().WaitAsync(Bound);
        Assert.Single(asker.Asked);
    }

    /// <summary>
    /// The answer is given and its re-lend is still on its way to a slow host: the next question is asked, once, and the
    /// first one's end does not make room for a second dialog beside it.
    /// </summary>
    [Fact]
    public async Task ASecondQuestion_IsAskedWhileTheFirstAnswerIsStillBeingLent_AndOnlyOnce()
    {
        var vault = new FakeVault().With("FIRST", byWildcard: true);
        var open = new TaskCompletionSource<SecretConsentAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new ConcurrentQueue<(string Key, string Names)>();
        var asker = new FuncAsker((key, names) =>
        {
            asked.Enqueue((key, string.Join(",", names)));
            return key != Host ? Task.FromResult(SecretConsentAnswer.NotNow)
                : names.Contains("FIRST") ? Task.FromResult(SecretConsentAnswer.AllowHost)
                : open.Task;
        });
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        var other = new RecordingHost();
        broker.OnBridgeConnected(other, Config("slowhost"));
        await broker.LastLend.WaitAsync(Bound);
        await broker.LastConsent.WaitAsync(Bound);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        other.Travelling = _ => slow.Task;
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        var firstAnswer = broker.LastConsent;
        Assert.True(SpinWait.SpinUntil(() => host.LendCount >= 2, Bound), "the answer was not lent");
        Assert.False(firstAnswer.IsCompleted);

        vault.With("SECOND", byWildcard: true);
        broker.OnBridgeConnected(new RecordingHost(), Config());
        await broker.LastLend.WaitAsync(Bound);
        Assert.Contains((Host, "SECOND"), asked);

        slow.SetResult();
        await firstAnswer.WaitAsync(Bound);
        await broker.RefreshAllAsync().WaitAsync(Bound);
        Assert.Single(asked, a => a == (Host, "SECOND"));
    }

    [Fact]
    public async Task EachQuestion_HasItsOwnName_AndARenewalWithoutOneKeepsIt()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        var open = new TaskCompletionSource<SecretConsentAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asker = new HeldAsker(open.Task);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), asker);
        broker.OnBridgeConnected(new RecordingHost(), Config());
        await broker.LastLend.WaitAsync(Bound);
        var first = Assert.Single(broker.Waiting);

        await broker.RefreshAllAsync().WaitAsync(Bound);
        Assert.Equal(first, Assert.Single(broker.Waiting));

        open.SetResult(SecretConsentAnswer.NotNow);
        await broker.LastConsent.WaitAsync(Bound);
        await broker.AskAgainAsync(Host, "WILD").WaitAsync(Bound);
        var second = Assert.Single(broker.Waiting);
        Assert.NotEqual(first.Ask, second.Ask);
        Assert.Equal(first.Since, second.Since);
    }

    /// <summary>A reconnect leaves the old connection behind; its end must not take the new one's list with it.</summary>
    [Fact]
    public async Task AnOldConnectionsEnd_KeepsWhatTheNewOneWaitsFor()
    {
        var vault = new FakeVault().With("WILD", byWildcard: true);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new ScriptedAsker());
        var old = new RecordingHost();
        broker.OnBridgeConnected(old, Config());
        await broker.LastLend.WaitAsync(Bound);
        broker.OnBridgeConnected(new RecordingHost(), Config());
        await broker.LastLend.WaitAsync(Bound);

        old.Travelling = _ => throw new IOException("the connection ended");
        await broker.RefreshAllAsync().WaitAsync(Bound);

        Assert.Equal(1, broker.HostCount);
        Assert.Equal("WILD", Assert.Single(broker.Waiting).Name);
    }

    /// <summary><c>bctl secret delivery on-request</c> on this computer: the hosts follow at once, not at the 4-hour renewal.</summary>
    [Fact]
    public async Task AVaultChangedElsewhere_IsLentToEveryHostAgain()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new ScriptedAsker());
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);

        vault.Without("NAMED");
        vault.Raise("secret.vaultChanged");
        await broker.LastLend.WaitAsync(Bound);

        Assert.Equal(2, host.LendCount);
        Assert.Empty(host.LastLentNames());
    }

    /// <summary>The computer's own daemon restarts while a host is lent to: the host is not the one that went away.</summary>
    [Fact]
    public async Task AVaultThatDoesNotAnswer_KeepsItsHosts_AndTheyFollowWhenItIsBack()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new ScriptedAsker());
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);

        vault.Travelling = _ => throw new IOException("the vault's daemon is away");
        await broker.RefreshAllAsync().WaitAsync(Bound);
        Assert.Equal(1, broker.HostCount);

        vault.Travelling = null;
        vault.Without("NAMED");
        await broker.RefreshAllAsync().WaitAsync(Bound);
        Assert.Empty(host.LastLentNames());
    }

    /// <summary>The new vault's first caller may be one host's own lend; what changed meanwhile was announced to nobody.</summary>
    [Fact]
    public async Task AReplacedVault_FirstSeenByOneHostsLend_ReachesTheOtherHostsToo()
    {
        ISessionBridge vault = new FakeVault().With("NAMED", byWildcard: false);
        using var broker = new SecretBroker(_ => Task.FromResult(vault), new ScriptedAsker());
        var first = new RecordingHost();
        broker.OnBridgeConnected(first, Config());
        await broker.LastLend.WaitAsync(Bound);

        vault = new FakeVault();
        broker.OnBridgeConnected(new RecordingHost(), Config("other"));
        await broker.LastLend.WaitAsync(Bound);

        Assert.True(SpinWait.SpinUntil(() => first.LendCount == 2, Bound), "the first host was not told");
        Assert.Empty(first.LastLentNames());
    }

    [Fact]
    public async Task AHostThatDoesNotAnswer_IsForgotten()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new ScriptedAsker());
        var host = new RecordingHost { Travelling = _ => throw new IOException("the connection ended") };
        broker.OnBridgeConnected(host, Config());
        await broker.LastLend.WaitAsync(Bound);

        Assert.Equal(0, broker.HostCount);
    }

    /// <summary>Two lends at once: the host ends with the one read last, not the one that travelled longest.</summary>
    [Fact]
    public async Task ALendReadBeforeAChange_NeverArrivesAfterTheOneReadBehindIt()
    {
        var vault = new FakeVault().With("NAMED", byWildcard: false);
        var slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = 0;
        vault.Travelling = m => m == "secret.leasesFor" && Interlocked.Increment(ref read) == 1 ? slow.Task : Task.CompletedTask;
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new ScriptedAsker());
        var host = new RecordingHost();
        broker.OnBridgeConnected(host, Config());
        var first = broker.LastLend;

        vault.Without("NAMED");
        var second = broker.RefreshAllAsync();
        slow.SetResult();
        await Task.WhenAll(first, second).WaitAsync(Bound);

        Assert.Empty(host.LastLentNames());
    }

    // --- The dialog's service ---

    [Fact]
    public async Task Service_AnswerMatchesTheCorrelationId_AndClosesTheQuestion()
    {
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var service = new SecretConsentService((t, p) => sent.Enqueue((t, JsonSerializer.SerializeToElement(p))));

        var ask = service.AskAsync(Host, ["WILD"], CancellationToken.None);
        var request = Assert.Single(sent, m => m.Type == "secret:consentRequested").Payload;
        Assert.Equal(Host, request.GetProperty("connectionKey").GetString());
        Assert.Equal("WILD", request.GetProperty("names")[0].GetString());
        var id = request.GetProperty("correlationId").GetString();

        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = "someone-else", answer = "deny" }));
        Assert.False(ask.IsCompleted);
        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = id, answer = "allow-once" }));

        Assert.Equal(SecretConsentAnswer.AllowOnce, await ask.WaitAsync(Bound));
        Assert.Contains(sent, m => m.Type == "secret:consentClosed" && m.Payload.GetProperty("correlationId").GetString() == id);
        Assert.Equal(0, service.PendingCount);
    }

    [Fact]
    public async Task Service_AStoreQuestion_SaysSo_AndTakesOnlyItsOwnAnswers()
    {
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var service = new SecretConsentService((t, p) => sent.Enqueue((t, JsonSerializer.SerializeToElement(p))));

        var ask = service.AskStoreAsync(Host, ["B2_KEY"], ["B2_KEY"], CancellationToken.None);
        var request = Assert.Single(sent, m => m.Type == "secret:consentRequested").Payload;
        Assert.Equal("store", request.GetProperty("kind").GetString());
        Assert.Equal("B2_KEY", request.GetProperty("replacing")[0].GetString());
        var id = request.GetProperty("correlationId").GetString();

        // A lend answer to a store question is no answer at all.
        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = id, answer = "allow-host" }));
        Assert.Equal(SecretConsentAnswer.NotNow, await ask.WaitAsync(Bound));

        var store = service.AskStoreAsync(Host, ["B2_KEY"], [], CancellationToken.None);
        var id2 = sent.Last(m => m.Type == "secret:consentRequested").Payload.GetProperty("correlationId").GetString();
        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = id2, answer = "store" }));
        Assert.Equal(SecretConsentAnswer.Store, await store.WaitAsync(Bound));

        var lend = service.AskAsync(Host, ["WILD"], CancellationToken.None);
        var id3 = sent.Last(m => m.Type == "secret:consentRequested").Payload.GetProperty("correlationId").GetString();
        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = id3, answer = "store" }));
        Assert.Equal(SecretConsentAnswer.NotNow, await lend.WaitAsync(Bound));
    }

    [Theory]
    [InlineData("change", SecretConsentAnswer.Change)]
    [InlineData("deny", SecretConsentAnswer.Deny)]
    [InlineData("store", SecretConsentAnswer.NotNow)]
    [InlineData("allow-host", SecretConsentAnswer.NotNow)]
    public async Task Service_ADeliveryQuestion_SaysWhatItWouldBecome_AndTakesOnlyItsOwnAnswers(string said, object means)
    {
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var service = new SecretConsentService((t, p) => sent.Enqueue((t, JsonSerializer.SerializeToElement(p))));

        var ask = service.AskDeliveryAsync(Host, ["A_KEY", "B_KEY"], "on-request", CancellationToken.None);
        var request = Assert.Single(sent, m => m.Type == "secret:consentRequested").Payload;
        Assert.Equal("delivery", request.GetProperty("kind").GetString());
        Assert.Equal("on-request", request.GetProperty("delivery").GetString());
        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = request.GetProperty("correlationId").GetString(), answer = said }));
        Assert.Equal((SecretConsentAnswer)means, await ask.WaitAsync(Bound));
    }

    [Theory]
    [InlineData("store", "store", SecretConsentAnswer.Store)]
    [InlineData("store", "change", SecretConsentAnswer.NotNow)]
    [InlineData("hook", "change", SecretConsentAnswer.Change)]
    [InlineData("hook", "store", SecretConsentAnswer.NotNow)]
    [InlineData("hook", "deny", SecretConsentAnswer.Deny)]
    [InlineData("delivery", "change", SecretConsentAnswer.Change)]
    [InlineData("folder", "change", SecretConsentAnswer.Change)]
    [InlineData("restore", "change", SecretConsentAnswer.Change)]
    [InlineData("restore", "store", SecretConsentAnswer.NotNow)]
    public async Task Service_ATerminalsQuestion_CarriesWhatItWouldDo_AndTakesOnlyItsOwnAnswers(string kind, string said, object means)
    {
        var sent = new ConcurrentQueue<(string Type, JsonElement Payload)>();
        var service = new SecretConsentService((t, p) => sent.Enqueue((t, JsonSerializer.SerializeToElement(p))));

        var ask = service.AskTerminalAsync(new SecretTerminalQuestion(kind, "t-1", ["A_KEY"], [], [new SecretToStore("A_KEY", [], ["local", "hosts:*"], "auto", "for backups")],
            "auto", "upload.sh", 90, "/work/new", "/work/old", AdoptsRecoveryKey: true), CancellationToken.None);
        var request = Assert.Single(sent, m => m.Type == "secret:consentRequested").Payload;
        Assert.Equal(kind, request.GetProperty("kind").GetString());
        var terminal = request.GetProperty("terminal");
        Assert.Equal(("t-1", "upload.sh", 90),
            (terminal.GetProperty("processId").GetString(), terminal.GetProperty("command").GetString(), terminal.GetProperty("timeoutSeconds").GetInt32()));
        Assert.Equal(("/work/new", "/work/old", true), (terminal.GetProperty("folder").GetString(), terminal.GetProperty("currentFolder").GetString(),
            terminal.GetProperty("adoptsRecoveryKey").GetBoolean()));
        Assert.Equal("hosts:*", terminal.GetProperty("stores")[0].GetProperty("scopes")[1].GetString());
        Assert.Equal(("auto", "for backups"), (terminal.GetProperty("stores")[0].GetProperty("delivery").GetString(),
            terminal.GetProperty("stores")[0].GetProperty("description").GetString()));
        service.HandleAnswer(JsonSerializer.SerializeToElement(new { correlationId = request.GetProperty("correlationId").GetString(), answer = said }));
        Assert.Equal((SecretConsentAnswer)means, await ask.WaitAsync(Bound));
    }

    /// <summary>
    /// This computer's session server is heard for its terminals' questions as soon as the window is connected to it, with no tab
    /// on it. Another host's link brings no such question.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ATerminalOnThisComputer_IsHeard_WithNoTabOnIt(bool here)
    {
        var vault = new FakeVault();
        var asked = new TaskCompletionSource<SecretTerminalQuestion>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var broker = new SecretBroker(_ => Task.FromResult<ISessionBridge>(vault), new TerminalAsker(asked));
        TransportConfig linked = here ? new LocalTransportConfig() : Config();
        new HostLinks(new SessionTransportRegistry(), new MessageSender(new SilentPage(), new JsonSerializerOptions()), broker.OnHostLinked)
            .Linked(linked, vault);

        vault.Raise("secret.hookRequested", new { storeId = "s1", processId = "t-1", command = "upload.sh", secrets = Array.Empty<string>(), timeoutSeconds = 90 });

        if (here) Assert.Equal("upload.sh", (await asked.Task.WaitAsync(Bound)).Command);
        else Assert.False(asked.Task.IsCompleted);
    }

    [Fact]
    public async Task Service_Unanswered_IsNotNow_NeverDeny()
    {
        var time = new FakeTimeProvider();
        var sent = new ConcurrentQueue<string>();
        var service = new SecretConsentService((t, _) => sent.Enqueue(t), TimeSpan.FromMinutes(3), time);

        var ask = service.AskAsync(Host, ["WILD"], CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(3));

        Assert.Equal(SecretConsentAnswer.NotNow, await ask.WaitAsync(Bound));
        Assert.Contains("secret:consentClosed", sent);
    }

    [Fact]
    public void Service_ReplaysOpenQuestions_AndParsesUnknownAnswersAsNotNow()
    {
        var sent = new ConcurrentQueue<string>();
        var service = new SecretConsentService((t, _) => sent.Enqueue(t));
        _ = service.AskAsync(Host, ["WILD"], CancellationToken.None);
        service.ReplayPending();
        Assert.Equal(2, sent.Count(t => t == "secret:consentRequested"));

        Assert.Equal(SecretConsentAnswer.NotNow, SecretConsentService.Parse("whatever"));
        Assert.Equal(SecretConsentAnswer.NotNow, SecretConsentService.Parse(null));
        Assert.Equal(SecretConsentAnswer.AllowHost, SecretConsentService.Parse("allow-host"));
        Assert.Equal(SecretConsentAnswer.Deny, SecretConsentService.Parse("deny"));
    }

    // --- Fakes ---

    private sealed class ScriptedAsker(params SecretConsentAnswer[] answers) : ISecretConsentAsker
    {
        private readonly Queue<SecretConsentAnswer> _answers = new(answers);
        public List<(string Key, IReadOnlyList<string> Names)> Asked { get; } = [];
        public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct)
        {
            lock (Asked) Asked.Add((connectionKey, names));
            return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : SecretConsentAnswer.NotNow);
        }
    }

    private sealed class FuncAsker(Func<string, IReadOnlyList<string>, Task<SecretConsentAnswer>> ask) : ISecretConsentAsker
    {
        public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct) => ask(connectionKey, names);
    }

    /// <summary>A question that stays on screen until the test answers it.</summary>
    private sealed class SilentPage : IMessageTransport
    {
        public event Action<string>? MessageReceived { add { } remove { } }
        public void Send(string message) { }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private sealed class TerminalAsker(TaskCompletionSource<SecretTerminalQuestion> asked) : ISecretConsentAsker
    {
        public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct) => Task.FromResult(SecretConsentAnswer.NotNow);
        public Task<SecretConsentAnswer> AskTerminalAsync(SecretTerminalQuestion question, CancellationToken ct)
        {
            asked.TrySetResult(question);
            return Task.FromResult(SecretConsentAnswer.NotNow);
        }
    }

    private sealed class HeldAsker(Task<SecretConsentAnswer> answer) : ISecretConsentAsker
    {
        public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct) => answer;
    }

    /// <summary>The local daemon's vault: leasesFor, list, update. A host scope makes a lease explicit.</summary>
    private sealed class FakeVault : StubBridge
    {
        private readonly List<(string Name, bool ByWildcard, List<string> Scopes)> _secrets = [];
        public List<(string Name, List<string> Scopes)> Updates { get; } = [];

        public FakeVault With(string name, bool byWildcard, List<string>? scopes = null)
        {
            _secrets.Add((name, byWildcard, scopes ?? (byWildcard ? ["hosts:*"] : ["host:" + Host])));
            return this;
        }

        public void Without(string name) => _secrets.RemoveAll(s => s.Name == name);

        protected override object? Answer(string method, JsonElement p)
        {
            switch (method)
            {
                case "secret.leasesFor":
                    var key = p.GetProperty("connectionKey").GetString();
                    return new
                    {
                        leases = _secrets.Select(s =>
                        {
                            var wildcard = s.ByWildcard && !s.Scopes.Contains("host:" + key);
                            return wildcard
                                ? (object)new { name = s.Name, envName = s.Name, value = "v-" + s.Name, delivery = "auto", byWildcard = true }
                                : new { name = s.Name, envName = s.Name, value = "v-" + s.Name, delivery = "auto" };
                        }).ToList(),
                    };
                case "secret.list":
                    return new { secrets = _secrets.Select(s => new { name = s.Name, scopes = s.Scopes }).ToList() };
                case "secret.update":
                    var name = p.GetProperty("name").GetString()!;
                    var scopes = p.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()!).ToList();
                    lock (Updates) Updates.Add((name, scopes));
                    var i = _secrets.FindIndex(s => s.Name == name);
                    _secrets[i] = (name, _secrets[i].ByWildcard, scopes);
                    return new { };
                default:
                    return null;
            }
        }
    }

    /// <summary>A remote daemon: records each secret.lease.</summary>
    private sealed class RecordingHost : StubBridge
    {
        private readonly ConcurrentQueue<JsonElement> _lent = new();
        public int LendCount => _lent.Count;
        public IReadOnlyList<string> LastLentNames() =>
            _lent.LastOrDefault() is { ValueKind: JsonValueKind.Object } last
                ? last.GetProperty("leases").EnumerateArray().Select(l => l.GetProperty("name").GetString()!).ToList()
                : [];
        protected override object? Answer(string method, JsonElement p)
        {
            if (method != "secret.lease") return null;
            Assert.True(p.GetProperty("replace").GetBoolean());
            _lent.Enqueue(p.Clone());
            return new { held = 0 };
        }
    }

    private abstract class StubBridge : ISessionBridge
    {
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived;
        public void Raise(string method, object? args = null) => NotificationReceived?.Invoke(this,
            new WorkspaceNotificationEventArgs(method, args is null ? null : JsonSerializer.SerializeToElement(args)));
        /// <summary>How long an answer, already given, takes to arrive.</summary>
        public Func<string, Task>? Travelling;
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }
        public event EventHandler? Closed;
        public void Close() => Closed?.Invoke(this, EventArgs.Empty);
        protected abstract object? Answer(string method, JsonElement p);
        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            var answer = Answer(method, JsonSerializer.SerializeToElement(@params ?? new { }));
            if (Travelling is { } travelling) await travelling(method);
            return answer is null
                ? new JsonRpcResponse(1L, null, new JsonRpcError(-32601, "Method not found"))
                : new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(answer), null);
        }
        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}

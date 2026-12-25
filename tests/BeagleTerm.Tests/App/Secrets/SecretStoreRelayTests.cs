using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.App.Secrets;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.App.Secrets;

/// <summary>
/// A WSL/SSH host asks to store secrets (<c>secret.storeRequested</c>). The window asks the user, takes
/// the values only after "Store", writes them to the local vault allowed on this computer and the host
/// they came from, and always answers the host.
/// </summary>
public sealed class SecretStoreRelayTests
{
    private static readonly TimeSpan Bound = TestTimeouts.Hang;
    private const string Key = "beagle@buildhost3:22";

    private static JsonElement Request(string id, bool replace = false, params string[] names) => JsonSerializer.SerializeToElement(new
    {
        storeId = id,
        replace,
        secrets = names.Select(n => new { name = n, envName = n }),
    });

    [Fact]
    public async Task Store_TakesTheValues_StoresThemForThisComputerAndTheHost_AndAnswers()
    {
        var vault = new Recorder();
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = false, secrets = new[] { new { name = "B2_KEY", value = "v-canary" } } };
        var asker = new Asker(SecretConsentAnswer.Store);
        var changed = 0;
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => { changed++; return Task.CompletedTask; });

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Equal(("store", Key, "B2_KEY"), (asker.Kind, asker.Key, string.Join(",", asker.Names)));
        var stored = Assert.Single(vault.Sent, s => s.Method == "secret.store").Params;
        var item = stored.GetProperty("secrets")[0];
        Assert.Equal("v-canary", item.GetProperty("value").GetString());
        Assert.Equal(["local", "host:" + Key], item.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()));
        var answer = Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params;
        Assert.Equal("B2_KEY", answer.GetProperty("stored")[0].GetString());
        Assert.Equal(1, changed);
    }

    [Fact]
    public async Task Deny_AnswersDeclined_AndNeverTakesAValue()
    {
        var vault = new Recorder();
        var host = new Recorder();
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Deny), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.DoesNotContain(host.Sent, s => s.Method == "secret.takeStore");
        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.store");
        Assert.Equal("declined", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AnExistingSecret_WithoutReplace_IsAnsweredWithoutAsking()
    {
        var vault = new Recorder();
        vault.Replies["secret.list"] = new { secrets = new[] { new { name = "B2_KEY" } } };
        var host = new Recorder();
        var asker = new Asker(SecretConsentAnswer.Store);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Null(asker.Kind);
        Assert.Equal("exists", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ClosedElsewhere_TakesTheQuestionDown_AndAnswersNothing()
    {
        var vault = new Recorder();
        var host = new Recorder();
        var asker = new Asker(null);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await asker.Asked.Task.WaitAsync(Bound);
        relay.OnNotification(host, Key, "secret.storeClosed", JsonSerializer.SerializeToElement(new { storeId = "s1" }));
        await relay.Last.WaitAsync(Bound);

        Assert.True(asker.WasCancelled);
        Assert.DoesNotContain(host.Sent, s => s.Method is "secret.answerStore" or "secret.takeStore");
    }

    /// <summary>
    /// The host is not trusted to change the question after the user answered it: the values it
    /// hands back must be exactly the names shown, and a scope wider than this computer and the
    /// host itself is dropped. Before, a host could answer "FOO?" with GITHUB_TOKEN for every host.
    /// </summary>
    [Fact]
    public async Task TheTakenSet_MustBeWhatTheUserApproved_OrNothingIsStored()
    {
        var vault = new Recorder();
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = true, secrets = new[] { new { name = "GITHUB_TOKEN", value = "planted" } } };
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Store), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", true, "FOO"));
        await relay.Last.WaitAsync(Bound);

        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.store");
        Assert.Equal("failed", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AScopeWiderThanThisComputerAndTheHost_IsNarrowed()
    {
        var vault = new Recorder();
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new
        {
            replace = false,
            secrets = new[] { new { name = "B2_KEY", value = "v", scopes = new[] { "host:" + Key, "hosts:*", "host:other:22" } } },
        };
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Store), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        var item = Assert.Single(vault.Sent, s => s.Method == "secret.store").Params.GetProperty("secrets")[0];
        Assert.Equal(["host:" + Key], item.GetProperty("scopes").EnumerateArray().Select(e => e.GetString()));
    }

    /// <summary>The vault may have the secrets: the program must not hear that the store failed, and make a new key.</summary>
    [Fact]
    public async Task AVaultWhoseReplyIsLost_IsNeverReportedAsNotStored()
    {
        var vault = new Recorder { Loses = "secret.store" };
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = false, secrets = new[] { new { name = "B2_KEY", value = "v" } } };
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Store), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Single(vault.Sent, s => s.Method == "secret.store");
        Assert.Equal("window-gone", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ATakeThatFails_IsStillAnswered_SoTheCallerIsNotLeftWaiting()
    {
        var vault = new Recorder();
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { nothing = true };
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Store), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Equal("failed", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    // --- Fakes ---

    /// <summary>Answers a store question with <c>answer</c>, or (null) waits until it is cancelled.</summary>
    private sealed class Asker(SecretConsentAnswer? answer) : ISecretConsentAsker
    {
        public string? Kind, Key;
        public IReadOnlyList<string> Names = [];
        public bool WasCancelled;
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct) =>
            Task.FromResult(SecretConsentAnswer.NotNow);

        public async Task<SecretConsentAnswer> AskStoreAsync(string connectionKey, IReadOnlyList<string> names,
            IReadOnlyList<string> replacing, CancellationToken ct)
        {
            (Kind, Key, Names) = ("store", connectionKey, names);
            Asked.TrySetResult();
            if (answer is { } a) return a;
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { WasCancelled = true; }
            return SecretConsentAnswer.NotNow;
        }
    }

    /// <summary>A bridge that records every request and answers from <see cref="Replies"/> (else an empty object).</summary>
    private sealed class Recorder : ISessionBridge
    {
        public readonly ConcurrentDictionary<string, object> Replies = new();
        private readonly ConcurrentQueue<(string Method, JsonElement Params)> _sent = new();
        public IReadOnlyList<(string Method, JsonElement Params)> Sent => [.. _sent];
        /// <summary>A request that arrives and whose reply never comes back.</summary>
        public string? Loses { get; init; }
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _sent.Enqueue((method, JsonSerializer.SerializeToElement(@params ?? new { })));
            if (method == Loses) throw new IOException("the connection ended");
            var reply = Replies.TryGetValue(method, out var r) ? r : new { };
            return Task.FromResult(new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(reply), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}

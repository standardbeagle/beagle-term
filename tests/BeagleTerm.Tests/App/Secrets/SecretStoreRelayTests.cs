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
        vault.Lists = forHost => new { forHost, secrets = new[] { new { name = "B2_KEY" } } };
        var host = new Recorder();
        var asker = new Asker(SecretConsentAnswer.Store);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Null(asker.Kind);
        Assert.Equal("exists", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    /// <summary>A host is told only about secrets it may use: about any other the user is asked, and sees what would be replaced.</summary>
    [Theory]
    [InlineData(SecretConsentAnswer.Store, null)]
    [InlineData(SecretConsentAnswer.Deny, "declined")]
    public async Task AHost_IsToldOnlyAboutSecretsItMayUse(object said, string? reason)
    {
        var vault = new Recorder { Lists = forHost => new { forHost, secrets = forHost is null ? new[] { new { name = "B2_KEY" } } : [] } };
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = false, secrets = new[] { new { name = "B2_KEY", value = "v" } } };
        var asker = new Asker((SecretConsentAnswer)said);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Equal("store", asker.Kind);
        Assert.Equal(["B2_KEY"], asker.Replacing);
        var answer = Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params;
        if (reason is not null)
        {
            Assert.Equal(reason, answer.GetProperty("reason").GetString());
            Assert.False(answer.TryGetProperty("names", out _));
            Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.store");
            return;
        }
        Assert.True(Assert.Single(vault.Sent, s => s.Method == "secret.store").Params.GetProperty("replace").GetBoolean());
        Assert.Equal("B2_KEY", answer.GetProperty("stored")[0].GetString());
        Assert.Equal(0, answer.GetProperty("replaced").GetArrayLength());
    }

    /// <summary>What the dialog did not name is not replaced, though it came into the vault while the question was open.</summary>
    [Fact]
    public async Task TheVaultIsToldWhichSecretsTheUserSawReplaced()
    {
        var vault = new Recorder { Lists = forHost => new { forHost, secrets = new[] { new { name = "B2_KEY" } } } };
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = true, secrets = new[] { new { name = "B2_KEY", value = "v" }, new { name = "NEW_KEY", value = "w" } } };
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Store), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", true, "B2_KEY", "NEW_KEY"));
        await relay.Last.WaitAsync(Bound);

        var store = Assert.Single(vault.Sent, s => s.Method == "secret.store").Params;
        Assert.Equal(["B2_KEY"], store.GetProperty("mayReplace").EnumerateArray().Select(n => n.GetString()));
    }

    /// <summary>An older vault doesn't know which names the dialog showed, so the window looks again before it stores.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatCameIntoTheVaultMeanwhile_OrAVaultThatDoesNotSay_StoresNothing(bool answers)
    {
        var asked = 0;
        var vault = new Recorder
        {
            // The dialog's two lists hold B2_KEY only; by the time the user pressed Store the other one is there too.
            Lists = forHost => ++asked <= 2 ? new { forHost, secrets = new[] { new { name = "B2_KEY" } } }
                : answers ? (object)new { forHost, secrets = new[] { new { name = "B2_KEY" }, new { name = "NEW_KEY" } } } : new { },
        };
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = true, secrets = new[] { new { name = "B2_KEY", value = "v" }, new { name = "NEW_KEY", value = "w" } } };
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Store), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", true, "B2_KEY", "NEW_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.store");
        Assert.Equal("failed", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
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

    // --- Delivery changes (bctl secret delivery) ---

    private static JsonElement Delivery(string id, string delivery, params string[] names) =>
        JsonSerializer.SerializeToElement(new { storeId = id, names, delivery });

    /// <summary>What the vault says it may give this host; the session server leaves the others out (SecretDeliveryRpcTests).</summary>
    private static Recorder VaultWith(params (string Name, string Delivery)[] secrets)
    {
        var vault = new Recorder();
        vault.Replies["secret.list"] = new { forHost = Key, secrets = secrets.Select(s => new { name = s.Name, delivery = s.Delivery }) };
        return vault;
    }

    [Fact]
    public async Task Delivery_AsksAboutWhatWouldChange_AndChangesExactlyThat()
    {
        var vault = VaultWith(("A_KEY", "auto"), ("B_KEY", "on-request"));
        var host = new Recorder();
        // What the host hands back is not what is acted on.
        host.Replies["secret.takeStore"] = new { names = new[] { "OTHER" }, delivery = "auto" };
        var asker = new Asker(SecretConsentAnswer.Change);
        var changed = 0;
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () =>
        {
            changed++;
            // Lent before it is reported: a terminal opened on the answer has the new state.
            Assert.DoesNotContain(host.Sent, s => s.Method == "secret.answerStore");
            return Task.CompletedTask;
        });

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", "on-request", "A_KEY", "B_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Equal(Key, Assert.Single(vault.Sent, s => s.Method == "secret.list").Params.GetProperty("forHost").GetString());

        Assert.Equal(("delivery:on-request", Key, "A_KEY"), (asker.Kind, asker.Key, string.Join(",", asker.Names)));
        var sent = Assert.Single(vault.Sent, s => s.Method == "secret.setDelivery").Params;
        Assert.Equal(["A_KEY"], sent.GetProperty("names").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal("on-request", sent.GetProperty("delivery").GetString());
        Assert.Equal(Key, sent.GetProperty("forHost").GetString());
        var answer = Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params;
        Assert.Equal("A_KEY", answer.GetProperty("changed")[0].GetString());
        Assert.Equal("B_KEY", answer.GetProperty("unchanged")[0].GetString());
        Assert.Equal(1, changed);
    }

    [Theory]
    [InlineData(SecretConsentAnswer.Deny, "declined")]
    [InlineData(SecretConsentAnswer.NotNow, "dismissed")]
    public async Task Delivery_NotApproved_ChangesNothing(object said, string reason)
    {
        var vault = VaultWith(("A_KEY", "auto"));
        var host = new Recorder();
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker((SecretConsentAnswer)said), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", "on-request", "A_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.setDelivery");
        Assert.Equal(reason, Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("on-request", "GONE", "not-found")]
    [InlineData("whenever", "A_KEY", "failed")]
    public async Task Delivery_ThatCannotBeDone_IsAnsweredWithoutAsking(string delivery, string name, string reason)
    {
        var vault = VaultWith(("A_KEY", "auto"));
        var host = new Recorder();
        var asker = new Asker(SecretConsentAnswer.Change);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", delivery, name));
        await relay.Last.WaitAsync(Bound);

        Assert.Null(asker.Kind);
        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.setDelivery");
        Assert.Equal(reason, Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    /// <summary>Nothing would change here, but the host may have a window of another computer: said, never taken.</summary>
    [Fact]
    public async Task Delivery_AsItWasAlready_IsSaidWithoutTakingTheRequest()
    {
        var vault = VaultWith(("A_KEY", "on-request"));
        var host = new Recorder();
        var asker = new Asker(SecretConsentAnswer.Change);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", "on-request", "A_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Null(asker.Kind);
        Assert.DoesNotContain(host.Sent, s => s.Method == "secret.takeStore");
        var answer = Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params;
        Assert.Equal("unchanged", answer.GetProperty("reason").GetString());
        Assert.Equal("A_KEY", answer.GetProperty("unchanged")[0].GetString());
    }

    /// <summary>A host is told only about secrets it may use: the vault has to say that its list is that host's.</summary>
    [Fact]
    public async Task Delivery_NeedsTheListOfThisHost()
    {
        var vault = new Recorder();
        vault.Replies["secret.list"] = new { secrets = new[] { new { name = "A_KEY", delivery = "auto" } } };
        var host = new Recorder();
        var asker = new Asker(SecretConsentAnswer.Change);
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", "on-request", "A_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Null(asker.Kind);
        Assert.Equal("failed", Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    /// <summary>"Failed" means that nothing changed. When the vault was told and did not say so, the caller has to check.</summary>
    [Theory]
    [InlineData(-32602, "failed")]
    [InlineData(-32603, "window-gone")]
    [InlineData(0, "window-gone")]
    public async Task Delivery_TheVaultDidNotConfirm_IsFailedOnlyWhenItRefused(int code, string reason)
    {
        var vault = VaultWith(("A_KEY", "auto"));
        if (code == 0) vault.Loses = "secret.setDelivery";
        else vault.Errors["secret.setDelivery"] = code;
        var host = new Recorder();
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Change), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", "on-request", "A_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.Equal(reason, Assert.Single(host.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Delivery_ApprovedAfterTheCallerGaveUp_ChangesNothing()
    {
        var vault = VaultWith(("A_KEY", "auto"));
        var host = new Recorder();
        host.Refused.Add("secret.takeStore");
        var relay = new SecretStoreRelay(_ => Task.FromResult<ISessionBridge>(vault), new Asker(SecretConsentAnswer.Change), () => Task.CompletedTask);

        relay.OnNotification(host, Key, "secret.deliveryRequested", Delivery("d1", "on-request", "A_KEY"));
        await relay.Last.WaitAsync(Bound);

        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.setDelivery");
    }

    // --- This computer's own session server: a terminal here asks ---

    private static JsonElement Terminals(object question) => JsonSerializer.SerializeToElement(question);
    private static SecretStoreRelay Relay(Recorder vault, Asker asker) =>
        new(_ => Task.FromResult<ISessionBridge>(vault), asker, () => Task.CompletedTask);

    [Fact]
    public async Task ATerminalsStore_ShowsEachSecretAsItWouldBe_AndStoresExactlyThat()
    {
        var vault = new Recorder { Lists = _ => new { secrets = new[] { new { name = "HELD", aliases = new[] { "H" }, delivery = "on-request",
            description = "for backups", scopes = new[] { "local", "host:" + Key } } } } };
        vault.Replies["secret.takeStore"] = new
        {
            replace = true,
            secrets = new object[]
            {
                // What the vault hands out for the request is stored where the dialog said, not where this says.
                new { name = "WIDE", value = "v-canary", aliases = new[] { "OTHER" }, delivery = "auto-agents", description = "other", scopes = new[] { "local", "hosts:*", "host:elsewhere" } },
                new { name = "PLAIN", value = "v2" }, new { name = "HELD", value = "v3" },
            },
        };
        var asker = new Asker(SecretConsentAnswer.Store);
        var relay = Relay(vault, asker);

        relay.OnNotification(vault, "local", "secret.storeRequested", Terminals(new
        {
            storeId = "s1", replace = true, processId = "t-1",
            secrets = new object[] { new { name = "WIDE", aliases = new[] { "W" }, scopes = new[] { "local", "hosts:*" } }, new { name = "PLAIN" }, new { name = "HELD" } },
        }), ownVault: true);
        await relay.Last.WaitAsync(Bound);

        var question = asker.Terminal!;
        Assert.Equal(("store", "t-1", "HELD"), (question.Kind, question.ProcessId, string.Join(",", question.Replacing!)));
        string[] expected = ["WIDE|local,hosts:*|W|auto|", "PLAIN|local||auto|", $"HELD|local,host:{Key}|H|on-request|for backups"];
        Assert.Equal(expected, question.Stores!.Select(s =>
            $"{s.Name}|{string.Join(',', s.Scopes)}|{string.Join(',', s.Aliases)}|{s.Delivery}|{s.Description}"));
        var stored = Assert.Single(vault.Sent, s => s.Method == "secret.store").Params.GetProperty("secrets").EnumerateArray();
        static string List(JsonElement s, string field) => string.Join(',', s.GetProperty(field).EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(expected, stored.Select(s => $"{s.GetProperty("name").GetString()}|{List(s, "scopes")}|{List(s, "aliases")}|"
            + $"{s.GetProperty("delivery").GetString()}|{s.GetProperty("description").GetString()}"));
        Assert.Equal(3, Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("stored").GetArrayLength());
        Assert.All(vault.Sent.Where(s => s.Method == "secret.list"), s => Assert.Equal(JsonValueKind.Null, s.Params.GetProperty("forHost").ValueKind));
    }

    [Fact]
    public async Task ATerminalsStore_IsNoQuestion_WhenTheVaultDoesNotSayWhatItHolds()
    {
        var vault = new Recorder { Lists = _ => new { } };
        var asker = new Asker(SecretConsentAnswer.Store);
        var relay = Relay(vault, asker);
        relay.OnNotification(vault, "local", "secret.storeRequested",
            Terminals(new { storeId = "s1", secrets = new[] { new { name = "A_KEY" } } }), ownVault: true);
        await relay.Last.WaitAsync(Bound);
        Assert.Null(asker.Terminal);
        Assert.Equal("failed", Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    /// <summary>What the dialog showed is stored only on the secret it was shown for: a change made in Settings meanwhile stays.</summary>
    [Theory]
    [InlineData("HELD", "auto", "local", "H", "d", "t1", true)]
    [InlineData("HELD", "on-request", "local", "H", "d", "t1", false)]
    [InlineData("HELD", "auto", "hosts:*", "H", "d", "t1", false)]
    [InlineData("HELD", "auto", "local", "OTHER", "d", "t1", false)]
    [InlineData("HELD", "auto", "local", "H", "other", "t1", false)]
    [InlineData("HELD", "auto", "local", "H", "d", "t2", false)] // a new value
    [InlineData("ANOTHER", "auto", "local", "H", "d", "t1", false)] // deleted
    public async Task ATerminalsStore_OverASecretChangedMeanwhile_StoresNothing(string name, string delivery, string scope, string alias,
        string description, string updatedAt, bool stores)
    {
        var asked = 0;
        var vault = new Recorder
        {
            Lists = _ => ++asked == 1
                ? new { secrets = new[] { new { name = "HELD", delivery = "auto", scopes = new[] { "local" }, aliases = new[] { "H" }, description = "d", updatedAt = "t1" } } }
                : new { secrets = new[] { new { name, delivery, scopes = new[] { scope }, aliases = new[] { alias }, description, updatedAt } } },
        };
        vault.Replies["secret.takeStore"] = new { replace = true, secrets = new[] { new { name = "HELD", value = "v" } } };
        var asker = new Asker(SecretConsentAnswer.Store);
        var relay = Relay(vault, asker);

        relay.OnNotification(vault, "local", "secret.storeRequested",
            Terminals(new { storeId = "s1", replace = true, secrets = new[] { new { name = "HELD" } } }), ownVault: true);
        await relay.Last.WaitAsync(Bound);

        Assert.NotNull(asker.Terminal);
        Assert.Equal(stores, vault.Sent.Any(s => s.Method == "secret.store"));
        var answer = Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params;
        if (!stores) Assert.Equal("failed", answer.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task ATerminalsStore_WithADeliveryTheDialogHasNoWordsFor_IsNoQuestion()
    {
        var vault = new Recorder { Lists = _ => new { secrets = Array.Empty<object>() } };
        var asker = new Asker(SecretConsentAnswer.Store);
        var relay = Relay(vault, asker);
        relay.OnNotification(vault, "local", "secret.storeRequested",
            Terminals(new { storeId = "s1", secrets = new[] { new { name = "A_KEY", delivery = "some-new-way" } } }), ownVault: true);
        await relay.Last.WaitAsync(Bound);
        Assert.Null(asker.Terminal);
        Assert.Equal("failed", Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    /// <summary>An older host sends an empty list for a request that names no alias: the vault is not told to take them away.</summary>
    [Fact]
    public async Task AHostsEmptyAliasList_IsNotPassedOn()
    {
        var vault = new Recorder();
        var host = new Recorder();
        host.Replies["secret.takeStore"] = new { replace = false, secrets = new[] { new { name = "B2_KEY", value = "v", aliases = Array.Empty<string>() } } };
        var relay = Relay(vault, new Asker(SecretConsentAnswer.Store));
        relay.OnNotification(host, Key, "secret.storeRequested", Request("s1", false, "B2_KEY"));
        await relay.Last.WaitAsync(Bound);
        var item = Assert.Single(vault.Sent, s => s.Method == "secret.store").Params.GetProperty("secrets")[0];
        Assert.False(item.TryGetProperty("aliases", out var aliases) && aliases.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task ATerminalsDeliveryChange_IsMadeForTheWholeVault()
    {
        var vault = new Recorder { Lists = _ => new { secrets = new[] { new { name = "A_KEY", delivery = "on-request" } } } };
        vault.Replies["secret.setDelivery"] = new { changed = new[] { "A_KEY" }, unchanged = Array.Empty<string>() };
        var asker = new Asker(SecretConsentAnswer.Change);
        var relay = Relay(vault, asker);

        relay.OnNotification(vault, "local", "secret.deliveryRequested",
            Terminals(new { storeId = "s1", processId = "t-1", names = new[] { "A_KEY" }, delivery = "auto-agents" }), ownVault: true);
        await relay.Last.WaitAsync(Bound);

        Assert.Equal(("delivery", "auto-agents", "t-1"), (asker.Terminal!.Kind, asker.Terminal.Delivery, asker.Terminal.ProcessId));
        var change = Assert.Single(vault.Sent, s => s.Method == "secret.setDelivery").Params;
        Assert.Equal(JsonValueKind.Null, change.GetProperty("forHost").ValueKind);
        Assert.Equal("A_KEY", Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("changed")[0].GetString());
    }

    private static JsonElement Hook() =>
        Terminals(new { storeId = "s1", processId = "t-1", command = "upload.sh --all", secrets = new[] { "A_KEY" }, timeoutSeconds = 90 });

    [Theory]
    [InlineData(SecretConsentAnswer.Change, null)]
    [InlineData(SecretConsentAnswer.Deny, "declined")]
    [InlineData(SecretConsentAnswer.NotNow, "dismissed")]
    public async Task ATerminalsBackupCommand_IsSetAsShown_OnlyOnYes(object said, string? reason)
    {
        var vault = new Recorder();
        var asker = new Asker((SecretConsentAnswer)said);
        var relay = Relay(vault, asker);

        relay.OnNotification(vault, "local", "secret.hookRequested", Hook(), ownVault: true);
        await relay.Last.WaitAsync(Bound);

        Assert.Equal(("hook", "upload.sh --all", 90, "A_KEY"),
            (asker.Terminal!.Kind, asker.Terminal.Command, asker.Terminal.TimeoutSeconds, string.Join(",", asker.Terminal.Names)));
        var answer = Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params;
        if (reason is not null)
        {
            Assert.Equal(reason, answer.GetProperty("reason").GetString());
            Assert.DoesNotContain(vault.Sent, s => s.Method is "secret.backup.hook.set" or "secret.takeStore");
            return;
        }
        Assert.Equal(["secret.takeStore", "secret.backup.hook.set", "secret.answerStore"], vault.Sent.Select(s => s.Method));
        var set = vault.Sent[1].Params;
        Assert.Equal(("upload.sh --all", "A_KEY", 90),
            (set.GetProperty("command").GetString(), set.GetProperty("secrets")[0].GetString(), set.GetProperty("timeoutSeconds").GetInt32()));
        Assert.Equal(JsonValueKind.Array, answer.GetProperty("changed").ValueKind);
    }

    [Theory]
    [InlineData("/work/backups", SecretConsentAnswer.Change, null)]
    [InlineData(null, SecretConsentAnswer.Change, null)]
    [InlineData("/work/backups", SecretConsentAnswer.Deny, "declined")]
    [InlineData("/work/backups", SecretConsentAnswer.NotNow, "dismissed")]
    public async Task ATerminalsBackupFolder_IsSetAsShown_OnlyOnYes(string? folder, object said, string? reason)
    {
        var vault = new Recorder();
        vault.Replies["secret.backup.configure"] = new { result = new { ok = true } };
        var asker = new Asker((SecretConsentAnswer)said);
        var relay = Relay(vault, asker);

        relay.OnNotification(vault, "local", "secret.folderRequested",
            Terminals(new { storeId = "s1", processId = "t-1", folder, currentFolder = "/work/old" }), ownVault: true);
        await relay.Last.WaitAsync(Bound);

        Assert.Equal(("folder", "t-1", folder, "/work/old"),
            (asker.Terminal!.Kind, asker.Terminal.ProcessId, asker.Terminal.Folder, asker.Terminal.CurrentFolder));
        var answer = Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params;
        if (reason is not null)
        {
            Assert.Equal(reason, answer.GetProperty("reason").GetString());
            Assert.DoesNotContain(vault.Sent, s => s.Method is "secret.backup.configure" or "secret.takeStore");
            return;
        }
        Assert.Equal(["secret.takeStore", "secret.backup.configure", "secret.answerStore"], vault.Sent.Select(s => s.Method));
        Assert.Equal(folder, vault.Sent[1].Params.GetProperty("folder").GetString());
        Assert.True(answer.GetProperty("result").GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.Array, answer.GetProperty("changed").ValueKind);
    }

    private static object Vault(string heldUpdatedAt, params string[] more) => new
    {
        secrets = new[] { "HELD", "MINE", "SAME" }.Concat(more).Select(name => new { name, updatedAt = name == "HELD" ? heldUpdatedAt : "t1" }),
    };

    private static JsonElement ARestore(string delivery = "auto") => Terminals(new
    {
        storeId = "s1", processId = "t-1",
        secrets = new object[]
        {
            new { name = "HELD", aliases = new[] { "H" }, delivery, description = "for backups", scopes = new[] { "local", "hosts:*" } },
            new { name = "NEW", aliases = Array.Empty<string>(), delivery = "on-request", scopes = new[] { "local" } },
        },
        replaced = new[] { "HELD" }, keptLocal = new[] { "MINE" }, same = new[] { "SAME" }, adoptsRecoveryKey = true,
    });

    private static Recorder VaultWithARestore(Func<string?, object> lists)
    {
        var vault = new Recorder { Lists = lists };
        vault.Replies["secret.takeStore"] = new { content = "the-backup", recoveryKey = "the-key" };
        vault.Replies["secret.restore"] = new { added = new[] { "NEW" }, replaced = new[] { "HELD" }, keptLocal = new[] { "MINE" }, same = new[] { "SAME" }, recovery = "adopted" };
        return vault;
    }

    /// <summary>The restore is made with the choices the dialog showed, and the vault refuses what they leave open.</summary>
    [Theory]
    [InlineData(SecretConsentAnswer.Change, null)]
    [InlineData(SecretConsentAnswer.Deny, "declined")]
    [InlineData(SecretConsentAnswer.NotNow, "dismissed")]
    public async Task ATerminalsRestore_ShowsWhatItWouldDo_AndDoesThat_OnlyOnYes(object said, string? reason)
    {
        var vault = VaultWithARestore(_ => Vault("t1"));
        var asker = new Asker((SecretConsentAnswer)said);
        var relay = Relay(vault, asker);

        relay.OnNotification(vault, "local", "secret.restoreRequested", ARestore(), ownVault: true);
        await relay.Last.WaitAsync(Bound);

        var question = asker.Terminal!;
        Assert.Equal(("restore", "t-1", "HELD,NEW", "HELD", true), (question.Kind, question.ProcessId, string.Join(',', question.Names),
            string.Join(',', question.Replacing!), question.AdoptsRecoveryKey));
        Assert.Equal(["HELD|local,hosts:*|H|auto|for backups", "NEW|local||on-request|"], question.Stores!.Select(s =>
            $"{s.Name}|{string.Join(',', s.Scopes)}|{string.Join(',', s.Aliases)}|{s.Delivery}|{s.Description}"));
        var answer = Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params;
        if (reason is not null)
        {
            Assert.Equal(reason, answer.GetProperty("reason").GetString());
            Assert.DoesNotContain(vault.Sent, s => s.Method is "secret.restore" or "secret.takeStore");
            return;
        }
        var restore = Assert.Single(vault.Sent, s => s.Method == "secret.restore").Params;
        Assert.Equal(("the-backup", "the-key", "ask"), (restore.GetProperty("content").GetString(), restore.GetProperty("recoveryKey").GetString(),
            restore.GetProperty("onConflict").GetString()));
        Assert.Equal("""{"HELD":"backup","MINE":"local"}""", restore.GetProperty("choices").GetRawText());
        Assert.Equal("""["HELD","NEW"]""", restore.GetProperty("names").GetRawText());
        Assert.Equal(2, answer.GetProperty("restored").GetArrayLength());
        Assert.Equal(("NEW", "HELD", "MINE", "SAME", "adopted"), (answer.GetProperty("added")[0].GetString(), answer.GetProperty("replaced")[0].GetString(),
            answer.GetProperty("keptLocal")[0].GetString(), answer.GetProperty("same")[0].GetString(), answer.GetProperty("recovery").GetString()));
        Assert.DoesNotContain("the-key", answer.GetRawText());
    }

    /// <summary>A secret of the vault that is another one by the time of the yes is not what the dialog showed.</summary>
    [Fact]
    public async Task ATerminalsRestore_OverASecretChangedMeanwhile_RestoresNothing()
    {
        var asked = 0;
        var vault = VaultWithARestore(_ => Vault(++asked == 1 ? "t1" : "t2"));
        var relay = Relay(vault, new Asker(SecretConsentAnswer.Change));
        relay.OnNotification(vault, "local", "secret.restoreRequested", ARestore(), ownVault: true);
        await relay.Last.WaitAsync(Bound);
        Assert.DoesNotContain(vault.Sent, s => s.Method == "secret.restore");
        Assert.Equal("failed", Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData(true, "some-new-way")]
    [InlineData(false, "auto")]
    public async Task ATerminalsRestore_ThatCannotBeShown_IsNoQuestion(bool listed, string delivery)
    {
        var vault = VaultWithARestore(_ => listed ? Vault("t1") : new { });
        var asker = new Asker(SecretConsentAnswer.Change);
        var relay = Relay(vault, asker);
        relay.OnNotification(vault, "local", "secret.restoreRequested", ARestore(delivery), ownVault: true);
        await relay.Last.WaitAsync(Bound);
        Assert.Null(asker.Terminal);
        Assert.Equal("failed", Assert.Single(vault.Sent, s => s.Method == "secret.answerStore").Params.GetProperty("reason").GetString());
    }

    /// <summary>The backups are this computer's: only its own session server may ask about them.</summary>
    [Theory]
    [InlineData("secret.folderRequested")]
    [InlineData("secret.restoreRequested")]
    public async Task AHostsQuestionAboutTheBackups_IsNone(string method)
    {
        var (vault, host, asker) = (new Recorder(), new Recorder(), new Asker(SecretConsentAnswer.Change));
        var relay = Relay(vault, asker);
        relay.OnNotification(host, Key, method, ARestore());
        await relay.Last.WaitAsync(Bound);
        Assert.Null(asker.Terminal);
        Assert.Empty(vault.Sent);
        Assert.Empty(host.Sent);
    }

    /// <summary>The command would run on this computer: only its own session server may ask for one.</summary>
    [Fact]
    public async Task AHostsBackupCommand_IsNoQuestion()
    {
        var (vault, host, asker) = (new Recorder(), new Recorder(), new Asker(SecretConsentAnswer.Change));
        var relay = Relay(vault, asker);
        relay.OnNotification(host, Key, "secret.hookRequested", Hook());
        await relay.Last.WaitAsync(Bound);
        Assert.Null(asker.Terminal);
        Assert.Empty(vault.Sent);
        Assert.Empty(host.Sent);
    }

    // --- Fakes ---

    /// <summary>Answers a store question with <c>answer</c>, or (null) waits until it is cancelled.</summary>
    private sealed class Asker(SecretConsentAnswer? answer) : ISecretConsentAsker
    {
        public string? Kind, Key;
        public SecretTerminalQuestion? Terminal;
        public IReadOnlyList<string> Names = [];
        public IReadOnlyList<string> Replacing = [];
        public bool WasCancelled;
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SecretConsentAnswer> AskAsync(string connectionKey, IReadOnlyList<string> names, CancellationToken ct) =>
            Task.FromResult(SecretConsentAnswer.NotNow);

        public async Task<SecretConsentAnswer> AskStoreAsync(string connectionKey, IReadOnlyList<string> names,
            IReadOnlyList<string> replacing, CancellationToken ct)
        {
            (Kind, Key, Names, Replacing) = ("store", connectionKey, names, replacing);
            Asked.TrySetResult();
            if (answer is { } a) return a;
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { WasCancelled = true; }
            return SecretConsentAnswer.NotNow;
        }

        public Task<SecretConsentAnswer> AskDeliveryAsync(string connectionKey, IReadOnlyList<string> names, string delivery, CancellationToken ct)
        {
            (Kind, Key, Names) = ("delivery:" + delivery, connectionKey, names);
            return Task.FromResult(answer ?? SecretConsentAnswer.NotNow);
        }

        public Task<SecretConsentAnswer> AskTerminalAsync(SecretTerminalQuestion question, CancellationToken ct)
        {
            Terminal = question;
            return Task.FromResult(answer ?? SecretConsentAnswer.NotNow);
        }
    }

    /// <summary>A bridge that records every request and answers from <see cref="Replies"/> (else an empty object).</summary>
    private sealed class Recorder : ISessionBridge
    {
        public readonly ConcurrentDictionary<string, object> Replies = new();
        public readonly HashSet<string> Refused = [];
        /// <summary>What <c>secret.list</c> answers, by the host it is asked for.</summary>
        public Func<string?, object>? Lists;
        /// <summary>The error a method answers with.</summary>
        public readonly Dictionary<string, int> Errors = [];
        private readonly ConcurrentQueue<(string Method, JsonElement Params)> _sent = new();
        public IReadOnlyList<(string Method, JsonElement Params)> Sent => [.. _sent];
        /// <summary>A request that arrives and whose reply never comes back.</summary>
        public string? Loses { get; set; }
        public string Host => "stub";
        public event EventHandler<WorkspaceNotificationEventArgs>? NotificationReceived { add { } remove { } }
        public event EventHandler<TransportDisconnectedEventArgs>? Disconnected { add { } remove { } }

        public Task<JsonRpcResponse> SendRequestAsync(string method, object? @params = null, CancellationToken ct = default)
        {
            _sent.Enqueue((method, JsonSerializer.SerializeToElement(@params ?? new { })));
            if (method == Loses) throw new IOException("the connection ended");
            if (Errors.TryGetValue(method, out var code)) return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(code, "error")));
            if (Refused.Contains(method)) return Task.FromResult(new JsonRpcResponse(1L, null, new JsonRpcError(-32602, "refused")));
            var forHost = method == "secret.list" ? JsonSerializer.SerializeToElement(@params).GetProperty("forHost").GetString() : null;
            var reply = method == "secret.list" && Lists is { } lists ? lists(forHost)
                : Replies.TryGetValue(method, out var r) ? r
                : method == "secret.list" ? new { forHost, secrets = Array.Empty<object>() } : new { };
            return Task.FromResult(new JsonRpcResponse(1L, JsonSerializer.SerializeToElement(reply), null));
        }

        public Task SendNotificationAsync(string method, object? @params = null, CancellationToken ct = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}

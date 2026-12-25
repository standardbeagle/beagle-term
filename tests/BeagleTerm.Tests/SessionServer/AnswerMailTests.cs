using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The asker hears every answer (<see cref="AnswerMail"/>; tests/Statewalk/models/answer-is-heard.kdl walks the orders). A question
/// posted without a wait used to be answered into a queue nobody read: five answers sat unheard for forty minutes while their
/// agent told the user it was waiting for them.
/// </summary>
public sealed partial class AnswerMailTests
{
    private static JsonElement Result(JsonElement reply, string what) => LiveUpgradeTests.Result(reply, what);

    private sealed class Rig : IAsyncDisposable
    {
        public Daemon Server = null!;
        public string ProcessId = null!;
        public string Token = null!;
        public DaemonWireClient Window = null!;
        public DaemonWireClient Terminal = null!;

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig { Server = Daemon.CreateIsolatedForTests() };
            await rig.Server.StartAsync();
            rig.ProcessId = (await LiveUpgradeTests.StartTickingTerminalAsync(rig.Server)).ProcessId;
            rig.Token = ProcessTokens.TokenOf(rig.ProcessId)!;
            rig.Window = await DaemonWireClient.ConnectAsync(rig.Server);
            Result(await rig.Window.RequestAsync("client.supersede", new { clientIds = Array.Empty<string>(), window = true }), "client.supersede");
            rig.Terminal = await DaemonWireClient.ConnectAsync(rig.Server);
            return rig;
        }

        /// <summary>A question with options, posted with no wait. (post id, the thread its answer is queued under)</summary>
        public async Task<(string Id, string Thread)> AskAsync(string title = "Which database?")
        {
            var r = Result(await Terminal.RequestAsync("notice.post", new
            {
                callerToken = Token, scope = "host", kind = "action", title,
                question = new { options = new[] { new { id = "pg", label = "Postgres" }, new { id = "sqlite", label = "SQLite" } } },
            }), "notice.post");
            return (r.GetProperty("post").GetProperty("id").GetString()!, r.GetProperty("answerSurfaceId").GetString()!);
        }

        public async Task AnswerAsync(string id, string choice = "pg") =>
            Result(await Window.RequestAsync("post.answer", new { id, choices = new[] { choice } }), "post.answer");

        public async Task<JsonElement[]> MailAsync() =>
            [.. Result(await Terminal.RequestAsync("msg.recv", new { callerToken = Token, peek = true }), "msg.recv").GetProperty("messages").EnumerateArray()];

        /// <summary>What a plugin hook is handed (and then acks, as the hook does).</summary>
        public async Task<string?> HookAsync(string hook)
        {
            var r = Result(await Terminal.RequestAsync("msg.recv", new { callerToken = Token, render = "agent", peek = true, max = 50, hook }), "msg.recv");
            var ids = r.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("messageId").GetString()).ToArray();
            if (ids.Length > 0) Result(await Terminal.RequestAsync("msg.ack", new { callerToken = Token, ids, via = "hook" }), "msg.ack");
            return r.TryGetProperty("context", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        }

        /// <summary>Acts still queued for a wait on the thread: what has not been heard.</summary>
        public async Task<int> UnheardAsync(string thread) =>
            Result(await Terminal.RequestAsync("surface.waitEvent", new { callerToken = Token, surfaceId = thread, waitMs = 0, ack = Array.Empty<string>() }), "surface.waitEvent")
                .GetProperty("events").GetArrayLength();

        public async ValueTask DisposeAsync()
        {
            await Terminal.DisposeAsync();
            await Window.DisposeAsync();
            await Server.DisposeAsync();
        }
    }

    [SkippableFact]
    public async Task AQuestionNobodyWaitsOn_IsAnsweredInTheMailbox_AndReadingItIsHearingIt()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        await rig.AnswerAsync(id);

        var mail = Assert.Single(await rig.MailAsync());
        var text = mail.GetProperty("text").GetString()!;
        Assert.Contains("\"Which database?\"", text);
        Assert.Contains($"({id})", text);
        Assert.Contains("\"Postgres\" (pg)", text);
        Assert.Equal(AnswerMail.SenderName, mail.GetProperty("from").GetProperty("name").GetString());
        Assert.Equal(1, await rig.UnheardAsync(thread));

        Result(await rig.Terminal.RequestAsync("msg.ack", new { callerToken = rig.Token, ids = new[] { mail.GetProperty("messageId").GetString() } }), "msg.ack");
        Assert.Equal(0, await rig.UnheardAsync(thread));
        // A wait afterwards is still answered: the answer is the post's.
        var waited = Result(await rig.Terminal.RequestAsync("notice.waitAction", new { callerToken = rig.Token, id, timeoutMs = 1000 }), "notice.waitAction");
        Assert.Equal("pg", waited.GetProperty("answer").GetProperty("choice").GetString());
    }

    [SkippableFact]
    public async Task AWaitThatTakesTheAnswer_TakesTheMessageBack()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        await rig.AnswerAsync(id, "sqlite");
        Assert.Single(await rig.MailAsync());

        Result(await rig.Terminal.RequestAsync("notice.waitAction", new { callerToken = rig.Token, id, timeoutMs = 1000 }), "notice.waitAction");

        Assert.Empty(await rig.MailAsync());
        Assert.Equal(0, await rig.UnheardAsync(thread));
    }

    [SkippableFact]
    public async Task AnAnswerShownInATurnThatDidNotEnd_IsShownAgain_AndHeardWhenATurnEnds()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        await rig.AnswerAsync(id);

        Assert.Contains("Postgres", await rig.HookAsync("user-prompt-submit"));
        // Shown in this turn: not shown twice in it, and not heard yet.
        Assert.Null(await rig.HookAsync("post-tool-use"));
        Assert.Equal(1, await rig.UnheardAsync(thread));
        // Nor at a prompt: Claude Code sends that hook for each one queued in a running turn.
        Assert.Null(await rig.HookAsync("user-prompt-submit"));
        Assert.Equal(1, await rig.UnheardAsync(thread));
        // Its context is gone (a crash, a resume, a compaction): the next session start shows it again.
        Assert.Contains("Postgres", await rig.HookAsync("session-start"));
        Assert.Equal(1, await rig.UnheardAsync(thread));

        Assert.Null(await rig.HookAsync("stop"));
        Assert.Equal(0, await rig.UnheardAsync(thread));
        Assert.Null(await rig.HookAsync("user-prompt-submit"));
    }

    [SkippableFact]
    public async Task AnAgentWithoutTurnHooks_HasItHeardWhenItIsRead()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        await rig.AnswerAsync(id);
        // A reader that takes (an older bctl, or an agent's own read without peek), as codex or opencode would.
        Assert.Single(Result(await rig.Terminal.RequestAsync("msg.recv", new { callerToken = rig.Token }), "msg.recv").GetProperty("messages").EnumerateArray());
        // Taken once the reply was written, which is after this client read it.
        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        while (await rig.UnheardAsync(thread) != 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the read answer was never heard");
            await Task.Delay(20);
        }
    }

    [SkippableFact]
    public async Task AnAskerThatEnds_LeavesTheAnswerOnTheCard_MarkedNeverReceived()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, _) = await rig.AskAsync();
        await rig.AnswerAsync(id);

        Result(await rig.Window.RequestAsync("process.kill", new { processId = rig.ProcessId }), "process.kill");

        var deadline = DateTime.UtcNow + TestTimeouts.Hang;
        JsonElement answer;
        do
        {
            answer = Result(await rig.Window.RequestAsync("post.get", new { id }), "post.get").GetProperty("post").GetProperty("answer");
            if (answer.TryGetProperty("neverHeard", out var n) && n.ValueKind == JsonValueKind.True) break;
            Assert.True(DateTime.UtcNow < deadline, $"the answer was never marked: {answer}");
            await Task.Delay(50);
        } while (true);
        Assert.Equal("pg", answer.GetProperty("choice").GetString());
    }

    // ---- the mailbox and the words, without a daemon -------------------------------------------------

    private static ProcessMailboxes.Message Answer(string id, string eventId) =>
        new(id, id, null, new("beagleterm", null, null, AnswerMail.SenderName, "daemon", Verified: true), "p1", "p1", "answered", "mailbox",
            DateTime.UtcNow, Answer: new(eventId, "n-1"));

    [Fact]
    public void ACrashedTurn_ShowsItAgain_AndOnlyAnEndedTurnHearsIt()
    {
        var box = new ProcessMailboxes();
        var heard = new List<string>();
        box.AnswersHeard = (_, ids) => heard.AddRange(ids);
        box.SaysTurnEnds("p1");
        Assert.Equal(ProcessMailboxes.EnqueueResult.Ok, box.Enqueue(Answer("a-e1", "e1")));

        Assert.Equal(1, box.Ack("p1", ["a-e1"], "hook"));
        Assert.Equal(0, box.Count("p1"));
        Assert.Empty(heard);
        box.ShowAgain("p1");
        Assert.Equal(1, box.Count("p1"));
        box.Ack("p1", ["a-e1"], "hook");
        box.TurnEnded("p1");
        Assert.Equal(["e1"], heard);
        Assert.Equal(ProcessMailboxes.Read, box.StateOf("a-e1", "p1"));
    }

    [Fact]
    public void AnAgentWithTurnHooks_HearsWhatItReadOnlyWhenTheTurnEnds_AndAWaitsTakingIsNotHeardTwice()
    {
        var box = new ProcessMailboxes();
        var heard = new List<string>();
        box.AnswersHeard = (_, ids) => heard.AddRange(ids);
        box.SaysTurnEnds("p1");
        box.Enqueue(Answer("a-e1", "e1"));
        box.Enqueue(Answer("a-e2", "e2"));

        box.Ack("p1", ["a-e1"], "recv"); // message_read in the turn
        box.Withdraw(["e2"]);    // a wait took this one
        Assert.Empty(heard);
        Assert.Equal(0, box.Count("p1"));

        box.TurnEnded("p1");
        Assert.Equal(["e1"], heard);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnAnswerTheAgentAcks_IsHeardAtOnce_AndNotShownAgainInTheSameTurn(bool byId)
    {
        var box = new ProcessMailboxes();
        var heard = new List<string>();
        box.AnswersHeard = (_, ids) => heard.AddRange(ids);
        box.SaysTurnEnds("p1");
        box.Enqueue(Answer("a-e1", "e1"));
        box.Ack("p1", ["a-e1"], "hook");
        box.Enqueue(Answer("a-e2", "e2"));

        // It used to count 0, and every prompt queued in the running turn showed the answer again. --all leaves e2, which was never shown, unread.
        Assert.Equal(1, box.Ack("p1", byId ? ["a-e1"] : null));
        Assert.Equal(["e1"], heard);
        box.TurnEnded("p1");
        Assert.Equal(["e1"], heard);
        Assert.Equal("a-e2", Assert.Single(box.Waiting(["p1"], 10).Newest).Id);
        Assert.Equal(ProcessMailboxes.Read, box.StateOf("a-e1", "p1"));
        Assert.Equal(0, box.Ack("p1", ["a-e1"]));
    }

    /// <summary>"Go to terminal" on a card leads to the terminal it names. An update that names none keeps it; an unknown one posts nothing.</summary>
    [SkippableFact]
    public async Task ASurface_NamesTheTerminalItIsAbout_AndAnUpdateKeepsIt()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        object Note(string id, string terminal) => new { callerToken = rig.Token, id, kind = "markdown", data = new { markdown = "Press a key there" }, terminal };
        var posted = Result(await rig.Terminal.RequestAsync("surface.post", Note("about", rig.ProcessId)), "surface.post");
        Assert.Equal(rig.ProcessId, posted.GetProperty("surface").GetProperty("terminal").GetProperty("processId").GetString());
        var updated = Result(await rig.Terminal.RequestAsync("surface.update", new { callerToken = rig.Token, id = "about", data = new { markdown = "Now" } }), "surface.update");
        Assert.Equal(rig.ProcessId, updated.GetProperty("surface").GetProperty("terminal").GetProperty("processId").GetString());

        var cleared = Result(await rig.Terminal.RequestAsync("surface.update", new { callerToken = rig.Token, id = "about", terminal = JsonSerializer.SerializeToElement<string?>(null) }), "surface.update");
        Assert.False(cleared.GetProperty("surface").TryGetProperty("terminal", out _));

        var refused = await rig.Terminal.RequestAsync("surface.post", Note("nowhere", "nobody-is-called-this"));
        Assert.Equal("no-terminal", refused.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    /// <summary>The mail only names a masked field. Reading it used to drop the act, and with it the one copy of the value.</summary>
    [SkippableTheory]
    [InlineData("ack")]
    [InlineData("turn ends")]
    [InlineData("no hooks")]
    public async Task AMaskedValue_IsKeptForAWait_HoweverItsMailWasRead(string how)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        Result(await rig.Terminal.RequestAsync("surface.post", new
        {
            callerToken = rig.Token, id = "login", kind = "form", title = "Sign in",
            data = new { fields = new object[] { new { name = "user" }, new { name = "pin", type = "password" } } },
            actions = new[] { new { id = "ok", label = "OK" } },
        }), "surface.post");
        Assert.Equal(0, await rig.UnheardAsync("login"));
        Result(await rig.Window.RequestAsync("surface.action", new
        {
            ownerProcessId = rig.ProcessId, id = "login", actionId = "ok", values = new { user = "sam", pin = "zq-9931-zq" },
        }), "surface.action");

        string text;
        if (how == "no hooks")
        {
            var read = Assert.Single(await rig.MailAsync());
            text = read.GetProperty("text").GetString()!;
            Result(await rig.Terminal.RequestAsync("msg.ack", new { callerToken = rig.Token, ids = new[] { read.GetProperty("messageId").GetString() }, via = "recv" }), "msg.ack");
        }
        else
        {
            text = (await rig.HookAsync("user-prompt-submit"))!;
            if (how == "ack")
                Assert.Equal(1, Result(await rig.Terminal.RequestAsync("msg.ack", new { callerToken = rig.Token, all = true }), "msg.ack").GetProperty("acked").GetInt32());
            await rig.HookAsync("stop");
        }
        Assert.Contains("Masked fields (pin)", text);
        Assert.Contains("bctl surface wait login", text);
        Assert.DoesNotContain("zq-9931-zq", text);
        Assert.Empty(await rig.MailAsync());
        // It is heard: a wait on anything does not bring it up again, only the one its mail named.
        Assert.Empty(Result(await rig.Terminal.RequestAsync("surface.waitEvent", new { callerToken = rig.Token, waitMs = 0, ack = Array.Empty<string>() }), "surface.waitEvent")
            .GetProperty("events").EnumerateArray());

        var act = Assert.Single(Result(await rig.Terminal.RequestAsync("surface.waitEvent",
            new { callerToken = rig.Token, surfaceId = "login", waitMs = 0, ack = Array.Empty<string>() }), "surface.waitEvent").GetProperty("events").EnumerateArray());
        Assert.Equal("zq-9931-zq", act.GetProperty("values").GetProperty("pin").GetString());
        Assert.False(act.TryGetProperty("withheld", out _));
        Result(await rig.Terminal.RequestAsync("surface.ack", new { callerToken = rig.Token, ids = new[] { act.GetProperty("eventId").GetString() } }), "surface.ack");
        Assert.Equal(0, await rig.UnheardAsync("login"));
    }

    private static readonly JsonElement Pin = JsonSerializer.SerializeToElement(new { user = "sam", pin = "zq-9931-zq" });

    /// <summary>One masked act on "login", saved, and its mail read.</summary>
    private static string ReadMasked(SurfaceStore store, string owner = "p1", string surface = "login")
    {
        string? id = null;
        Assert.Equal(SurfaceStore.RaiseResult.Queued, store.Raise(owner, surface, "action", "ok", Pin, liveOwner: true, e =>
        {
            id = e.EventId;
            return UnheardAnswers.AddResult.Added;
        }, masked: () => ["pin"]));
        store.ReadInMailbox(owner, [id!]);
        return id!;
    }

    private static async Task<int> OfferedAsync(SurfaceStore store, string owner = "p1", string? surface = "login") =>
        (await store.OfferEventsAsync(owner, surface, TimeSpan.Zero, claim: false, CancellationToken.None)).Count;

    [Fact]
    public async Task AMaskedValueWhoseMailWasRead_GoesAfterAnHour_OrWithItsTerminal()
    {
        var now = new DateTime(2026, 12, 24, 9, 0, 0, DateTimeKind.Utc);
        var store = new SurfaceStore(() => now);
        ReadMasked(store);
        ReadMasked(store, "p2");
        Assert.Equal(0, store.EventCount("p1"));
        Assert.False(store.Holds("p1", "any"));
        now += SurfaceStore.ValueTtl - TimeSpan.FromMinutes(1);
        Assert.Equal((1, 0), (await OfferedAsync(store), await OfferedAsync(store, surface: null)));
        store.OwnerGone("p2");
        Assert.Null(store.ExportOwner("p2"));
        now += TimeSpan.FromMinutes(2);
        Assert.Equal(0, await OfferedAsync(store));
        Assert.Null(store.ExportOwner("p1"));
    }

    [Fact]
    public async Task ReadMaskedValues_AreFew_AndNeverKeepANewAnswerOut()
    {
        var store = new SurfaceStore();
        for (var i = 0; i < SurfaceStore.MaxEventsPerOwner + 5; i++) ReadMasked(store);
        Assert.Equal(SurfaceStore.MaxHeldValues, await OfferedAsync(store));
        Assert.True(store.Raise("p1", "other", "action", "ok", null, liveOwner: true));
    }

    [Fact]
    public async Task AReadMaskedValue_IsReturnedOnce_AlsoAfterALiveUpgrade()
    {
        var donor = new SurfaceStore();
        var id = ReadMasked(donor);
        var handed = JsonSerializer.Deserialize<BeagleTerm.SessionServer.LiveUpgrade.HandedSurfaceOwner>(JsonSerializer.Serialize(donor.ExportOwner("p1")))!;
        var next = new SurfaceStore();
        next.ImportOwner(handed);
        var act = Assert.Single(await next.OfferEventsAsync("p1", "login", TimeSpan.Zero, claim: false, CancellationToken.None));
        Assert.Equal((id, "zq-9931-zq"), (act.EventId, act.Values!.Value.GetProperty("pin").GetString()));
        next.Heard("p1", [id]);
        Assert.Equal(0, await OfferedAsync(next));
    }

    [Fact]
    public async Task AReadMaskedValue_WhoseReplyIsLost_IsReturnedToTheNextWait_AndNotMailedAgain()
    {
        var store = new SurfaceStore();
        var mailed = new List<SurfaceEvent>();
        store.ReleasedActs = (_, acts) => mailed.AddRange(acts);
        var id = ReadMasked(store);
        async Task<SurfaceStore.Given> GiveAsync()
        {
            Assert.Equal(id, Assert.Single(await store.OfferEventsAsync("p1", "login", TimeSpan.Zero, claim: true, CancellationToken.None)).EventId);
            return store.Giving("p1", [id]);
        }

        var lost = await GiveAsync();
        Assert.Equal(0, await OfferedAsync(store)); // one wait at a time is given it
        lost.Lost();
        Assert.Empty(mailed); // its mail was read
        (await GiveAsync()).Heard();
        Assert.Equal(0, await OfferedAsync(store));
        Assert.Null(store.ExportOwner("p1")?.Values);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task AMailReadWhileItsValueIsBeingGiven_KeepsTheValue_OnlyWhenThatReplyIsLost(bool arrives, int left)
    {
        var store = new SurfaceStore();
        string? id = null;
        store.Raise("p1", "login", "action", "ok", Pin, liveOwner: true, e =>
        {
            id = e.EventId;
            return UnheardAnswers.AddResult.Added;
        }, masked: () => ["pin"]);
        await store.OfferEventsAsync("p1", "login", TimeSpan.Zero, claim: true, CancellationToken.None);
        var given = store.Giving("p1", [id!]);
        store.ReadInMailbox("p1", [id!]);
        if (arrives) given.Heard();
        else given.Lost();
        Assert.Equal(left, await OfferedAsync(store));
    }

    /// <summary>Claude Code's order: a hook shows the mail, the agent asks again in the same turn, and the turn's end reads the mail.</summary>
    [Fact]
    public async Task AnActWhoseSurfaceAsksAgain_StaysUnheard_AndReadingItKeepsNoValue()
    {
        var store = new SurfaceStore();
        string? id = null;
        store.Raise("p1", "login", "action", "ok", Pin, liveOwner: true, e =>
        {
            id = e.EventId;
            return UnheardAnswers.AddResult.Added;
        }, masked: () => ["pin"]);
        store.DropValues("p1", "login");
        Assert.Equal(1, store.EventCount("p1"));
        store.ReadInMailbox("p1", [id!]);
        Assert.Equal(0, await OfferedAsync(store));

        ReadMasked(store);
        store.DropValues("p1", "other");
        Assert.Equal(1, await OfferedAsync(store));
        store.DropValues("p1", "login");
        Assert.Equal(0, await OfferedAsync(store));
    }

    [Theory]
    [InlineData("", 0)]
    [InlineData(null, 0)]
    [InlineData("zq", 1)]
    public void OnlyAFilledMaskedField_IsWithheld(string? pin, int withheld)
    {
        var form = JsonSerializer.SerializeToElement(new { fields = new object[] { new { name = "user" }, new { name = "pin", type = "password" } } });
        var (stored, names) = MaskedValues.Withhold(form, JsonSerializer.SerializeToElement(new { user = "sam", pin }));
        Assert.Equal(withheld, names?.Count ?? 0);
        Assert.DoesNotContain("zq", stored!.Value.GetRawText());
    }

    [Fact]
    public void AnAgentWithoutTurnHooks_HearsWhatItReads()
    {
        var box = new ProcessMailboxes();
        var heard = new List<string>();
        box.AnswersHeard = (_, ids) => heard.AddRange(ids);
        box.Enqueue(Answer("a-e1", "e1"));
        box.Ack("p1", ["a-e1"]);
        Assert.Equal(["e1"], heard);
    }

    [Fact]
    public void AMessageReadBackFromTheStore_IsStillTheActs()
    {
        var m = Answer("a-e9", "e9") with { Answer = null };
        Assert.Equal("e9", ProcessMailboxes.AnswerOf(m)!.EventId);
        Assert.Null(ProcessMailboxes.AnswerOf(m with { From = m.From with { ClientId = "c-1" } }));
    }

    [Fact]
    public void TheWords_SayWhenItWasAnswered_AndWhetherTheCardStillStands()
    {
        var at = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
        var ask = new PostAsk([new("pg", "Postgres", null), new("sqlite", "SQLite", null)], ["pg"], false, true);
        var post = new Post("n-7", "host:", "host", "action", "info", null, "db", "Which database?", null, null, [],
            new PostFrom("p1", "claude", "claude"), at, at, null, null, Ask: ask,
            Answer: new PostAnswer("answer", ["pg"], "with pgvector", null, "event", at), State: Post.Answered);
        var given = JsonSerializer.SerializeToElement(new { choices = new[] { "pg" }, labels = new[] { "Postgres" }, text = "with pgvector" });
        var e = new SurfaceEvent("e1", "notice:n-7", "action", "answer", given, at, Withheld: ["pin"]);

        var now = AnswerMail.Text(post, e, at.AddSeconds(5));
        Assert.Equal("[beagleterm] The user answered \"Which database?\" (n-7): chose \"Postgres\" (pg) and wrote:\nwith pgvector\n" +
            "Masked fields (pin) are not in this message: read them with `bctl surface wait notice:n-7` within an hour, while this terminal runs.", now);

        var late = AnswerMail.Text(post with { Answer = null, State = Post.Open }, e with { Withheld = null }, at.AddHours(3));
        Assert.Contains("3 h ago (2026-12-20 09:00 UTC)", late);
        Assert.Contains("asked again since", late);
        Assert.Contains("chose \"Postgres\" (pg)", late); // from the act: the re-asked card has no answer any more
        Assert.Contains("took that card back", AnswerMail.Text(post with { State = Post.Withdrawn }, e, at));
        var put = e with { Type = "dismissed", ActionId = null, Values = null, Withheld = null };
        Assert.Contains("without answering it", AnswerMail.Text(post with { Answer = null, State = Post.Open }, put, at));
        Assert.Equal("[beagleterm] The user closed \"Which database?\" (n-7), which they had answered. Nothing about that answer changed.",
            AnswerMail.Text(post, put, at));
    }

    [Fact]
    public void AClosedPanelThatAskedNothing_IsNamed_AndIsNotSaidToBeAQuestion()
    {
        var at = new DateTime(2026, 12, 24, 15, 9, 37, DateTimeKind.Utc);
        var closed = new SurfaceEvent("e1", "ai-usage", "dismissed", null, null, at);
        Assert.Equal("[beagleterm] The user closed your panel \"ai-usage\". Only that panel: a question of yours that waits still does.",
            AnswerMail.Text(null, closed, at));
        Assert.StartsWith("[beagleterm] The user closed your panel \"ai-usage\" 5 min ago", AnswerMail.Text(null, closed, at.AddMinutes(5)));

        var pressed = AnswerMail.Text(null, closed with { Type = "action", ActionId = "refresh" }, at);
        Assert.Equal("[beagleterm] The user answered your panel \"ai-usage\": action refresh.", pressed);
    }
}

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Utilities;
using Xunit;
using Xunit.Abstractions;
using Daemon = BeagleTerm.SessionServer.SessionServer;

namespace BeagleTerm.Tests.Sessions;

/// <summary>Numbered keys at a real terminal of a real session server (<c>process.input {typed}</c>, <c>process.typing</c>).</summary>
[Trait("Category", "Integration")]
public sealed class TypedKeysDaemonTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static void SkipUnlessLinux() =>
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal's own state can be read on Linux only");

    private static async Task<JsonElement> Ok(DaemonWireClient client, string method, object parameters)
    {
        var reply = await client.RequestAsync(method, parameters);
        Assert.False(reply.TryGetProperty("error", out var error), $"{method}: {error}");
        return reply.GetProperty("result");
    }

    private static async Task<(DaemonWireClient Window, string Id)> StartAsync(Daemon server, params string[] args) => await StartProgramAsync(server, "bash", args);

    private static async Task<(DaemonWireClient Window, string Id)> StartProgramAsync(Daemon server, string command, params string[] args)
    {
        var window = await DaemonWireClient.ConnectAsync(server);
        await Ok(window, "surface.list", new { window = true });
        var manager = (await Ok(window, "sm.connect", new { connectionKind = "local" })).GetProperty("sessionManagerId").GetString()!;
        var id = (await Ok(window, "process.spawn", new { sessionManagerId = manager, command, args, cols = 80, rows = 24 }))
            .GetProperty("processId").GetString()!;
        return (window, id);
    }

    private static Task<JsonElement> TypeAsync(DaemonWireClient window, string processId, string keys, long seq, bool again = false, string? place = null) =>
        window.RequestAsync("process.input", new
        {
            processId, data = Convert.ToBase64String(Encoding.UTF8.GetBytes(keys)), typist = "block-1",
            typed = place is null ? new { run = 1, seq, again } : (object)new { run = 1, seq, again, place },
        });

    /// <summary>
    /// Types <paramref name="keys"/> into a box that gets a count only. The agent draws in more than one piece, and between two of them
    /// there is no box on the screen: "unknown" then, which shows no letter either, and "other" once the box is there.
    /// </summary>
    private static async Task CountOnlyAsync(DaemonWireClient window, string processId, string keys, long seq)
    {
        Assert.Contains(TypedOf(await TypeAsync(window, processId, keys, seq)).GetProperty("shows").GetString(), new[] { "other", "unknown" });
        using var hang = TestTimeouts.HangToken();
        for (var shows = "unknown"; shows != "other"; await Task.Delay(20))
        {
            shows = (await Ok(window, "process.typing", new { processId })).GetProperty("shows").GetString();
            Assert.Contains(shows, new[] { "other", "unknown" });
            Assert.False(hang.IsCancellationRequested, $"never other, after {OutputOf(window, processId)}");
        }
    }

    private static string CodeOf(JsonElement reply) => reply.GetProperty("error").GetProperty("data").GetProperty("code").GetString()!;
    private static JsonElement TypedOf(JsonElement reply) => reply.GetProperty("result").GetProperty("typed");

    private static string OutputOf(DaemonWireClient window, string processId) => string.Concat(window.Notifications()
        .Where(n => n.GetProperty("method").GetString() == "process.output" && n.GetProperty("params").GetProperty("processId").GetString() == processId)
        .Select(n => Encoding.UTF8.GetString(Convert.FromBase64String(n.GetProperty("params").GetProperty("data").GetString()!))));

    private static async Task<JsonElement> UntilShowsAsync(DaemonWireClient window, string processId, string shows)
    {
        using var hang = TestTimeouts.HangToken();
        while (true)
        {
            var state = await Ok(window, "process.typing", new { processId });
            if (state.GetProperty("shows").GetString() == shows) return state;
            Assert.False(hang.IsCancellationRequested, $"never {shows}: {state} after {OutputOf(window, processId)}");
            await Task.Delay(20);
        }
    }

    [SkippableFact]
    public async Task AKeySentAgain_IsTypedOnce_AndOneAheadOfItNotAtAll()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "stty -echo; echo ready; read -r a; echo \"got<$a>\"");
        await using var _ = window;
        await UntilShowsAsync(window, id, "hidden");

        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "a", 1)).GetProperty("through").GetInt64());
        Assert.True((await TypeAsync(window, id, "a", 1, again: true)).GetProperty("result").GetProperty("duplicate").GetBoolean());
        Assert.Equal("typed-gap", CodeOf(await TypeAsync(window, id, "c\r", 3)));
        Assert.Equal("hidden", TypedOf(await TypeAsync(window, id, "b", 2)).GetProperty("shows").GetString());
        await TypeAsync(window, id, "c\r", 3);
        await window.WaitForNotificationAsync("process.exited", match: f => f.GetProperty("params").GetProperty("processId").GetString() == id);
        Assert.Contains("got<abc>", OutputOf(window, id));
    }

    /// <summary>The window's connection ends with a key on it, and the window is another client afterwards.</summary>
    [SkippableFact]
    public async Task AKeySentAgainByTheWindowUnderANewClientId_IsTypedOnce()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "stty -echo; echo ready; read -r a; echo \"got<$a>\"");
        await UntilShowsAsync(window, id, "hidden");
        await TypeAsync(window, id, "a", 1);
        await window.DisposeAsync();

        await using var back = await DaemonWireClient.ConnectAsync(server);
        await Ok(back, "surface.list", new { window = true });
        await Ok(back, "process.attach", new { processId = id });
        Assert.True((await TypeAsync(back, id, "a", 1, again: true)).GetProperty("result").GetProperty("duplicate").GetBoolean());
        await TypeAsync(back, id, "b\r", 2);
        await back.WaitForNotificationAsync("process.exited", match: f => f.GetProperty("params").GetProperty("processId").GetString() == id);
        Assert.Contains("got<ab>", OutputOf(back, id));
    }

    /// <summary>Letters may be shown at the shell's own prompt, and at nothing it starts.</summary>
    [SkippableFact]
    public async Task OnlyTheShellsOwnLineIsShown_AndKeysThatWaitedGoNowhereElse()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-i");
        await using var _ = window;
        var prompt = (await UntilShowsAsync(window, id, "shown")).GetProperty("place").GetString()!;

        Assert.Equal("shown", TypedOf(await TypeAsync(window, id, "stty -echo; read x; stty echo", 1)).GetProperty("shows").GetString());
        Assert.NotEqual("shown", TypedOf(await TypeAsync(window, id, "\r", 2)).GetProperty("shows").GetString());
        await UntilShowsAsync(window, id, "hidden");
        Assert.Equal("hidden", TypedOf(await TypeAsync(window, id, "hunter2", 3)).GetProperty("shows").GetString());
        await TypeAsync(window, id, "\r", 4);
        await UntilShowsAsync(window, id, "shown");

        await TypeAsync(window, id, "sleep 30\r", 5, place: prompt);
        await UntilShowsAsync(window, id, "unknown");
        using var hang = TestTimeouts.HangToken();
        while ((await Ok(window, "process.typing", new { processId = id })).GetProperty("place").GetString() == prompt)
        {
            Assert.False(hang.IsCancellationRequested, "sleep never came to the front");
            await Task.Delay(20);
        }
        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "ls\r", 6, place: prompt)));
        Assert.Equal(6, TypedOf(await TypeAsync(window, id, "\u0003", 6)).GetProperty("through").GetInt64());
    }

    /// <summary>
    /// An agent types a line at the terminal the user looks at, and it asks for a password. The window has typed nothing since it was
    /// told that letters may show, so it must hear otherwise before it gets a byte of what the line draws.
    /// </summary>
    [SkippableFact]
    public async Task AnAnswerThatWaited_DoesNotGoToTheNextQuestionOfTheSameProgram()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "read -r -p 'Run the tests? [y/N] ' a; read -r -p 'Delete the folder? [y/N] ' b; echo \"deleted<$b>\"; sleep 30");
        await using var _ = window;
        var first = await UntilAsksAsync(window, id, "Run the tests?");

        // Answered at the computer meanwhile.
        await Ok(window, "process.input", new { processId = id, data = Convert.ToBase64String("n\r"u8) });
        var second = await UntilAsksAsync(window, id, "Delete the folder?");

        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "y\r", 1, place: first)));
        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "N\r", 1, place: second)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "deleted<N>");
    }

    [SkippableFact]
    public async Task WhatOneTypesAheadAtAQuestion_StaysWithIt()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "read -r -p 'Run the tests? [y/N] ' a; echo \"ran<$a>\"; sleep 30");
        await using var _ = window;
        var question = await UntilAsksAsync(window, id, "Run the tests?");

        foreach (var (key, i) in new[] { "y", "e", "s", "\r" }.Select((k, i) => (k, i)))
        {
            Assert.Equal(i + 1, TypedOf(await TypeAsync(window, id, key, i + 1, place: question)).GetProperty("through").GetInt64());
            // The screen is read again in between, and the line no longer looks like a question.
            await Ok(window, "process.listActivity", new { });
        }
        await UntilPrintedAsync(window, id, "ran<yes>");
    }

    /// <summary>An agent that says itself that it asks (OSC 7501), as agy does: nothing on its screen reads as a question.</summary>
    [SkippableFact]
    public async Task AnAnswerThatWaited_DoesNotGoToTheNextQuestionOfAnAgentThatStatesIt()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "s=$'\\e]7501;state=blocked:kind=question:app=agy\\a'; printf '%sfirst' \"$s\"; read -r a; printf '%ssecond' \"$s\"; read -r b; echo \"got<$b>\"; sleep 30");
        await using var _ = window;
        var first = await UntilAsksAsync(window, id, "first");

        await Ok(window, "process.input", new { processId = id, data = Convert.ToBase64String("1\r"u8) });
        var second = await UntilAsksAsync(window, id, "second");

        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "1\r", 1, place: first)));
        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "2\r", 1, place: second)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "got<2>");
    }

    /// <summary>The typist ends the first question themselves, so only the second one's beginning tells the two apart.</summary>
    [SkippableFact]
    public async Task AKeyKeptFromAQuestionTheTypistAnswered_DoesNotGoToTheNextOne()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "asks=$'\\e]7501;state=blocked:kind=question:app=agy\\a'; works=$'\\e]7501;state=working:app=agy\\a'; "
            + "printf '%sfirst' \"$asks\"; read -r a; printf '%sbusy' \"$works\"; read -r b; printf '%ssecond' \"$asks\"; read -r c; echo \"got<$c>\"; sleep 30");
        await using var _ = window;
        var first = await UntilAsksAsync(window, id, "first");

        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "1\r", 1, place: first)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "busy");
        Assert.Equal(2, TypedOf(await TypeAsync(window, id, "\r", 2, place: first)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "second");

        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "1\r", 3, place: first)));
    }

    /// <summary>
    /// A question that ends without a key, answered on its card for one. The first key typed after it is no answer to it: what
    /// waits behind that key goes to the same program.
    /// </summary>
    [SkippableFact]
    public async Task ALineTypedAfterAQuestionEndedWithoutAKey_StaysWithTheProgramThatGoesOn()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("over");
        var over = Path.Combine(temp.Path, "over");
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "printf '\\e]7501;state=blocked:kind=question:app=agy\\afirst'; until [ -e \"$0\" ]; do sleep 0.05; done; "
            + "printf '\\e]7501;state=working:app=agy\\abusy'; read -r a; echo \"got<$a>\"; sleep 30", over);
        await using var _ = window;
        await UntilAsksAsync(window, id, "first");
        await File.WriteAllTextAsync(over, "");
        await UntilPrintedAsync(window, id, "busy");
        await Ok(window, "process.listActivity", new { });
        var place = (await Ok(window, "process.typing", new { processId = id, typist = "block-1" })).GetProperty("place").GetString()!;
        Assert.EndsWith(".runs", place);

        Assert.Equal(place, TypedOf(await TypeAsync(window, id, "l", 1)).GetProperty("place").GetString());
        Assert.Equal(2, TypedOf(await TypeAsync(window, id, "s\r", 2, place: place)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "got<ls>");
    }

    /// <summary>The first question ends without a key and without a word, and the agent asks the next one: it asks all the time.</summary>
    [SkippableFact]
    public async Task AnAnswerThatWaited_DoesNotGoToTheNextQuestion_WhenNothingWasSaidBetweenTheTwo()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("next");
        var next = Path.Combine(temp.Path, "next");
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "asks=$'\\e]7501;state=blocked:kind=question:app=agy\\a'; printf '%sfirst' \"$asks\"; until [ -e \"$0\" ]; do sleep 0.05; done; "
            + "printf '%ssecond' \"$asks\"; read -r a; echo \"got<$a>\"; sleep 30", next);
        await using var _ = window;
        var first = await UntilAsksAsync(window, id, "first");
        await File.WriteAllTextAsync(next, "");
        var second = await UntilAsksAsync(window, id, "second");

        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "1\r", 1, place: first)));
        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "2\r", 1, place: second)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "got<2>");
    }

    /// <summary>A reading of the screen may be first to see the dialog, Claude's reminder repeats it; the next dialog is another one.</summary>
    [SkippableFact]
    public async Task AReminderOfAQuestion_IsTheSameQuestion_AndTheNextDialogIsNot()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "echo ready; read -r a; sleep 30");
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        void Says(string source, string evidence) =>
            managed.ReportLifecycle(ActivityClassifier.NeedsInput, source, evidence, DateTime.UtcNow);

        Says("hook:PermissionRequest", "Permission: Bash");
        var first = managed.TypingPlace("block-1");
        Assert.Contains(".asks", first);
        Says("hook:PermissionRequest", "Permission: Bash");
        Says(ManagedProcess.NotificationHookSource, "Claude needs your permission to use Bash");
        Says(ManagedProcess.NotificationHookSource, "Claude needs your permission to use Bash");
        Assert.Equal(first, managed.TypingPlace("block-1"));
        Says("hook:PermissionRequest", "Permission: Write");
        Assert.NotEqual(first, managed.TypingPlace("block-1"));
    }

    /// <summary>A terminal whose screen shows a dialog all the time, whatever is reported, and that prints once more when <paramref name="more"/> is there.</summary>
    private static async Task<(DaemonWireClient Window, string Id, ManagedProcess Managed, string Place)> StartDialogAsync(Daemon server, TestTempDir temp, string more)
    {
        var shown = Path.Combine(temp.Path, "shown");
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "stty -echo; until [ -e \"$0\" ]; do sleep 0.05; done; printf 'a dialog'; until [ -e \"$1\" ]; do sleep 0.05; done; printf ', another'; sleep 30",
            shown, more);
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        managed.MatchPrompt = (_, _, _) => new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Do you want to proceed?");
        await File.WriteAllTextAsync(shown, "");
        return (window, id, managed, await UntilAsksAsync(window, id, "a dialog"));
    }

    /// <summary>Claude says "working" between two permission questions, and the screen was never seen without a dialog.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheNextQuestion_IsAnotherPlace_WhenWorkWasReportedBetweenTheTwo(bool answeredHere)
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("work");
        var more = Path.Combine(temp.Path, "more");
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id, managed, first) = await StartDialogAsync(server, temp, more);
        await using var _ = window;
        void Says(string state, string source, string? evidence = null) => managed.ReportLifecycle(state, source, evidence, DateTime.UtcNow);

        Says(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Bash");
        Assert.Equal(first, managed.TypingPlace("block-1"));
        if (answeredHere) Assert.Equal(1, TypedOf(await TypeAsync(window, id, "1", 1, place: first)).GetProperty("through").GetInt64());
        Says(ActivityClassifier.Working, "hook:PostToolUse");
        Says(ActivityClassifier.Working, "hook:PreToolUse");
        // A reminder of the first one, late: it is no other question.
        if (!answeredHere) Says(ActivityClassifier.NeedsInput, ManagedProcess.NotificationHookSource, "Claude needs your permission to use Bash");
        Says(ActivityClassifier.Working, "hook:PreToolUse");
        Assert.Equal(ActivityClassifier.NeedsInput, managed.HandedState);
        Assert.Equal(first, managed.TypingPlace("block-1"));
        if (!answeredHere)
        {
            await File.WriteAllTextAsync(more, "");
            await UntilPrintedAsync(window, id, ", another");
        }

        Says(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Bash");
        Assert.NotEqual(first, managed.TypingPlace("block-1"));
        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "1", answeredHere ? 2 : 1, place: first)));
    }

    /// <summary>A key ended what was reported, the screen still shows a dialog, and the same words are reported again.</summary>
    [SkippableFact]
    public async Task TheNextReport_IsAnotherPlace_OnceAKeyAnsweredTheFirst()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("report");
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id, managed, first) = await StartDialogAsync(server, temp, Path.Combine(temp.Path, "more"));
        await using var _ = window;

        managed.ReportActivity(ActivityClassifier.NeedsInput, "Go on?", DateTime.UtcNow);
        Assert.Equal(first, managed.TypingPlace("block-1"));
        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "1", 1, place: first)).GetProperty("through").GetInt64());
        Assert.Equal(ActivityClassifier.NeedsInput, managed.HandedState);
        Assert.Equal(first, managed.TypingPlace("block-1"));
        managed.ReportActivity(ActivityClassifier.NeedsInput, "Go on?", DateTime.UtcNow);
        Assert.NotEqual(first, managed.TypingPlace("block-1"));
    }

    /// <summary>A hook stated the first question; the next one is known before its own hook arrives, which then says nothing new.</summary>
    [SkippableFact]
    public async Task ALateHook_IsAboutTheQuestionInForce_NotAnotherOneAfterAnEarlierHook()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "echo ready; read -r a; sleep 30");
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));

        managed.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Bash", DateTime.UtcNow);
        var first = managed.TypingPlace("block-1");
        managed.ReportActivity(ActivityClassifier.Working, null, DateTime.UtcNow);
        Assert.Equal(ActivityClassifier.Working, managed.HandedState);
        managed.ReportActivity(ActivityClassifier.NeedsInput, "Write the file?", DateTime.UtcNow);
        var second = managed.TypingPlace("block-1");
        Assert.NotEqual(first, second);

        managed.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Write", DateTime.UtcNow);
        Assert.Equal(second, managed.TypingPlace("block-1"));
        managed.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Read", DateTime.UtcNow);
        Assert.NotEqual(second, managed.TypingPlace("block-1"));
    }

    /// <summary>A card's question is open while the agent works on, and the agent then asks something in its terminal.</summary>
    [SkippableTheory]
    [InlineData("hook")]
    [InlineData("report")]
    public async Task AQuestionInTheTerminal_IsAnotherPlace_ThanTheCardThatIsOpen(string statedBy)
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "echo ready; read -r a; sleep 30");
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        void Asks()
        {
            if (statedBy == "hook") managed.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Bash", DateTime.UtcNow);
            else managed.ReportActivity(ActivityClassifier.NeedsInput, "Go on?", DateTime.UtcNow);
        }

        managed.BeginUserWait("card-1", "Which one?");
        var card = managed.TypingPlace("block-1");
        Assert.Contains(".asks", card);
        Asks();
        var dialog = managed.TypingPlace("block-1");
        Assert.NotEqual(card, dialog);
        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "1", 1, place: card)));
        Asks();
        Assert.Equal(dialog, managed.TypingPlace("block-1"));
    }

    /// <summary>A card's question is open, and the program draws a dialog without a word about it. The card may be over by the time the key comes.</summary>
    [SkippableTheory]
    [InlineData("open")]
    [InlineData("answered")]
    [InlineData("ran out")]
    [InlineData("open, and a question beside it was answered")]
    public async Task AKeyMeantForTheCardsPlace_DoesNotAnswerADialogThatOnlyTheScreenShows(string card)
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("card");
        var shown = Path.Combine(temp.Path, "shown");
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "stty -echo; echo ready; until [ -e \"$0\" ]; do sleep 0.05; done; printf 'a dialog'; sleep 30", shown);
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        managed.MatchPrompt = (_, tail, _) => tail?.Contains("a dialog", StringComparison.Ordinal) == true
            ? new ActivityClassifier.Verdict(ActivityClassifier.NeedsInput, "Do you want to proceed?") : ActivityClassifier.Verdict.UnknownVerdict;
        var wait = managed.BeginUserWait("card-1", "Which one?");
        var place = managed.TypingPlace("block-1")!;

        if (card.StartsWith("open, ", StringComparison.Ordinal))
        {
            managed.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Bash", DateTime.UtcNow);
            place = managed.TypingPlace("block-1")!;
        }

        // The card alone keeps nothing back.
        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "1", 1, place: place)).GetProperty("through").GetInt64());
        await File.WriteAllTextAsync(shown, "");
        await UntilPrintedAsync(window, id, "a dialog");
        // Read once the dialog has stood for a moment.
        managed.CurrentActivity(DateTime.UtcNow.AddSeconds(5));
        if (card == "answered") managed.SettleUserWait("card-1");
        if (card == "ran out") managed.EndUserWait(wait, answered: false, DateTime.UtcNow.AddSeconds(-10));
        Assert.Equal(ActivityClassifier.NeedsInput, managed.HandedState);
        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "1", 2, place: place)));

        managed.CurrentActivity(DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(ActivityClassifier.NeedsInput, managed.HandedState);
        if (card is "answered" or "ran out") Assert.NotEqual(place, managed.TypingPlace("block-1"));
    }

    /// <summary>The dialog is known before its hook arrives: that hook says nothing new.</summary>
    [SkippableFact]
    public async Task AHookThatArrivesAfterItsQuestionIsKnown_IsTheSameQuestion()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "read -r -p 'Run the tests? [y/N] ' a; sleep 30");
        await using var _ = window;
        var question = await UntilAsksAsync(window, id, "Run the tests?");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        managed.ReportLifecycle(ActivityClassifier.NeedsInput, "hook:PermissionRequest", "Permission: Bash", DateTime.UtcNow);
        Assert.Equal(question, managed.TypingPlace("block-1"));
    }

    /// <summary>Another input has been written, and what it did is still being noted: the key waits for that, and its user is not asked.</summary>
    [SkippableFact]
    public async Task AKeyThatWaited_WaitsForAnotherInputThatIsUnderWay()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "echo ready; read -r a; echo \"got<$a>\"; sleep 30");
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        await Ok(window, "process.listActivity", new { });
        // On a stalled machine the 100 ms below take longer than the second a key waits.
        managed.OtherInputWait = TestTimeouts.Hang;
        var place = managed.TypingPlace("block-1")!;
        using var written = new ManualResetEventSlim();
        using var noted = new ManualResetEventSlim();
        var first = 1;
        managed.UserTyped = typed => { if (Interlocked.Exchange(ref first, 0) == 1) { written.Set(); noted.Wait(TestTimeouts.Hang); } };
        var other = Task.Run(() => managed.WriteInput(Convert.ToBase64String("x"u8), fromUser: true));
        Assert.True(written.Wait(TestTimeouts.Hang));

        var key = TypeAsync(window, id, "y\r", 1, place: place);
        await Task.Delay(100);
        noted.Set();
        Assert.Equal(1, TypedOf(await key).GetProperty("through").GetInt64());
        Assert.Null(await other);
        await UntilPrintedAsync(window, id, "got<xy>");
    }

    /// <summary>Another program comes to the front after the key was let through, and before it is written.</summary>
    [SkippableFact]
    public async Task AKeyThatWaited_IsNotWritten_WhenItsPlaceIsGoneByTheTimeOfTheWrite()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c", "echo ready; read -r a; echo \"got<$a>\"; sleep 30");
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        await Ok(window, "process.listActivity", new { });
        managed.ForegroundReader = () => 100;
        var place = managed.TypingPlace("block-1")!;
        var looks = 0;
        managed.ForegroundReader = () => Interlocked.Increment(ref looks) == 1 ? 100 : 200;

        var refused = await TypeAsync(window, id, "y\r", 1, place: place);
        Assert.Equal("typed-elsewhere", CodeOf(refused));
        Assert.Equal(0, refused.GetProperty("error").GetProperty("data").GetProperty("typed").GetProperty("through").GetInt64());

        // It is the next one still, once the user has said where it goes.
        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "n\r", 1)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "got<n>");
    }

    /// <summary>The program still says that it works, and its first question was the typist's own to answer.</summary>
    [SkippableFact]
    public async Task AKeyKeptFromAnAnsweredQuestion_DoesNotAnswerOneThatOnlyTheScreenShows()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "printf '\\e]7501;state=blocked:kind=question:app=agy\\afirst'; read -r a; "
            + "printf '\\e]7501;state=working:app=agy\\a'; read -r -p 'Delete the folder? [y/N] ' b; echo \"deleted<$b>\"; sleep 30");
        await using var _ = window;
        var first = await UntilAsksAsync(window, id, "first");

        Assert.Equal(1, TypedOf(await TypeAsync(window, id, "1\r", 1, place: first)).GetProperty("through").GetInt64());
        await UntilPrintedAsync(window, id, "Delete the folder?");

        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "y\r", 2, place: first)));
    }

    /// <summary>A question read off the screen is reported only after a moment without output. A kept key does not slip in before that.</summary>
    [SkippableFact]
    public async Task AKeyThatWaited_DoesNotAnswerAQuestionThatWasJustDrawn()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-c",
            "echo ready; read -r a; read -r -p 'Delete the folder? [y/N] ' b; echo \"deleted<$b>\"; sleep 30");
        await using var _ = window;
        await UntilPrintedAsync(window, id, "ready");
        var place = (await Ok(window, "process.typing", new { processId = id, typist = "block-1" })).GetProperty("place").GetString();
        Assert.EndsWith(".runs", place);

        await Ok(window, "process.input", new { processId = id, data = Convert.ToBase64String("go\r"u8) });
        await UntilPrintedAsync(window, id, "Delete the folder?");

        Assert.Equal("typed-elsewhere", CodeOf(await TypeAsync(window, id, "y\r", 1, place: place)));
    }

    private static async Task UntilPrintedAsync(DaemonWireClient window, string processId, string text)
    {
        using var hang = TestTimeouts.HangToken();
        while (!OutputOf(window, processId).Contains(text)) await Task.Delay(20, hang.Token);
    }

    /// <summary>The place of a question, once the session server has seen that it is one.</summary>
    private static async Task<string> UntilAsksAsync(DaemonWireClient window, string processId, string question)
    {
        await UntilPrintedAsync(window, processId, question);
        using var hang = TestTimeouts.HangToken();
        while (true)
        {
            await Ok(window, "process.listActivity", new { });
            var place = (await Ok(window, "process.typing", new { processId, typist = "block-1" })).GetProperty("place").GetString();
            if (place?.Contains(".asks") == true) return place;
            await Task.Delay(20, hang.Token);
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALineSomebodyElseTypes_TakesTheProofFromTheWindow_BeforeItsOutput(bool typedBefore)
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-i");
        await using var _ = window;
        await UntilShowsAsync(window, id, "shown");
        if (typedBefore)
        {
            Assert.Equal("shown", TypedOf(await TypeAsync(window, id, ": ", 1)).GetProperty("shows").GetString());
            await UntilAsync(() => ShownThrough(window, id) == 1, "the letters were never shown");
        }
        Assert.Equal("shown", (await Ok(window, "process.typing", new { processId = id, typist = "block-1" })).GetProperty("shows").GetString());

        var before = window.Notifications().Count();
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        Assert.Null(managed.WriteInput(Convert.ToBase64String("; read -s -p Pass:word: x\r"u8[(typedBefore ? 0 : 2)..])));
        // Once as the line was echoed, once as the question.
        await UntilAsync(() => OutputOf(window, id).Split("Pass:word:").Length > 2, "the question never came");
        await UntilShowsAsync(window, id, "hidden");

        var since = window.Notifications().Skip(before).ToList();
        var asks = since.FindIndex(n => n.GetProperty("method").GetString() == "process.output"
            && Encoding.UTF8.GetString(Convert.FromBase64String(n.GetProperty("params").GetProperty("data").GetString()!)).Contains('\n'));
        var told = since.Take(asks).LastOrDefault(n => IsTyped(n, id));
        Assert.True(told.ValueKind == JsonValueKind.Object, "the window got the output with no word before it");
        Assert.NotEqual("shown", told.GetProperty("params").GetProperty("shows").GetString());

        // A key that comes twice is answered with how it is now, not with a guess.
        Assert.Equal("hidden", TypedOf(await TypeAsync(window, id, "h", 2 - (typedBefore ? 0 : 1))).GetProperty("shows").GetString());
        var again = await TypeAsync(window, id, "h", 2 - (typedBefore ? 0 : 1), again: true);
        Assert.True(again.GetProperty("result").GetProperty("duplicate").GetBoolean());
        Assert.Equal("hidden", TypedOf(again).GetProperty("shows").GetString());
    }

    /// <summary>
    /// Reads its keys late and draws its box and spinner as Claude Code does. It reads nothing while the file $1 is there, and asks for
    /// a key in the same box while $1.asks is. A read that fails may still have a key: bash 5.2 on a busy host reads it, finds its
    /// time over and reports that. So the key is taken whatever the read says; without one it is empty.
    /// A frame has no line end in it: bash writes what it prints line by line to a terminal, and the session server then now and then
    /// read a frame up to the row of the box and no further, which is no box yet.
    /// </summary>
    private const string LateClaude = """
        #!/bin/bash
        stty -echo -icanon -icrnl min 1 time 0
        rule=$(printf '─%.0s' {1..60}); text=; n=0
        draw() { n=$((n+1)); printf '\e[?25l\e[H\e[2J%s (%ss)\e[2;1H%s\e[3;1H❯ %s\e[7m \e[0m\e[4;1H%s\e[5;1H  ? for shortcuts' "$title" "$n" "$rule" "$text" "$rule"; }
        while :; do
          title='✻ Working…'
          if [ -e "$1.asks" ]; then title='Paste your API key'; text=; fi
          draw
          if [ -e "$1" ]; then sleep 0.05
          else IFS= read -rsN1 -t 0.05 key; text+=$key; fi
        done
        """;

    /// <summary>The first case: the link and the session server answer at once, and the agent on the starved host does not.</summary>
    [SkippableFact]
    public async Task AnAgentThatReadsLate_ShowsAKeyOnlyWhenItsBoxDoes_AndTheWindowHearsItFirst()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("late-claude");
        var folder = temp.Path;
        var (claude, starved) = (Path.Combine(folder, "claude"), Path.Combine(folder, "starved"));
        await File.WriteAllTextAsync(claude, LateClaude.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartProgramAsync(server, claude, starved);
        await using var _ = window;
        await UntilAsync(() => OutputOf(window, id).Contains("shortcuts"), "the agent never drew");

        await TypeAsync(window, id, "h", 1);
        await UntilAsync(() => ShownThrough(window, id) == 1, "h was never shown");
        await UntilShowsAsync(window, id, "box");

        await File.WriteAllTextAsync(starved, "");
        // A frame that began before the file was there may still read one key.
        var frames = Frames(window, id);
        await UntilAsync(() => Frames(window, id) >= frames + 3, "it stopped drawing");
        Assert.Equal(2, TypedOf(await TypeAsync(window, id, "el", 2)).GetProperty("through").GetInt64());
        Assert.Equal(3, TypedOf(await TypeAsync(window, id, "lo", 3)).GetProperty("through").GetInt64());
        frames = Frames(window, id);
        await UntilAsync(() => Frames(window, id) >= frames + 8, "it stopped drawing");
        Assert.Equal(1, ShownThrough(window, id));
        var stand = await Ok(window, "process.typing", new { processId = id, typist = "block-1" });
        Assert.Equal(1, stand.GetProperty("shown").GetProperty("through").GetInt64());
        Assert.Equal("box", stand.GetProperty("shows").GetString());
        Assert.Equal("❯ h", stand.GetProperty("at").GetProperty("before").GetString());
        Assert.Equal(3, stand.GetProperty("at").GetProperty("col").GetInt32());

        File.Delete(starved);
        await UntilAsync(() => ShownThrough(window, id) == 3, "the rest was never shown");
        await UntilAsync(() => OutputOf(window, id).Contains("❯ hello"), "the window never got the box");
        // The window takes its own letters away before the program's arrive: never both.
        var all = window.Notifications().ToList();
        Assert.InRange(all.FindIndex(n => IsTyped(n, id) && n.GetProperty("params").GetProperty("through").GetInt64() == 3), 0,
            all.FindIndex(n => n.GetProperty("method").GetString() == "process.output"
                && Encoding.UTF8.GetString(Convert.FromBase64String(n.GetProperty("params").GetProperty("data").GetString()!)).Contains("❯ hello")));
    }

    /// <summary>
    /// The agent puts its own box for a key where its message box was, with the same sign, and hangs before it reads or masks anything.
    /// All of the key would show if a box that has shown a letter were proof enough.
    /// </summary>
    [SkippableFact]
    public async Task AnAgentThatAsksForAKeyInTheSameBoxAndHangs_GetsACountOnly_AndTheWindowHearsItFirst()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("late-claude-asks");
        var (window, id, starved) = await StartLateAgentAsync(temp, "claude");
        await using var _ = window;
        await TypeAsync(window, id, "h", 1);
        await UntilShowsAsync(window, id, "box");
        await File.WriteAllTextAsync(starved, "");
        var frames = Frames(window, id);
        await UntilAsync(() => Frames(window, id) >= frames + 3, "it stopped drawing");
        await File.WriteAllTextAsync(starved + ".asks", "");
        await UntilAsync(() => OutputOf(window, id).Contains("Paste your API key"), "it never asked");

        await CountOnlyAsync(window, id, "hunter2", 2);
        var all = window.Notifications().ToList();
        var asks = all.FindIndex(n => n.GetProperty("method").GetString() == "process.output"
            && Encoding.UTF8.GetString(Convert.FromBase64String(n.GetProperty("params").GetProperty("data").GetString()!)).Contains("Paste your"));
        Assert.NotEqual("box", all.Take(asks).Last(n => IsTyped(n, id)).GetProperty("params").GetProperty("shows").GetString());
    }

    /// <summary>The same screen from an agent whose message box is not known: a count, though its box shows every letter.</summary>
    [SkippableFact]
    public async Task AnAgentWhoseBoxIsNotKnown_GetsACountOnly()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("late-codex");
        var (window, id, _) = await StartLateAgentAsync(temp, "codex");
        await using var __ = window;
        await TypeAsync(window, id, "h", 1);
        await UntilAsync(() => ShownThrough(window, id) == 1, "h was never shown");
        await CountOnlyAsync(window, id, "i", 2);
        Assert.DoesNotContain(window.Notifications(), n => IsTyped(n, id) && n.GetProperty("params").GetProperty("shows").GetString() is "box" or "shown");
    }

    /// <summary>Another program comes to the front, and the box of the one before is still on the screen.</summary>
    [SkippableFact]
    public async Task ABoxThatAnotherProgramLeftBehind_IsNoProof()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("late-claude-left");
        var (window, id, _) = await StartLateAgentAsync(temp, "claude");
        await using var __ = window;
        await TypeAsync(window, id, "h", 1);
        await UntilShowsAsync(window, id, "box");
        Assert.True(_server!.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        managed.ForegroundReader = () => 999_999;
        Assert.NotEqual("box", (await Ok(window, "process.typing", new { processId = id })).GetProperty("shows").GetString());
    }

    /// <summary>What looks like the shell's prompt, under a line that asks for a token: the shell has not marked it, so it is no proof.</summary>
    [SkippableFact]
    public async Task APromptUnderAWordForASecret_IsNoProof()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-i");
        await using var _ = window;
        await UntilShowsAsync(window, id, "shown");
        await TypeAsync(window, id, "echo Enter your token\r", 1);
        await UntilAsync(() => Regex.IsMatch(OutputOf(window, id), @"[\r\n]Enter your token\r\n[^\n]*\$ "), "the shell never came back");
        for (var i = 0; i < 15; i++)
        {
            Assert.NotEqual("shown", (await Ok(window, "process.typing", new { processId = id })).GetProperty("shows").GetString());
            await Task.Delay(20);
        }
        await TypeAsync(window, id, "echo fine\r", 2);
        await UntilShowsAsync(window, id, "shown");
    }

    /// <summary>The fake under the agent's name, once it has drawn. Its session server ends with the window's test.</summary>
    private async Task<(DaemonWireClient Window, string Id, string Starved)> StartLateAgentAsync(TestTempDir temp, string agent)
    {
        var (program, starved) = (Path.Combine(temp.Path, agent), Path.Combine(temp.Path, "starved"));
        await File.WriteAllTextAsync(program, LateClaude.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartProgramAsync(_server, program, starved);
        await UntilAsync(() => OutputOf(window, id).Contains("shortcuts"), "the agent never drew");
        return (window, id, starved);
    }

    private Daemon? _server;
    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() { if (_server is not null) await _server.DisposeAsync(); }

    private static bool IsTyped(JsonElement n, string processId) =>
        n.GetProperty("method").GetString() == "process.typed" && n.GetProperty("params").GetProperty("processId").GetString() == processId;

    private static long ShownThrough(DaemonWireClient window, string processId) => window.Notifications()
        .Where(n => IsTyped(n, processId)).Select(n => n.GetProperty("params").GetProperty("through").GetInt64()).LastOrDefault();

    private static int Frames(DaemonWireClient window, string processId) => OutputOf(window, processId).Split("shortcuts").Length;

    private static async Task UntilAsync(Func<bool> holds, string otherwise)
    {
        using var hang = TestTimeouts.HangToken();
        while (!holds())
        {
            Assert.False(hang.IsCancellationRequested, otherwise);
            await Task.Delay(20);
        }
    }

    /// <summary>A password typed blind into a shell too slow to have read the line before it: its old prompt is still on the screen.</summary>
    [SkippableFact]
    public async Task WhatIsTypedBehindAnEnterTheShellHasNotRead_IsNotShown_AndItsPromptIsProofAgain()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-i");
        await using var _ = window;
        await UntilShowsAsync(window, id, "shown");
        await TypeAsync(window, id, "echo pid=$$=$PPID=\r", 1);
        var said = Match.Empty;
        await UntilAsync(() => (said = Regex.Match(OutputOf(window, id), @"pid=(\d+)=(\d+)=")).Success, "the shell never said its pid");
        var (shell, parent) = (int.Parse(said.Groups[1].Value), int.Parse(said.Groups[2].Value));
        // The link may go away now: the window is told that the prompt is back without typing anything.
        await UntilAsync(() => window.Notifications().LastOrDefault(n => IsTyped(n, id)) is { ValueKind: JsonValueKind.Object } last
            && last.GetProperty("params").GetProperty("shows").GetString() == "shown", "the window was never told of the prompt");

        // Starved, not suspended: its job-control parent must not notice, or it takes the terminal back.
        Assert.NotEqual(Environment.ProcessId, parent);
        Assert.True(server.ProcessHandlerForTests.TryGetLiveProcess(id, out var managed));
        managed.StoppedProbe = _ => false;
        const int kill = 9, stop = 19;
        Assert.True(UnixSignal.Send(parent, stop) && UnixSignal.Send(shell, stop));
        try
        {
            Assert.Equal("shown", TypedOf(await TypeAsync(window, id, "read -s x", 2)).GetProperty("shows").GetString());
            Assert.Equal("unknown", TypedOf(await TypeAsync(window, id, "\r", 3)).GetProperty("shows").GetString());
            Assert.Equal("unknown", TypedOf(await TypeAsync(window, id, "hunter2", 4)).GetProperty("shows").GetString());
            var stand = await Ok(window, "process.typing", new { processId = id, typist = "block-1" });
            Assert.Equal("unknown", stand.GetProperty("shows").GetString());
            Assert.False(stand.TryGetProperty("at", out var at), $"it said where: {at}");
            Assert.Equal(1, stand.GetProperty("shown").GetProperty("through").GetInt64());
            Assert.Equal(5, TypedOf(await TypeAsync(window, id, "\u0003", 5)).GetProperty("through").GetInt64());
        }
        finally
        {
            UnixSignal.Send(shell, kill);
            UnixSignal.Send(parent, kill);
        }
    }

    /// <summary>The same in an agent's box: "/exit", Enter, and what a later program would hide.</summary>
    [SkippableFact]
    public async Task WhatIsTypedBehindAnEnterTheAgentHasNotRead_IsNotShown()
    {
        SkipUnlessLinux();
        using var temp = TestTempDir.Create("late-claude-exit");
        var (claude, starved) = (Path.Combine(temp.Path, "claude"), Path.Combine(temp.Path, "starved"));
        await File.WriteAllTextAsync(claude, LateClaude.ReplaceLineEndings("\n"));
        File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartProgramAsync(server, claude, starved);
        await using var _ = window;
        await UntilAsync(() => OutputOf(window, id).Contains("shortcuts"), "the agent never drew");
        await TypeAsync(window, id, "h", 1);
        await UntilShowsAsync(window, id, "box");
        await File.WriteAllTextAsync(starved, "");
        var frames = Frames(window, id);
        await UntilAsync(() => Frames(window, id) >= frames + 3, "it stopped drawing");

        Assert.Equal("box", TypedOf(await TypeAsync(window, id, "i", 2)).GetProperty("shows").GetString());
        Assert.Equal("unknown", TypedOf(await TypeAsync(window, id, "\r", 3)).GetProperty("shows").GetString());
        Assert.Equal("unknown", TypedOf(await TypeAsync(window, id, "hunter2", 4)).GetProperty("shows").GetString());
        Assert.Equal("unknown", (await Ok(window, "process.typing", new { processId = id })).GetProperty("shows").GetString());
    }

    /// <summary>What "normal" is, for the page's 250 ms: key to answer and key to echo at an idle shell prompt.</summary>
    [SkippableFact]
    public async Task Measured_KeyToAnswer_AndKeyToEcho()
    {
        SkipUnlessLinux();
        await using var server = Daemon.CreateIsolatedForTests();
        var (window, id) = await StartAsync(server, "--norc", "--noprofile", "-i");
        await using var _ = window;
        await UntilShowsAsync(window, id, "shown");
        List<double> answers = [], echoes = [];
        for (var i = 1; i <= 200; i++)
        {
            var before = OutputOf(window, id).Length;
            var clock = Stopwatch.StartNew();
            Assert.Equal(i, TypedOf(await TypeAsync(window, id, i % 2 == 1 ? "a" : "\u007f", i)).GetProperty("through").GetInt64());
            answers.Add(clock.Elapsed.TotalMilliseconds);
            while (OutputOf(window, id).Length == before && clock.Elapsed < TestTimeouts.Hang) await Task.Delay(1);
            echoes.Add(clock.Elapsed.TotalMilliseconds);
        }
        foreach (var (what, ms) in new[] { ("answer", answers), ("echo", echoes) })
        {
            ms.Sort();
            output.WriteLine($"MEASURED key to {what}: p50 {ms[100]:F1} ms, p95 {ms[190]:F1} ms, max {ms[^1]:F1} ms");
        }
    }
}

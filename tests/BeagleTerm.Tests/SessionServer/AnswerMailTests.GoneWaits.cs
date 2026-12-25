using System.Reflection;
using System.Text.Json;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.SessionServer.Surfaces;
using BeagleTerm.Tests.Helpers;
using Daemon = BeagleTerm.SessionServer.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// A wait that is over, or whose connection is gone, hears nothing: the user's answer is then in the asker's mailbox, as when
/// nobody waited. tests/Statewalk/models/checked/answer-after-the-wait.kdl.
/// </summary>
public sealed partial class AnswerMailTests
{
    private static T Handler<T>(Daemon daemon, string field) =>
        (T)typeof(Daemon).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(daemon)!;

    private static async Task<string> OnlyMailAsync(Rig rig)
    {
        var mail = Result(await rig.Terminal.RequestAsync("msg.recv",
            new { callerToken = rig.Token, peek = true, waitMs = 60_000 }), "msg.recv").GetProperty("messages");
        return Assert.Single(mail.EnumerateArray().ToArray()).GetProperty("text").GetString()!;
    }

    private static async Task DismissAsync(Rig rig, string id) =>
        Result(await rig.Window.RequestAsync("post.dismiss", new { ids = new[] { id } }), "post.dismiss");

    [SkippableTheory]
    [InlineData("notice.waitAction", false, false)]
    [InlineData("notice.waitAction", false, true)]
    [InlineData("surface.waitEvent", false, false)]
    [InlineData("surface.waitEvent", true, false)]
    public async Task WhatTheUserDoesWhenAWaitsConnectionIsGone_IsMailed(string method, bool acknowledges, bool dismisses)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        await using var waiter = await DaemonWireClient.ConnectAsync(rig.Server);
        object ask = method == "notice.waitAction" ? new { callerToken = rig.Token, id, timeoutMs = 600_000 }
            : acknowledges ? new { callerToken = rig.Token, surfaceId = thread, waitMs = 600_000, ack = Array.Empty<string>() }
            : new { callerToken = rig.Token, surfaceId = thread, waitMs = 600_000 };
        var pending = waiter.RequestAsync(method, ask);
        _ = pending.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // its connection is closed under it

        UntilWaitedOn(rig, id, thread);

        var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Server.ClientDisconnectObservedForTest = () => gone.TrySetResult();
        waiter.HangUp();
        await gone.Task.WaitAsync(TestTimeouts.Hang);
        if (dismisses) await DismissAsync(rig, id);
        else await rig.AnswerAsync(id);

        Assert.Contains(dismisses ? "The user dismissed" : "\"Postgres\" (pg)", await OnlyMailAsync(rig));
        Assert.Equal(1, await rig.UnheardAsync(thread));
    }

    /// <summary>An action notice without buttons asks in its text; that the user put it away reaches its asker like any other.</summary>
    [SkippableFact]
    public async Task ADismissedQuestionWrittenIntoTheText_IsMailed()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var id = Result(await rig.Terminal.RequestAsync("notice.post",
            new { callerToken = rig.Token, scope = "host", kind = "action", title = "Tell me which port" }), "notice.post")
            .GetProperty("post").GetProperty("id").GetString()!;

        await DismissAsync(rig, id);

        Assert.Contains("The user dismissed \"Tell me which port\"", await OnlyMailAsync(rig));
    }

    [SkippableFact]
    public async Task ADismissalAsTheWaitTimesOut_IsMailed()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, _) = await rig.AskAsync();
        // The daemon has decided the wait is over, and its reply is not out yet: the user dismisses the question now.
        await using var waiter = await DaemonWireClient.ConnectAsync(rig.Server, beforeLine: (_, line) =>
        {
            if (line.Contains("\"timedOut\":true")) Assert.True(DismissAsync(rig, id).Wait(TestTimeouts.Hang), "the dismissal was not taken");
        });

        var reply = Result(await waiter.RequestAsync("notice.waitAction",
            new { callerToken = rig.Token, id, timeoutMs = 50 }), "notice.waitAction");

        Assert.True(reply.GetProperty("timedOut").GetBoolean());
        Assert.Contains("The user dismissed", await OnlyMailAsync(rig));
    }

    /// <summary>The agent reads its mail as the wait gives it the answer that is in there: it is told once.</summary>
    [SkippableFact]
    public async Task AnAnswerThatIsBeingGiven_IsNotInTheMailboxToo()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        await rig.AnswerAsync(id);
        Assert.Single(await rig.MailAsync());
        (int Mail, int Unheard)? then = null;
        await using var waiter = await DaemonWireClient.ConnectAsync(rig.Server, beforeLine: (_, line) =>
        {
            if (!line.Contains("\"actionId\"")) return;
            var look = Task.Run(async () => ((await rig.MailAsync()).Length, await rig.UnheardAsync(thread)));
            Assert.True(look.Wait(TestTimeouts.Hang), "the mailbox did not answer");
            then = look.Result;
        });

        Result(await waiter.RequestAsync("notice.waitAction", new { callerToken = rig.Token, id, timeoutMs = 1000 }), "notice.waitAction");

        Assert.Equal((0, 0), then);
    }

    private static object WaitFor(string method, Rig rig, string id, string thread) => method == "notice.waitAction"
        ? new { callerToken = rig.Token, id, timeoutMs = 600_000 }
        : new { callerToken = rig.Token, surfaceId = thread, waitMs = 600_000 };

    private static void UntilWaitedOn(Rig rig, string id, string thread)
    {
        var posts = Handler<PostRpcHandler>(rig.Server, "_noticeHandler");
        var surfaces = Handler<SurfaceRpcHandler>(rig.Server, "_surfaceHandler").Store;
        Assert.True(SpinWait.SpinUntil(() => posts.IsWaitedOn(id) || surfaces.IsWaitedOn(rig.ProcessId, thread), TestTimeouts.Hang),
            "the wait never began");
    }

    /// <summary>The answer wakes the wait, whose reply is being written before the daemon gets to mailing the answer: it is not mailed.</summary>
    [SkippableTheory]
    [InlineData("notice.waitAction")]
    [InlineData("surface.waitEvent")]
    public async Task AnAnswerWhoseWaitIsAlreadyBeingTold_IsNotMailed(string method)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int? mail = null;
        await using var waiter = await DaemonWireClient.ConnectAsync(rig.Server, beforeLine: (_, line) =>
        {
            if (!line.Contains("\"actionId\"")) return;
            writing.TrySetResult();
            Assert.True(answered.Task.Wait(TestTimeouts.Hang), "the answer was never done with");
            var look = Task.Run(rig.MailAsync);
            Assert.True(look.Wait(TestTimeouts.Hang), "the mailbox did not answer");
            mail = look.Result.Length;
        });
        // Between waking the wait and mailing the answer (AnswerDelivery.Deliver).
        var delivery = Handler<PostRpcHandler>(rig.Server, "_noticeHandler").Delivery;
        var told = delivery.Answered;
        delivery.Answered = owner =>
        {
            told?.Invoke(owner);
            Assert.True(writing.Task.Wait(TestTimeouts.Hang), "the wait's reply was never written");
        };
        var pending = waiter.RequestAsync(method, WaitFor(method, rig, id, thread));
        UntilWaitedOn(rig, id, thread);

        await rig.AnswerAsync(id);
        answered.SetResult();
        Result(await pending, method);

        Assert.Equal(0, mail);
        Assert.Empty(await rig.MailAsync());
    }

    /// <summary>The reply cannot be written: the answer is offered to the next wait again, and it is in the mailbox.</summary>
    [SkippableTheory]
    [InlineData("notice.waitAction")]
    [InlineData("surface.waitEvent")]
    public async Task AnAnswerWhoseReplyCannotBeWritten_IsMailed(string method)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        var broke = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var waiter = await DaemonWireClient.ConnectAsync(rig.Server, beforeLine: (_, line) =>
        {
            if (!line.Contains("\"actionId\"")) return;
            broke.TrySetResult();
            throw new IOException("the connection broke");
        });
        var pending = waiter.RequestAsync(method, WaitFor(method, rig, id, thread));
        _ = pending.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // never answered
        var delivery = Handler<PostRpcHandler>(rig.Server, "_noticeHandler").Delivery;
        UntilWaitedOn(rig, id, thread);

        await rig.AnswerAsync(id);
        await broke.Task.WaitAsync(TestTimeouts.Hang);
        // The claim ends a moment after the write failed.
        var surfaces = Handler<SurfaceRpcHandler>(rig.Server, "_surfaceHandler").Store;
        var act = Assert.Single(delivery.Posts.Answers.Read(rig.ProcessId)!).EventId;
        Assert.True(SpinWait.SpinUntil(() => !surfaces.IsBeingGiven(rig.ProcessId, act), TestTimeouts.Hang), "the answer stayed claimed");

        Assert.Contains("\"Postgres\" (pg)", await OnlyMailAsync(rig));
        Assert.Equal(1, await rig.UnheardAsync(thread));
    }

    /// <summary>Another window dismisses the question, and this one's answer arrives while its asker is being told.</summary>
    [SkippableFact]
    public async Task AnAnswerWhileTheDismissalIsTold_IsRefused()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/bin/bash"), "the terminal is bash");
        await using var rig = await Rig.StartAsync();
        var (id, thread) = await rig.AskAsync();
        var delivery = Handler<PostRpcHandler>(rig.Server, "_noticeHandler").Delivery;
        var settled = delivery.QuestionSettled;
        AnswerDelivery.Result? answered = null;
        delivery.QuestionSettled = (owner, asked) =>
        {
            settled?.Invoke(owner, asked);
            answered ??= delivery.Deliver(owner, asked, "pg", null, postId: id).Result;
        };

        Assert.True(delivery.Dismiss(rig.ProcessId, thread));

        Assert.Equal(AnswerDelivery.Result.Answered, answered);
        Assert.Contains("The user dismissed", await OnlyMailAsync(rig));
    }
}

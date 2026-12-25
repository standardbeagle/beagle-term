using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.FirstTask;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.StartPage;

/// <summary>
/// Who may ask <c>firstTask.*</c>, and whose work is the person's. When the question may show is
/// tests/Statewalk/models/first-task-question.kdl.
/// </summary>
public sealed class FirstTaskRpcHandlerTests
{
    private readonly FirstTaskRecord _record = new(null);

    private FirstTaskRpcHandler Handler(bool mayForget = false) => new(_record, (_, _, _) => true, (_, _) => { }, mayForget);

    private static JsonRpcRequest Request(string method, object args) => JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;

    private static ServerClient Client(Stream? output = null) =>
        new(new StreamReader(new MemoryStream()), new StreamWriter(output ?? new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });

    private static async Task<JsonElement> Ask(FirstTaskRpcHandler handler, string method, object args)
    {
        var output = new MemoryStream();
        await using var client = Client(output);
        await handler.HandleAsync(method, client, Request(method, args), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    [Theory]
    [InlineData(FirstTaskRpcHandler.Get)]
    [InlineData(FirstTaskRpcHandler.NoteMethod)]
    public async Task OnlyAWindowOnThisComputer_IsAnswered(string method)
    {
        foreach (var args in new object[] { new { open = true }, new { window = true, remote = true, open = true } })
            Assert.Equal("not-window", (await Ask(Handler(), method, args)).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.False(_record.Happened);
    }

    [Fact]
    public async Task ATaskOnAnotherHost_IsNotedByTheWindow()
    {
        await Ask(Handler(), FirstTaskRpcHandler.NoteMethod, new { window = true });
        var said = (await Ask(Handler(), FirstTaskRpcHandler.Get, new { window = true, open = true })).GetProperty("result");
        Assert.True(said.GetProperty("mayAsk").GetBoolean());
        // Not said to be open: not asked.
        Assert.False((await Ask(Handler(), FirstTaskRpcHandler.Get, new { window = true })).GetProperty("result").GetProperty("mayAsk").GetBoolean());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task StartingOver_IsForTestsOnly(bool mayForget, bool stillHappened)
    {
        _record.Note();
        var said = (await Ask(Handler(mayForget), FirstTaskRpcHandler.Get, new { window = true, open = true, forget = true })).GetProperty("result");
        Assert.Equal(stillHappened, said.GetProperty("happened").GetBoolean());
    }

    public static TheoryData<object, bool, bool> Starts => new()
    {
        { new { command = "ls" }, true, true },
        { new { command = "ls", launch = "template" }, true, false },
        { new { command = "ls", launch = "template", byUser = true }, true, true },
        { new { command = "ls", onBehalfOf = "p1" }, true, false },
        { new { command = "ls", callerToken = "not-a-real-one" }, true, false },
        { new { command = "ls" }, false, false },
    };

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task OnlyWhatThePersonStarted_IsWatched(object args, bool window, bool watched)
    {
        await using var client = Client();
        if (window) client.TryDeclareWindow();
        Assert.Equal(watched, Handler().WatchFor(client, Request("process.spawn", args)) is not null);
    }

    /// <summary>Two windows subscribed to one daemon, as two computers are to a host they share.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATaskIsToldToTheWindowThatStartedIt_Once_AndToNoOther(bool theRecordIsOld)
    {
        // A host that has been worked on for long still tells a computer that is new.
        if (theRecordIsOld) _record.Note();
        var feed = new DesktopChangeFeed();
        var handler = new FirstTaskRpcHandler(_record, feed.NotifyWindow, (method, payload) => feed.NotifyWindows(method, payload), mayForget: false);
        var heard = new System.Collections.Concurrent.ConcurrentQueue<(string Window, string Line)>();
        await using var mine = Client();
        await using var other = Client();
        foreach (var (client, name) in new[] { (mine, "mine"), (other, "other") })
        {
            client.TryDeclareWindow();
            Assert.True(feed.Subscribe(client.Id, true, line => { heard.Enqueue((name, line)); return Task.CompletedTask; }));
        }

        var done = handler.WatchFor(mine, Request("sm.exec", new { command = "ls" }))!;
        done();
        done();
        // A line to everybody, which each reads after whatever it was sent before.
        await Ask(handler, FirstTaskRpcHandler.NoteMethod, new { window = true });
        Assert.True(SpinWait.SpinUntil(() => heard.Count(h => h.Line.Contains(FirstTaskRpcHandler.Noted)) == 2, TestTimeouts.Hang));
        Assert.Equal("mine", Assert.Single(heard, h => h.Line.Contains(FirstTaskRpcHandler.Happened)).Window);
        Assert.True(_record.Happened);
    }

    [Fact]
    public async Task AWindowThatDidNotListen_IsToldOfTheNextTask()
    {
        var (listens, told) = (false, 0);
        var handler = new FirstTaskRpcHandler(_record, (_, _, _) => { if (listens) told++; return listens; }, (_, _) => { }, mayForget: false);
        await using var client = Client();
        client.TryDeclareWindow();
        var done = handler.WatchFor(client, Request("sm.exec", new { command = "ls" }))!;
        done();
        listens = true;
        done();
        done();
        Assert.Equal(1, told);
    }

    /// <summary>
    /// Nothing is on disk until the window asks a question that is open and due. A window whose statistics are withheld, off by
    /// the environment, answered or closed never asks (TelemetryAskNowTests), and nobody asks on another computer's host.
    /// </summary>
    [Fact]
    public void ItIsKeptOnlyOnceTheQuestionIsDue()
    {
        var file = TestTemp.NewPath("first-task-");
        var record = new FirstTaskRecord(file);
        Assert.False(record.MayAsk(open: true));
        record.Note();
        Assert.False(record.MayAsk(open: false));
        Assert.False(File.Exists(file));
        Assert.False(new FirstTaskRecord(file).Happened);

        Assert.True(record.MayAsk(open: true));
        Assert.True(File.Exists(file));
        Assert.True(new FirstTaskRecord(file).Happened);
        File.Delete(file);
    }

    /// <summary>A remote host's session server keeps nothing, whoever asks it; the local one does.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARemoteSessionServer_KeepsNoFile(bool local)
    {
        await using var server = local
            ? new BeagleTerm.SessionServer.SessionServer(47001) : BeagleTerm.SessionServer.SessionServer.CreateIsolatedForTests();
        var handler = server.FirstTaskForTests;
        await Ask(handler, FirstTaskRpcHandler.NoteMethod, new { window = true });
        var said = (await Ask(handler, FirstTaskRpcHandler.Get, new { window = true, open = true })).GetProperty("result");
        Assert.True(said.GetProperty("mayAsk").GetBoolean());
        Assert.Equal(local, File.Exists(Path.Combine(server.IsolatedStateRootForTests!, "first-task")));
    }

    [Fact]
    public void ARecordThatCannotBeKept_DoesNotStopTheQuestion()
    {
        // A file where the folder should be: nothing can be written under it.
        var file = TestTemp.NewPath("first-task-");
        File.WriteAllText(file, "");
        var record = new FirstTaskRecord(Path.Combine(file, "first-task"));
        record.Note();
        Assert.True(record.MayAsk(open: true));
        File.Delete(file);
    }
}

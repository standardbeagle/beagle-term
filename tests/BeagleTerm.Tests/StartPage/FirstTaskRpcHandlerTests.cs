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
    private int _told;
    private readonly FirstTaskRecord _record = new(null);

    private FirstTaskRpcHandler Handler(bool mayForget = false) => new(_record, (_, _) => Interlocked.Increment(ref _told), mayForget);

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
        foreach (var args in new object[] { new { unanswered = true }, new { window = true, remote = true, unanswered = true } })
            Assert.Equal("not-window", (await Ask(Handler(), method, args)).GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
        Assert.False(_record.Happened);
    }

    [Fact]
    public async Task ATaskOnAnotherHost_IsNotedByTheWindow()
    {
        await Ask(Handler(), FirstTaskRpcHandler.NoteMethod, new { window = true });
        var said = (await Ask(Handler(), FirstTaskRpcHandler.Get, new { window = true, unanswered = true })).GetProperty("result");
        Assert.True(said.GetProperty("mayAsk").GetBoolean());
        // Not said to be unanswered: not asked.
        Assert.False((await Ask(Handler(), FirstTaskRpcHandler.Get, new { window = true })).GetProperty("result").GetProperty("mayAsk").GetBoolean());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task StartingOver_IsForTestsOnly(bool mayForget, bool stillHappened)
    {
        _record.Note();
        var said = (await Ask(Handler(mayForget), FirstTaskRpcHandler.Get, new { window = true, unanswered = true, forget = true })).GetProperty("result");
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

    [Fact]
    public async Task EachConnectionsFirstTask_IsToldOnce_AlsoWhereTheRecordIsOld()
    {
        // A host that has been worked on for long: its record was kept by an earlier daemon.
        using var dir = TestTempDir.Create("first-task-old");
        var kept = Path.Combine(dir.Path, "first-task");
        File.WriteAllText(kept, "");
        var handler = new FirstTaskRpcHandler(new FirstTaskRecord(kept), (_, _) => Interlocked.Increment(ref _told), mayForget: false);
        await using var client = Client();
        client.TryDeclareWindow();
        var printed = handler.WatchFor(client, Request("sm.exec", new { command = "ls" }))!;
        printed();
        printed();
        var until = DateTime.UtcNow + TestTimeouts.Hang;
        while (Volatile.Read(ref _told) == 0 && DateTime.UtcNow < until) await Task.Delay(5);
        Assert.Equal(1, Volatile.Read(ref _told));
    }

    [Fact]
    public void ARecordThatCannotBeKept_DoesNotStopTheTask()
    {
        // A file where the folder should be: nothing can be written under it.
        var file = TestTemp.NewPath("first-task-");
        File.WriteAllText(file, "");
        var record = new FirstTaskRecord(Path.Combine(file, "first-task"));
        record.Note();
        Assert.True(record.Happened);
        File.Delete(file);
    }
}

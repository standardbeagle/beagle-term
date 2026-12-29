using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

public class UnplacedRuleTests
{
    [Theory]
    [InlineData("backlog", true)]
    [InlineData("cli", true)]
    [InlineData("window", false)]
    [InlineData("remote window", false)]
    public async Task OnlyAWindowGetsTimeToRecordItsNewTerminal(string starter, bool visible)
    {
        using var sink = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(sink, new UTF8Encoding(false)) { AutoFlush = true });
        var clients = new ConcurrentDictionary<string, ServerClient>();
        clients[client.Id] = client;
        var handler = new ProcessRpcHandler(new(), clients);
        using var pty = new QuietPty();
        var process = new ManagedProcess(new ProcessModel
        {
            Id = "p1", SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "bash",
            Name = "bash", StartedAt = DateTime.UtcNow, Cols = 80, Rows = 24,
        }, pty, onExited: null);
        handler.SeedProcessForTest(process);
        var number = handler.Panes.Allocate();
        handler.Panes.Bind(process.Id, number, number);
        if (starter == "window") client.TryDeclareWindow();
        if (starter == "remote window") client.TryDeclareWindow(WindowOrigin.Remote);
        if (starter != "backlog") handler.SeedOwnerForTest(process.Id, client.Id);

        const string method = "process.unplaced";
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, new { }))!;
        await handler.HandleAsync(method, client, request, CancellationToken.None);
        using var reply = JsonDocument.Parse(sink.ToArray());
        var processes = reply.RootElement.GetProperty("result").GetProperty("processes");
        Assert.Equal(visible ? 1 : 0, processes.GetArrayLength());
    }
}

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>sm.getChildren</c> answers a read the runspace could not serve with a message the user can act on, never by throwing
/// into the dispatcher (which scrubs it to "Internal error"): a folder too large to send names the limit, a busy runspace
/// says busy. The read is replaced (<see cref="SmRpcHandler.ReadChildren"/>): the cases are about the handler's answer,
/// and producing a real one needs a runspace host and a folder past <see cref="RunspaceHostProtocol.MaxReplyBytes"/>
/// (RunspaceHostTests covers the host's half).
/// </summary>
public sealed class SmGetChildrenRefusalTests
{
    private readonly ConcurrentDictionary<string, SessionManagerInstance> _managers = new();
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SmRpcHandler _handler;

    public SmGetChildrenRefusalTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _handler = new SmRpcHandler(new SessionManagerRegistry(_managers, new(), new()));
        // A registered manager the replaced read never touches: no runspace is built.
        _managers["sm-1"] = (SessionManagerInstance)RuntimeHelpers.GetUninitializedObject(typeof(SessionManagerInstance));
    }

    private async Task<JsonElement> GetChildrenAsync()
    {
        await _handler.HandleAsync("sm.getChildren", _client,
            new JsonRpcRequest(1L, "sm.getChildren", JsonSerializer.SerializeToElement(new { sessionManagerId = "sm-1", path = "/big" })),
            CancellationToken.None);
        var frame = Encoding.UTF8.GetString(_output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Single();
        return JsonDocument.Parse(frame).RootElement.Clone();
    }

    [Fact]
    public async Task A_folder_too_large_to_send_is_answered_naming_the_limit()
    {
        _handler.ReadChildren = (_, _, _) => throw new RunspaceAnswerTooLargeException();

        var error = (await GetChildrenAsync()).GetProperty("error");
        Assert.Equal(RunspaceAnswerTooLargeException.UserMessage, error.GetProperty("message").GetString());
        Assert.Contains($"{RunspaceHostProtocol.MaxReplyBytes / (1024 * 1024)} MB", error.GetProperty("message").GetString());
        Assert.Equal(RunspaceHostProtocol.Errors.TooLarge, error.GetProperty("data").GetProperty("code").GetString());
    }

    [Fact]
    public async Task A_busy_runspace_is_answered_busy()
    {
        _handler.ReadChildren = (_, _, _) => throw new RunspaceBusyException();

        var error = (await GetChildrenAsync()).GetProperty("error");
        Assert.Equal(RunspaceBusyException.UserMessage, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task A_read_that_works_answers_its_children()
    {
        _handler.ReadChildren = (_, path, _) => new[] { path + "/a" };

        var result = (await GetChildrenAsync()).GetProperty("result");
        Assert.Equal("/big/a", result.GetProperty("children")[0].GetString());
    }
}

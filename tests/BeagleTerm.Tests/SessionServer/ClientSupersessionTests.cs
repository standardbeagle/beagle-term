using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// <c>client.supersede</c>: a window ends its OWN earlier connection to a host, which the host had not
/// noticed was dead. The tablet's SSH link dropped and came back in a minute; the hub kept the old
/// relay half-open for six more, and with it the old connection as the live holder of every terminal,
/// so the window's new connection was refused as "held by another window" — by itself.
/// </summary>
public class ClientSupersessionTests
{
    private readonly ConcurrentDictionary<string, ServerClient> _clients = new();

    private ServerClient Client(WindowOrigin? window = WindowOrigin.Local)
    {
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(new MemoryStream(), new UTF8Encoding(false)) { AutoFlush = true });
        if (window is { } origin) Assert.True(client.TryDeclareWindow(origin));
        _clients[client.Id] = client;
        return client;
    }

    private static JsonRpcRequest Supersede(params string[] ids)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { clientIds = ids, window = true }));
        return new JsonRpcRequest(1, SessionServer.SessionServer.ClientSupersedeMethod, doc.RootElement.Clone());
    }

    [Fact]
    public void AWindow_EndsItsEarlierConnection_WhichIsThenNoLiveHolder()
    {
        var earlier = Client();
        var now = Client();
        Assert.True(earlier.IsLiveHolder);

        var ended = ClientSupersession.Apply(now, Supersede(earlier.Id), _clients);

        Assert.Equal([earlier.Id], ended);
        Assert.True(earlier.IsFaulted);
        Assert.False(earlier.IsLiveHolder);
        Assert.False(now.IsFaulted);
    }

    [Fact]
    public void ATerminalsOrAnAgentsConnection_IsNeverEnded_AndOnlyAWindowMayAsk()
    {
        var agent = Client(window: null);
        var window = Client();

        Assert.Empty(ClientSupersession.Apply(window, Supersede(agent.Id), _clients));
        Assert.False(agent.IsFaulted);

        Assert.Empty(ClientSupersession.Apply(agent, Supersede(window.Id), _clients));
        Assert.False(window.IsFaulted);
    }

    [Fact]
    public void ARemoteWindow_CannotEndTheDesktopWindow_NorTheReverse()
    {
        var desktop = Client(WindowOrigin.Local);
        var phone = Client(WindowOrigin.Remote);

        Assert.Empty(ClientSupersession.Apply(phone, Supersede(desktop.Id), _clients));
        Assert.Empty(ClientSupersession.Apply(desktop, Supersede(phone.Id), _clients));
        Assert.False(desktop.IsFaulted);
        Assert.False(phone.IsFaulted);
    }

    [Fact]
    public void ItselfAnUnknownIdAndAnAlreadyEndedOne_AreSkipped_AndTheListIsBounded()
    {
        var now = Client();
        var gone = Client();
        gone.Supersede();
        var many = Enumerable.Range(0, ClientSupersession.MaxPerRequest + 3).Select(_ => Client().Id).ToArray();

        Assert.Empty(ClientSupersession.Apply(now, Supersede(now.Id, "nobody", gone.Id), _clients));
        Assert.False(now.IsFaulted);

        Assert.Equal(ClientSupersession.MaxPerRequest, ClientSupersession.Apply(now, Supersede(many), _clients).Count);
    }
}

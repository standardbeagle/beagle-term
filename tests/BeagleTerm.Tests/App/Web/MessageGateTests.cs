using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Web;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.App.Web;

/// <summary>
/// MessageGate in MessageDispatcher: a deny-by-default gate stops a type before rpc:cancel, the registered
/// handlers and the fallback handler, and answers with a structured refusal carrying the request's ids.
/// </summary>
public class MessageGateTests
{
    private sealed class RecordingTransport : IMessageTransport
    {
        private readonly List<string> _messages = [];
#pragma warning disable CS0067 // Required by IMessageTransport
        public event Action<string>? MessageReceived;
#pragma warning restore CS0067
        public void Send(string message) { lock (_messages) _messages.Add(message); }
        public string[] Messages { get { lock (_messages) return [.. _messages]; } }
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync() => Task.CompletedTask;
    }

    private static (MessageDispatcher Dispatcher, RecordingTransport Transport, List<string> Ran) Rig(MessageGate gate)
    {
        var transport = new RecordingTransport();
        var dispatcher = new MessageDispatcher(transport, gate);
        var ran = new List<string>();
        dispatcher.RegisterHandler("inbox:list", _ => { lock (ran) ran.Add("inbox:list"); return Task.CompletedTask; });
        dispatcher.RegisterHandler("secret:answerStore", _ => { lock (ran) ran.Add("secret:answerStore"); return Task.CompletedTask; });
        dispatcher.SetFallbackHandler((type, _) => { lock (ran) ran.Add("fallback:" + type); return Task.CompletedTask; });
        return (dispatcher, transport, ran);
    }

    private static string Msg(string type, string correlationId = "c-1") =>
        JsonSerializer.Serialize(new { type, payload = new { correlationId } });

    private static async Task<JsonElement> RefusalAsync(RecordingTransport transport)
    {
        using var cts = TestTimeouts.HangToken();
        while (transport.Messages.Length == 0)
            await Task.Delay(10, cts.Token);
        return JsonDocument.Parse(transport.Messages[0]).RootElement.Clone();
    }

    [Fact]
    public async Task ADenyByDefaultGate_RefusesARegisteredTypeNotOnItsList()
    {
        var (dispatcher, transport, ran) = Rig(MessageGate.Allow(["inbox:list"]));
        dispatcher.HandleMessage(Msg("secret:answerStore", "c-42"));

        var reply = await RefusalAsync(transport);
        Assert.Empty(ran);
        Assert.Contains("forbidden", reply.GetRawText());
        Assert.Contains("c-42", reply.GetRawText());   // the ids are echoed, so the caller is not left to time out
    }

    [Fact]
    public async Task ADenyByDefaultGate_RefusesBeforeTheFallback_PluginsAndUnknownTypesIncluded()
    {
        var (dispatcher, transport, ran) = Rig(MessageGate.Allow(["inbox:list"]));
        dispatcher.HandleMessage(Msg("plugin:run"));
        dispatcher.HandleMessage(Msg("no:such-type"));

        using var cts = TestTimeouts.HangToken();
        while (transport.Messages.Length < 2) await Task.Delay(10, cts.Token);
        Assert.Empty(ran);
        Assert.All(transport.Messages, m => Assert.Contains("forbidden", m));
    }

    [Fact]
    public async Task ADenyByDefaultGate_RefusesRpcCancel_WhichIsHandledBeforeAnyHandler()
    {
        var (dispatcher, transport, _) = Rig(MessageGate.Allow(["inbox:list"]));
        dispatcher.HandleMessage(Msg("rpc:cancel"));
        Assert.Contains("forbidden", (await RefusalAsync(transport)).GetRawText());
    }

    [Fact]
    public async Task AnAllowedType_RunsItsHandler()
    {
        var (dispatcher, transport, ran) = Rig(MessageGate.Allow(["inbox:list"]));
        dispatcher.HandleMessage(Msg("inbox:list"));
        using var cts = TestTimeouts.HangToken();
        while (true) { lock (ran) if (ran.Count > 0) break; await Task.Delay(10, cts.Token); }
        Assert.Equal(["inbox:list"], ran);
        Assert.DoesNotContain(transport.Messages, m => m.Contains("forbidden"));
    }

    [Fact]
    public async Task TheWindowsGate_AllowsEverything_TheFallbackIncluded()
    {
        var (dispatcher, _, ran) = Rig(MessageGate.AllowAll);
        dispatcher.HandleMessage(Msg("plugin:run"));
        using var cts = TestTimeouts.HangToken();
        while (true) { lock (ran) if (ran.Count > 0) break; await Task.Delay(10, cts.Token); }
        Assert.Equal(["fallback:plugin:run"], ran);
    }

    [Fact]
    public void TheWebHostsRouter_OwnsNoControlSocket_IsARemoteWindow_AndAllowsOnlyTheDeviceScopes()
    {
        var o = WebHost.RouterOptions;
        Assert.False(o.ControlSocket);
        // Not a Velopack-installed app: building AppUpdates.Service there threw at startup (published
        // beagle-web exited 0xE0434352, "No VelopackLocator has been set"), and it must never stop the
        // daemon to apply an update.
        Assert.False(o.AppUpdates);
        Assert.True(o.RemoteWindow);
        Assert.False(o.Gate.AllowsEverything);
        Assert.Equal(DeviceGate.Scopes.Values.SelectMany(t => t).Distinct().Order(), o.Gate.AllowedTypes!.Order());
        Assert.True(MessageRouterOptions.DesktopWindow.ControlSocket);
        Assert.True(MessageRouterOptions.DesktopWindow.AppUpdates);
        Assert.False(MessageRouterOptions.DesktopWindow.RemoteWindow);
        Assert.True(MessageRouterOptions.DesktopWindow.Gate.AllowsEverything);
    }

    [Theory]
    [InlineData("inbox:list", "inbox:list")]
    [InlineData("a\nb", "a?b")]
    [InlineData("x\u001b[31m", "x??31m")]
    public void ARefusedType_IsLoggedSanitized(string type, string logged)
        => Assert.Equal(logged, MessageDispatcher.LoggableType(type));
}

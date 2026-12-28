using System.Text;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.SessionServer;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.TmuxWindows;

/// <summary>
/// In tmux a window ends with its last pane. A desktop made for a tmux window (new-window,
/// break-pane) used to stay as an empty tab after kill-pane or join-pane took its last pane;
/// it now closes, announced as a <c>shutdown</c>. A desktop the user made never closes by itself.
/// </summary>
public sealed class TmuxWindowDesktopCloseTests : IAsyncDisposable
{
    private readonly MemoryStream _output = new();
    private readonly ServerClient _client;
    private readonly SessionStore _store = TempStore.Create();
    private readonly DesktopRpcHandler _desktops;

    public TmuxWindowDesktopCloseTests()
    {
        _client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(_output, new UTF8Encoding(false)) { AutoFlush = true });
        _desktops = new DesktopRpcHandler(new LayoutService(_store, keepsAWindowTab: false));
    }

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        _store.Dispose();
    }

    private async Task<JsonElement> Desktop(string method, object payload)
    {
        _output.SetLength(0);
        await _desktops.HandleAsync(method, _client,
            new JsonRpcRequest(1L, method, JsonSerializer.SerializeToElement(payload)), CancellationToken.None);
        var frames = Encoding.UTF8.GetString(_output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var reply = frames.Select(f => JsonDocument.Parse(f).RootElement)
            .Last(r => r.TryGetProperty("result", out _) || r.TryGetProperty("error", out _)).Clone();
        Assert.False(reply.TryGetProperty("error", out _), reply.ToString());
        return reply;
    }

    private async Task<string[]> Ids() =>
        (await Desktop("desktop.list", new { })).GetProperty("result").GetProperty("desktops")
            .EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToArray();

    private Task Add(string desktopId, string processId) =>
        Desktop("desktop.addProcess", new { desktopId, process = new { id = processId, name = processId, type = "pty" } });

    private async Task<string> TmuxWindowWithOneProcess(string processId)
    {
        await Desktop("desktop.create", new { id = "home", name = "home" });
        await Add("home", "leader");
        var window = _desktops.CreateForWindow("moved")!;
        await Add(window, processId);
        return window;
    }

    [Fact]
    public async Task JoinPane_TakingTheLastPane_ClosesTheWindowsDesktop()
    {
        var window = await TmuxWindowWithOneProcess("p1");

        await Desktop("desktop.moveProcess", new { processId = "p1", toDesktopId = "home" });

        Assert.DoesNotContain(window, await Ids());
        Assert.False(_desktops.IsTmuxWindowDesktop(window));
    }

    [Fact]
    public async Task KillPane_RemovingTheLastPane_ClosesTheWindowsDesktop()
    {
        var window = await TmuxWindowWithOneProcess("p1");

        await Desktop("desktop.removeProcess", new { processId = "p1" });

        Assert.DoesNotContain(window, await Ids());
    }

    [Fact]
    public async Task APaneStillThere_KeepsTheDesktop()
    {
        var window = await TmuxWindowWithOneProcess("p1");
        await Add(window, "p2");

        await Desktop("desktop.removeProcess", new { processId = "p1" });

        Assert.Contains(window, await Ids());
    }

    [Fact]
    public async Task AnAttachmentLeft_KeepsTheDesktop()
    {
        var window = await TmuxWindowWithOneProcess("p1");
        await Desktop("desktop.recordAttachment", new { desktopId = window, id = "w1", kind = "widget", payload = new { } });

        await Desktop("desktop.removeProcess", new { processId = "p1" });

        Assert.Contains(window, await Ids());
    }

    [Fact]
    public async Task ADesktopTheUserMade_NeverClosesByItself()
    {
        await Desktop("desktop.create", new { id = "home", name = "home" });
        await Add("home", "leader");
        await Desktop("desktop.create", new { id = "mine", name = "mine" });
        await Add("mine", "p1");

        await Desktop("desktop.moveProcess", new { processId = "p1", toDesktopId = "home" });

        Assert.Contains("mine", await Ids());
    }

    [Fact]
    public async Task AnEmptyNewWindow_IsNotClosedBeforeItsPaneArrives()
    {
        await Desktop("desktop.create", new { id = "home", name = "home" });
        await Add("home", "leader");
        var window = _desktops.CreateForWindow("new")!;

        await Desktop("desktop.rename", new { id = window, name = "renamed" });

        Assert.Contains(window, await Ids());
    }
}

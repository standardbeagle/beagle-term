using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Events;
using BeagleTerm.Sessions;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Events;
using BeagleTerm.Tests.Helpers;
using Porta.Pty;
using Xunit;

namespace BeagleTerm.Tests.ActivityPush;

/// <summary>
/// Status badges: <c>process.reportActivity {badges, clearBadges}</c> from the terminal itself (its token),
/// bounded and sanitized by the daemon, pushed to windows in <c>process.activity</c>, pressed only by the
/// user's window (<c>process.pressBadge</c>) and delivered back as a <c>process.badgeClicked</c> event, and
/// gone with the process.
/// </summary>
public class ProcessBadgeTests
{
    private sealed class QuietPty : IPtyConnection
    {
        public Stream ReaderStream { get; } = new BlockingReader();
        public Stream WriterStream { get; } = new MemoryStream();
        public int Pid => 1;
        public int ExitCode => 0;
#pragma warning disable CS0067
        public event EventHandler<PtyExitedEventArgs>? ProcessExited;
#pragma warning restore CS0067
        public bool WaitForExit(int ms) => false;
        public void Kill() { }
        public void Resize(int c, int r) { }
        public void Dispose() { }

        private sealed class BlockingReader : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> b, CancellationToken ct = default)
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }
            public override int Read(byte[] b, int o, int c) => ReadAsync(b.AsMemory(o, c)).AsTask().GetAwaiter().GetResult();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => 0; public override long Position { get => 0; set { } }
            public override void Flush() { } public override long Seek(long o, SeekOrigin w) => 0;
            public override void SetLength(long v) { } public override void Write(byte[] b, int o, int c) { }
        }
    }

    private sealed class Conn
    {
        public readonly MemoryStream Sink = new();
        public readonly ServerClient Client;
        public Conn() => Client = new ServerClient(new StreamReader(Stream.Null),
            new StreamWriter(Sink, new UTF8Encoding(false)) { AutoFlush = true });
    }

    private sealed record Rig(string Id, string Token, ProcessRpcHandler Handler, ManagedProcess Proc, EventBus Bus,
        Conn Terminal, Conn Window, ConcurrentDictionary<string, ServerClient> Clients);

    private static Rig Make()
    {
        // Ids of their own: tokens are process-wide, and a shared id is revoked by other suites.
        var id = "badge-" + Guid.NewGuid().ToString("N");
        var clients = new ConcurrentDictionary<string, ServerClient>();
        var bus = new EventBus();
        var handler = new ProcessRpcHandler(new(), clients) { Bus = bus };
        var terminal = new Conn();
        var window = new Conn();
        clients[terminal.Client.Id] = terminal.Client;
        clients[window.Client.Id] = window.Client;
        Assert.True(window.Client.TryDeclareWindow());
        var model = new ProcessModel
        {
            Id = id, SessionManagerId = "sm", Kind = ProcessKind.Pty, Command = "agnt", Name = "agnt",
            StartedAt = DateTime.UtcNow, Cols = 100, Rows = 30,
        };
        var proc = new ManagedProcess(model, new QuietPty(), onExited: null) { ProcessTable = () => [] };
        proc.AttachAndStartReading(null);
        handler.SeedProcessForTest(proc);
        handler.SeedOwnerForTest(id, window.Client.Id);
        return new Rig(id, ProcessTokens.Issue(id), handler, proc, bus, terminal, window, clients);
    }

    private static async Task<JsonElement> CallAsync(Rig rig, Conn conn, string method, object args)
    {
        conn.Sink.SetLength(0);
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(7, method, args))!;
        await rig.Handler.HandleAsync(method, conn.Client, request, CancellationToken.None);
        var lines = Encoding.UTF8.GetString(conn.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return JsonDocument.Parse(lines.Single(l => l.Contains("\"id\":7"))).RootElement.Clone();
    }

    private static Task<JsonElement> ReportAsync(Rig rig, object args) => CallAsync(rig, rig.Terminal, "process.reportActivity", args);

    private static object[] Badges(params (string Key, string Value, string? Action)[] badges) =>
        badges.Select(b => b.Action is null ? (object)new { key = b.Key, value = b.Value } : new { key = b.Key, value = b.Value, action = b.Action }).ToArray();

    private static string? Reason(JsonElement reply) =>
        reply.TryGetProperty("error", out var e) && e.TryGetProperty("data", out var d) && d.TryGetProperty("reason", out var r)
            ? r.GetString() : null;

    // ── Ownership ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheTerminalItself_SetsItsBadges_InOrder()
    {
        var rig = Make();
        var reply = await ReportAsync(rig, new
        {
            processId = rig.Id, callerToken = rig.Token,
            badges = Badges(("proxy", ":3000", "open-proxy"), ("errors", "2", null)),
        });

        Assert.True(reply.TryGetProperty("result", out var result), reply.ToString());
        Assert.Equal(2, result.GetProperty("badges").GetArrayLength());
        Assert.Equal([new ProcessBadge("proxy", ":3000", "open-proxy"), new ProcessBadge("errors", "2", null)], rig.Proc.Badges);
        Assert.Same(rig.Proc.CurrentSurface().Badges, rig.Proc.CurrentSurface().Badges);
    }

    [Fact]
    public async Task AnotherTerminal_CannotSetOrClearYourBadges()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("errors", "2", null)) });
        var other = ProcessTokens.Issue("badge-other-" + Guid.NewGuid().ToString("N"));

        var set = await ReportAsync(rig, new { processId = rig.Id, callerToken = other, badges = Badges(("errors", "0", null)) });
        Assert.Equal("not-you", Reason(set));
        var clear = await ReportAsync(rig, new { processId = rig.Id, callerToken = other, clearBadges = true });
        Assert.Equal("not-you", Reason(clear));

        Assert.Equal([new ProcessBadge("errors", "2", null)], rig.Proc.Badges);
    }

    [Fact]
    public async Task ATokenlessCaller_IsRefused_AndNothingElseInTheReportLands()
    {
        var rig = Make();
        var reply = await ReportAsync(rig, new { processId = rig.Id, status = "hijacked", badges = Badges(("errors", "9", null)) });

        Assert.Equal("no-identity", Reason(reply));
        Assert.Empty(rig.Proc.Badges);
        Assert.Null(rig.Proc.CurrentSurface().Status);

        // The window is the user, not a terminal: it does not set a terminal's badges either.
        var fromWindow = await CallAsync(rig, rig.Window, "process.reportActivity",
            new { processId = rig.Id, clearBadges = new[] { "errors" } });
        Assert.Equal("no-identity", Reason(fromWindow));
    }

    [Fact]
    public async Task TheOwner_ClearsOneKey_OrAll_AndAClearThenSetReplacesTheSet()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("a", "1", null), ("b", "2", null), ("c", "3", null)) });

        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, clearBadges = new[] { "b" } });
        Assert.Equal(["a", "c"], rig.Proc.Badges.Select(b => b.Key));

        // A key set again keeps its place.
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("a", "10", null)) });
        Assert.Equal(["a=10", "c=3"], rig.Proc.Badges.Select(b => $"{b.Key}={b.Value}"));

        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, clearBadges = true, badges = Badges(("z", "26", null)) });
        Assert.Equal(["z"], rig.Proc.Badges.Select(b => b.Key));

        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, clearBadges = true });
        Assert.Empty(rig.Proc.Badges);
        Assert.Null(rig.Proc.CurrentSurface().Badges);
    }

    // ── Bounds and sanitising ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFifthBadge_IsRefused_AndNoneOfTheRequestApplies()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("a", "1", null), ("b", "2", null), ("c", "3", null)) });

        var reply = await ReportAsync(rig, new
        {
            processId = rig.Id, callerToken = rig.Token, badges = Badges(("a", "changed", null), ("d", "4", null), ("e", "5", null)),
        });

        Assert.Equal("too-many-badges", Reason(reply));
        Assert.Equal(["a=1", "b=2", "c=3"], rig.Proc.Badges.Select(b => $"{b.Key}={b.Value}"));
    }

    [Theory]
    [InlineData("1abc")]
    [InlineData("has space")]
    [InlineData("")]
    [InlineData("<b>")]
    [InlineData("a-very-long-badge-key-past-24")]
    public async Task AKeyThatIsNotAnIdentifier_IsRefused(string key)
    {
        var rig = Make();
        var reply = await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = new[] { new { key, value = "v" } } });
        Assert.True(reply.TryGetProperty("error", out _), reply.ToString());
        Assert.Empty(rig.Proc.Badges);
    }

    [Fact]
    public async Task AnActionThatIsNotAnId_OrAValueWithNothingToShow_IsRefused()
    {
        var rig = Make();
        var badAction = await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = new[] { new { key = "k", value = "v", action = "rm -rf /" } } });
        Assert.True(badAction.TryGetProperty("error", out _));
        var empty = await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = new[] { new { key = "k", value = "\u0007\u202e<>" } } });
        Assert.True(empty.TryGetProperty("error", out _));
        var notArray = await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = new { key = "k", value = "v" } });
        Assert.True(notArray.TryGetProperty("error", out _));
        Assert.Empty(rig.Proc.Badges);
    }

    [Fact]
    public async Task AValue_LosesControlBidiAndMarkupCharacters_AndIsCut()
    {
        var rig = Make();
        var value = "\u001b[31m<script>alert(1)</script>\u202eok`x`\nnext" + new string('y', 200);
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = new[] { new { key = "k", value } } });

        var shown = Assert.Single(rig.Proc.Badges).Value;
        Assert.True(shown.Length <= ProcessBadges.MaxValueChars, shown);
        Assert.DoesNotContain(shown, ch => char.IsControl(ch) || ch is '<' or '>' or '`' || OscSignals.IsBidiControl(ch));
        Assert.StartsWith("[31mscriptalert(1)/scriptokx next", shown);
    }

    // ── The window's view ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Badges_RideTheActivityPush_ToTheWindow_AndListActivity()
    {
        var rig = Make();
        using var publisher = new ActivityPublisher(rig.Handler, TimeSpan.FromHours(1));
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("proxy", ":3000", "open-proxy")) });

        rig.Window.Sink.SetLength(0);
        publisher.Poll(DateTime.UtcNow);
        JsonElement? pushed = null;
        await EventWaiters.WaitForConditionAsync(() =>
        {
            pushed = Encoding.UTF8.GetString(rig.Window.Sink.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone())
                .FirstOrDefault(e => e.TryGetProperty("method", out var m) && m.GetString() == "process.activity");
            return pushed is { ValueKind: JsonValueKind.Object };
        }, TestTimeouts.Hang, "process.activity", TimeSpan.FromMilliseconds(10));
        var badge = Assert.Single(pushed!.Value.GetProperty("params").GetProperty("badges").EnumerateArray());
        Assert.Equal("proxy", badge.GetProperty("key").GetString());
        Assert.Equal(":3000", badge.GetProperty("value").GetString());
        Assert.Equal("open-proxy", badge.GetProperty("action").GetString());

        var list = await CallAsync(rig, rig.Window, "process.listActivity", new { });
        var row = list.GetProperty("result").GetProperty("processes").EnumerateArray().Single(r => r.GetProperty("processId").GetString() == rig.Id);
        Assert.Equal("proxy", row.GetProperty("badges")[0].GetProperty("key").GetString());
    }

    [Fact]
    public async Task ABadge_IsNotAttention_TheVerdictIsUnchanged()
    {
        var rig = Make();
        var before = rig.Proc.CurrentActivity(DateTime.UtcNow)?.State;
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("errors", "2", "show-errors")) });
        var after = rig.Proc.CurrentActivity(DateTime.UtcNow)?.State;
        Assert.Equal(before, after);
        Assert.NotEqual(ActivityClassifier.NeedsInput, after);
    }

    // ── Clicks ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheWindowsPress_IsDeliveredAsABadgeClickedEvent_AboutTheTerminal()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("proxy", ":3000", "open-proxy")) });

        var reply = await CallAsync(rig, rig.Window, "process.pressBadge", new { processId = rig.Id, key = "proxy" });

        Assert.True(reply.GetProperty("result").GetProperty("delivered").GetBoolean(), reply.ToString());
        var e = Assert.Single(rig.Bus.Recent(EventFilter.Parse([$"process:{rig.Id}"], [EventTypes.ProcessBadgeClicked]).Filter!));
        Assert.Equal(rig.Id, e.Subject.ProcessId);
        var wire = EventSchemaTests.OnTheWire(e);
        Assert.Empty(EventSchemaTests.ErrorsOf(wire));
        var data = wire.GetProperty("data");
        Assert.Equal("proxy", data.GetProperty("key").GetString());
        Assert.Equal("open-proxy", data.GetProperty("action").GetString());
        Assert.Equal(":3000", data.GetProperty("value").GetString());
    }

    [Fact]
    public async Task OnlyAWindow_MayPress_NeverATerminal_EvenIfItClaimsToBeOne()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("proxy", ":3000", "open-proxy")) });

        // The terminal's own connection presented its token: it can no longer declare itself a window.
        var own = await CallAsync(rig, rig.Terminal, "process.pressBadge", new { processId = rig.Id, key = "proxy", window = true, callerToken = rig.Token });
        Assert.Equal("window-only", Reason(own));
        var plain = new Conn();
        var anon = await CallAsync(rig, plain, "process.pressBadge", new { processId = rig.Id, key = "proxy" });
        Assert.Equal("window-only", Reason(anon));
        Assert.Empty(rig.Bus.Recent(EventFilter.Parse([], [EventTypes.ProcessBadgeClicked]).Filter!));

        // A fresh connection that declares itself the window on the press is one (the GUI's relay).
        var gui = new Conn();
        var pressed = await CallAsync(rig, gui, "process.pressBadge", new { processId = rig.Id, key = "proxy", window = true });
        Assert.True(pressed.TryGetProperty("result", out _), pressed.ToString());
    }

    [Fact]
    public async Task APress_OnABadgeWithNoAction_OrNoSuchBadge_IsRefused()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("errors", "2", null)) });

        Assert.Equal("no-action", Reason(await CallAsync(rig, rig.Window, "process.pressBadge", new { processId = rig.Id, key = "errors" })));
        Assert.Equal("no-badge", Reason(await CallAsync(rig, rig.Window, "process.pressBadge", new { processId = rig.Id, key = "nope" })));
        Assert.Empty(rig.Bus.Recent(EventFilter.Parse([], [EventTypes.ProcessBadgeClicked]).Filter!));
    }

    // ── Lifetime ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Badges_GoWithTheProcess()
    {
        var rig = Make();
        await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("proxy", ":3000", "open-proxy")) });

        rig.Handler.OnProcessExited("sm", rig.Id, 0);

        var press = await CallAsync(rig, rig.Window, "process.pressBadge", new { processId = rig.Id, key = "proxy" });
        Assert.True(press.TryGetProperty("error", out _), press.ToString());
        var list = await CallAsync(rig, rig.Window, "process.listActivity", new { });
        Assert.DoesNotContain(list.GetProperty("result").GetProperty("processes").EnumerateArray(),
            r => r.GetProperty("processId").GetString() == rig.Id);
        // Its token went with it: a leftover tool holding it can set nothing.
        var late = await ReportAsync(rig, new { processId = rig.Id, callerToken = rig.Token, badges = Badges(("x", "1", null)) });
        Assert.True(late.TryGetProperty("error", out _));
        Assert.Empty(rig.Bus.Recent(EventFilter.Parse([], [EventTypes.ProcessBadgeClicked]).Filter!));
    }
}

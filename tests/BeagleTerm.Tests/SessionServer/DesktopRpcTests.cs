using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Terminal;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.DesktopRpc;

/// <summary>
/// desktop.* over the daemon's own socket: a daemon owns desktops that a client lists, creates,
/// fills and detaches, and a second client sees them. The test daemon keeps its desktop database
/// in a private temp root, never the developer's.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class DesktopRpcTests : IAsyncLifetime
{
    private BeagleTerm.SessionServer.SessionServer _server = null!;
    private NetworkStream _stream = null!;
    private StreamReader _reader = null!;
    private StreamWriter _writer = null!;
    private int _requestId;

    public async Task InitializeAsync()
    {
        _server = new BeagleTerm.SessionServer.SessionServer(port: 9144);
        await _server.StartLocalAsync();
        _stream = await UdsTestClient.ConnectAsync(_server.LocalSocketPath);
        _reader = new StreamReader(_stream, leaveOpen: true);
        _writer = new StreamWriter(_stream, leaveOpen: true) { AutoFlush = true };
    }

    public async Task DisposeAsync()
    {
        _writer.Dispose();
        _reader.Dispose();
        _stream.Dispose();
        await _server.DisposeAsync();
    }

    private async Task<JsonElement> SendAsync(string method, object? parameters = null)
    {
        var id = Interlocked.Increment(ref _requestId);
        await _writer.WriteLineAsync(parameters is null
            ? JsonRpcProtocol.SerializeRequest(id, method)
            : JsonRpcProtocol.SerializeRequest(id, method, parameters));
        var line = await _reader.ReadLineAsync().WaitAsync(TestTimeouts.Hang);
        Assert.NotNull(line);
        return JsonDocument.Parse(line!).RootElement;
    }

    private async Task<JsonElement> DesktopAsync(string id)
    {
        var list = (await SendAsync("desktop.list")).GetProperty("result").GetProperty("desktops");
        return list.EnumerateArray().Single(d => d.GetProperty("id").GetString() == id);
    }

    [Fact]
    public async Task List_OnAFreshDaemon_IsEmpty_AndNamesTheDaemon()
    {
        var result = (await SendAsync("desktop.list")).GetProperty("result");

        // A daemon never mints a desktop for whoever asked first.
        Assert.Equal(0, result.GetProperty("desktops").GetArrayLength());
        Assert.False(string.IsNullOrEmpty(result.GetProperty("daemonInstanceId").GetString()));
    }

    [Fact]
    public async Task ADesktopWithProcessAndAttachment_IsListedWithBoth()
    {
        await SendAsync("desktop.create", new { id = "d1", name = "Work" });
        await SendAsync("desktop.addProcess", new
        {
            desktopId = "d1",
            process = new
            {
                id = "p1", name = "shell", type = "pty", command = "bash", sourceKind = "workspace",
                sourceUri = "workspace://me@host:22", connectionProfileId = "install-local-guid",
                daemonProcessId = "proc-9", args = new[] { "-l" },
            },
        });
        await SendAsync("desktop.recordAttachment", new
        {
            desktopId = "d1", id = "e1", kind = "editor", ownerProcessId = "p1",
            payload = new { draft = "unsaved text" },
        });

        var d = await DesktopAsync("d1");
        Assert.Equal("Work", d.GetProperty("name").GetString());
        var p = d.GetProperty("processes").EnumerateArray().Single();
        Assert.Equal("workspace://me@host:22", p.GetProperty("sourceUri").GetString());
        Assert.Equal("-l", p.GetProperty("args")[0].GetString());
        // A profile id is per-install and must not be stored on a daemon.
        Assert.False(p.TryGetProperty("connectionProfileId", out var profile) && profile.ValueKind == JsonValueKind.String);
        var a = d.GetProperty("attachments").EnumerateArray().Single();
        Assert.Equal("editor", a.GetProperty("kind").GetString());
        Assert.Contains("unsaved text", a.GetProperty("payload").GetString());
    }

    /// <summary>
    /// A terminal that could be started stays on its desktop, however long its command line: one argument over 4,096
    /// characters, or more than 256 of them, was refused here and the terminal was gone after a reload.
    /// </summary>
    [Fact]
    public async Task ALongCommandLine_IsKept_ForATerminalOfItsOwnAndForOneInAChatBlock()
    {
        var script = new string('A', 100_000);
        string[] args = ["-EncodedCommand", script, .. Enumerable.Range(0, 1000).Select(i => $"f{i}")];
        await SendAsync("desktop.create", new { id = "d1" });

        var added = await SendAsync("desktop.addProcess", new { desktopId = "d1", process = new { id = "p1", name = "pwsh", type = "pty", command = "pwsh", args } });
        var recorded = await SendAsync("desktop.recordAttachment", new
        {
            desktopId = "d1", id = "t1", kind = "pty", ownerProcessId = "p1", command = "pwsh -EncodedCommand " + script,
        });

        Assert.False(added.TryGetProperty("error", out _));
        Assert.False(recorded.TryGetProperty("error", out _));
        var d = await DesktopAsync("d1");
        Assert.Equal(args, d.GetProperty("processes")[0].GetProperty("args").EnumerateArray().Select(a => a.GetString()!));
        Assert.EndsWith(script, d.GetProperty("attachments")[0].GetProperty("command").GetString());
    }

    /// <summary>Beyond what can be started (LaunchLimits), a refusal names its reason and what was too long.</summary>
    [Fact]
    public async Task ACommandLineNobodyCouldStart_IsRefusedWithItsReason()
    {
        var half = new string('A', LaunchLimits.MaxCommandLineChars / 2);
        await SendAsync("desktop.create", new { id = "d1" });

        var reply = await SendAsync("desktop.addProcess", new { desktopId = "d1", process = new { id = "p1", name = "x", type = "pty", command = "x", args = new[] { half, half } } });

        var data = reply.GetProperty("error").GetProperty("data");
        Assert.Equal("too-long", data.GetProperty("reason").GetString());
        Assert.Equal("args", data.GetProperty("field").GetString());
        Assert.Equal(0, (await DesktopAsync("d1")).GetProperty("processes").GetArrayLength());

        // A later change of the command counts with the arguments the row already holds.
        await SendAsync("desktop.addProcess", new { desktopId = "d1", process = new { id = "p1", name = "x", type = "pty", command = "x", args = new[] { half } } });
        var changed = await SendAsync("desktop.updateProcess", new { processId = "p1", command = half });
        Assert.Equal("command", changed.GetProperty("error").GetProperty("data").GetProperty("field").GetString());
        Assert.Equal("x", (await DesktopAsync("d1")).GetProperty("processes")[0].GetProperty("command").GetString());
    }

    [Fact]
    public async Task DetachThenReattach_KeepsEverything_AndSaysWhatHappened()
    {
        await SendAsync("desktop.create", new { id = "keep" });
        await SendAsync("desktop.create", new { id = "other" });
        await SendAsync("desktop.addProcess", new { desktopId = "keep", process = new { id = "pk", name = "n", type = "pty" } });
        await SendAsync("desktop.detach", new { id = "keep" });

        Assert.Equal(JsonValueKind.String, (await DesktopAsync("keep")).GetProperty("detachedAt").ValueKind);

        var back = (await SendAsync("desktop.reattach", new { id = "keep" })).GetProperty("result");
        Assert.True(back.GetProperty("reattached").GetBoolean());
        Assert.Equal("pk", back.GetProperty("desktop").GetProperty("processes")[0].GetProperty("id").GetString());

        // A second reattach is "already a tab", an unknown id is "unknown": the GUI answers them differently.
        var again = (await SendAsync("desktop.reattach", new { id = "keep" })).GetProperty("result");
        Assert.False(again.GetProperty("reattached").GetBoolean());
        Assert.True(again.GetProperty("known").GetBoolean());
        var unknown = (await SendAsync("desktop.reattach", new { id = "nope" })).GetProperty("result");
        Assert.False(unknown.GetProperty("known").GetBoolean());
    }

    /// <summary>
    /// B6a: production desktops live in the daemon, so the close summary crosses desktop.detach
    /// and comes back on desktop.list. A reattach clears it.
    /// </summary>
    [Fact]
    public async Task Detach_KeepsTheCloseSummary_AndListReturnsIt_UntilReattach()
    {
        await SendAsync("desktop.create", new { id = "sum" });
        await SendAsync("desktop.create", new { id = "other" });

        var reply = await SendAsync("desktop.detach", new
        {
            id = "sum",
            closeSummary = new
            {
                live = new Dictionary<string, int> { ["agent"] = 1, ["inline-pty"] = 2 },
                blocked = new Dictionary<string, int> { ["agent"] = 1 },
            },
        });
        Assert.False(reply.TryGetProperty("error", out _));

        var summary = (await DesktopAsync("sum")).GetProperty("closeSummary");
        Assert.Equal(1, summary.GetProperty("live").GetProperty("agent").GetInt32());
        Assert.Equal(2, summary.GetProperty("live").GetProperty("inline-pty").GetInt32());
        Assert.Equal(1, summary.GetProperty("blocked").GetProperty("agent").GetInt32());

        await SendAsync("desktop.reattach", new { id = "sum" });
        var cleared = (await DesktopAsync("sum")).TryGetProperty("closeSummary", out var after)
            && after.ValueKind != JsonValueKind.Null;
        Assert.False(cleared);
    }

    /// <summary>A malformed summary is refused before anything is stored: the desktop stays a tab.</summary>
    [Fact]
    public async Task Detach_WithAMalformedSummary_IsRefused_AndDetachesNothing()
    {
        await SendAsync("desktop.create", new { id = "bad" });
        await SendAsync("desktop.create", new { id = "other" });

        var response = await SendAsync("desktop.detach",
            JsonDocument.Parse("""{"id":"bad","closeSummary":{"live":{"Agent!":1}}}""").RootElement);

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.DoesNotContain("Agent!", response.GetProperty("error").GetProperty("message").GetString());
        var stillATab = !(await DesktopAsync("bad")).TryGetProperty("detachedAt", out var detachedAt)
            || detachedAt.ValueKind != JsonValueKind.String;
        Assert.True(stillATab);
    }

    [Fact]
    public async Task Shutdown_ForgetsTheDesktopAndItsRows()
    {
        await SendAsync("desktop.create", new { id = "gone" });
        await SendAsync("desktop.create", new { id = "stay" });
        await SendAsync("desktop.addProcess", new { desktopId = "gone", process = new { id = "pg", name = "n", type = "pty" } });

        await SendAsync("desktop.shutdown", new { id = "gone" });

        var ids = (await SendAsync("desktop.list")).GetProperty("result").GetProperty("desktops")
            .EnumerateArray().Select(d => d.GetProperty("id").GetString()).ToArray();
        Assert.DoesNotContain("gone", ids);
        Assert.Contains("stay", ids);
    }

    [Theory]
    [InlineData("desktop.create", """{"id":"has space\u0001"}""")]
    [InlineData("desktop.rename", """{"id":"x","name":""}""")]
    [InlineData("desktop.reorder", """{"fromIndex":-1,"toIndex":0}""")]
    [InlineData("desktop.addProcess", """{"desktopId":"d","process":{"name":"no id"}}""")]
    [InlineData("desktop.recordAttachment", """{"desktopId":"d","id":"a","kind":"editor","payload":[1]}""")]
    [InlineData("desktop.recordAttachment", """{"desktopId":"d","id":"a"}""")]
    public async Task BadInput_IsAFixedInvalidParamsError_NotAnExceptionEcho(string method, string json)
    {
        var response = await SendAsync(method, JsonDocument.Parse(json).RootElement);

        var error = response.GetProperty("error");
        Assert.Equal(JsonRpcProtocol.InvalidParams, error.GetProperty("code").GetInt32());
        Assert.DoesNotContain("Exception", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task OverlongFields_AreRefusedBeforeAnythingIsStored()
    {
        await SendAsync("desktop.create", new { id = "big" });
        var response = await SendAsync("desktop.addProcess", new
        {
            desktopId = "big",
            process = new { id = "p", name = new string('x', 10_000), type = "pty" },
        });

        Assert.Equal(JsonRpcProtocol.InvalidParams, response.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, (await DesktopAsync("big")).GetProperty("processes").GetArrayLength());
    }
}

using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Containers;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Containers;

/// <summary>The wire of the duty that stops idle containers: who may do what, and what a refusal says.</summary>
public sealed class ContainerRpcHandlerTests : IDisposable
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-30T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly FakeContainerHost _host;
    private readonly ContainerIdleStop _duty;

    public ContainerRpcHandlerTests()
    {
        _host = new FakeContainerHost(_time);
        _host.Add("db");
        _duty = new ContainerIdleStop(_host, () => new ContainerSettings { Entries = [new(ContainerEntryKind.Container, "db", [])] }, time: _time);
    }

    public void Dispose() => _duty.Dispose();

    private static async Task<JsonElement> AskAsync(ContainerIdleStop? duty, string method, object args, bool terminal = false)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        if (terminal) client.MarkProcessCaller();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;
        await new ContainerRpcHandler(duty).HandleAsync(method, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    private static string? Reason(JsonElement answer) => answer.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    private async Task UnusedAsync(int minutes)
    {
        for (var m = 0; m <= minutes; m += 2)
        {
            await _duty.LookAsync(CancellationToken.None);
            _time.Advance(ContainerIdleStop.Interval);
        }
    }

    [Fact]
    public async Task ATerminal_MayListAndStartAgain_ButNeitherStopNorChangeTheSetting()
    {
        await UnusedAsync(30);
        Assert.Equal("terminal-refused", Reason(await AskAsync(_duty, ContainerRpcHandler.StopIdleMethod, new { }, terminal: true)));
        Assert.Equal("terminal-refused", Reason(await AskAsync(_duty, ContainerRpcHandler.SettingMethod, new { mode = "auto" }, terminal: true)));
        Assert.Equal("terminal-refused", Reason(await AskAsync(_duty, ContainerRpcHandler.SettingMethod, new { limit = 9 }, terminal: true)));
        Assert.Equal((HostDutyMode.Report, ContainerIdleStop.DefaultLimit), (_duty.Mode, _duty.Limit));
        Assert.Empty(_host.Acts);
        Assert.Equal("report", (await AskAsync(_duty, ContainerRpcHandler.SettingMethod, new { }, terminal: true)).GetProperty("result").GetProperty("mode").GetString());

        var stopped = (await AskAsync(_duty, ContainerRpcHandler.StopIdleMethod, new { })).GetProperty("result");
        Assert.Equal("container:db", stopped.GetProperty("stopped")[0].GetProperty("group").GetString());
        var list = (await AskAsync(_duty, ContainerRpcHandler.ListMethod, new { }, terminal: true)).GetProperty("result");
        Assert.Equal("stopped", list.GetProperty("stops")[0].GetProperty("state").GetString());
        Assert.True((await AskAsync(_duty, ContainerRpcHandler.StartMethod, new { name = "db" }, terminal: true)).GetProperty("result").GetProperty("ready").GetBoolean());
        Assert.True(_host["db"].Running);
    }

    [Fact]
    public async Task OnlyWhatTheDutyStopped_CanBeStarted()
    {
        _host["db"].Running = false; // somebody else did
        Assert.Equal("not-found", Reason(await AskAsync(_duty, ContainerRpcHandler.StartMethod, new { name = "db" })));
        Assert.Equal("bad-request", Reason(await AskAsync(_duty, ContainerRpcHandler.StartMethod, new { })));
        Assert.Empty(_host.Acts);
    }

    [Fact]
    public async Task ASetting_ChangesWhole_OrNotAtAll()
    {
        foreach (var args in new object[] { new { mode = "sometimes" }, new { mode = "auto", limit = 0 }, new { limit = "3" }, new { limit = ContainerIdleStop.MostLimit + 1 } })
            Assert.Equal("bad-request", Reason(await AskAsync(_duty, ContainerRpcHandler.SettingMethod, args)));
        Assert.Equal((HostDutyMode.Report, ContainerIdleStop.DefaultLimit), (_duty.Mode, _duty.Limit));
        var now = (await AskAsync(_duty, ContainerRpcHandler.SettingMethod, new { mode = "auto", limit = 2 })).GetProperty("result");
        Assert.Equal(("auto", 2), (now.GetProperty("mode").GetString(), now.GetProperty("limit").GetInt32()));
    }

    [Fact]
    public async Task AModeTheEnvironmentSets_IsPinned()
    {
        using var pinned = new ContainerIdleStop(_host, () => new ContainerSettings(), envMode: "off", time: _time);
        Assert.Equal("pinned", Reason(await AskAsync(pinned, ContainerRpcHandler.SettingMethod, new { mode = "auto" })));
    }

    [Fact]
    public async Task AHostWhereUseCannotBeSeen_SaysSo()
    {
        Assert.False((await AskAsync(null, ContainerRpcHandler.ListMethod, new { })).GetProperty("result").GetProperty("supported").GetBoolean());
        foreach (var method in new[] { ContainerRpcHandler.StartMethod, ContainerRpcHandler.StopIdleMethod, ContainerRpcHandler.SettingMethod })
            Assert.Equal("unsupported", Reason(await AskAsync(null, method, new { name = "db" })));
    }
}

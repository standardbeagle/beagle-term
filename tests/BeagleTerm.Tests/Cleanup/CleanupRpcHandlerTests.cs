using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Cleanup;
using BeagleTerm.SessionServer.HostDuties;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Cleanup;

/// <summary>The wire of the disk clean-up: who may do what, and what a refusal says.</summary>
public sealed class CleanupRpcHandlerTests : IDisposable
{
    private readonly CleanupRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static async Task<JsonElement> AskAsync(DiskCleanup? duty, string method, object args, bool terminal = false)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        if (terminal) client.MarkProcessCaller();
        var request = JsonRpcProtocol.TryParseRequest(JsonRpcProtocol.SerializeRequest(1, method, args))!;
        await new CleanupRpcHandler(duty).HandleAsync(method, client, request, CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.Clone();
    }

    private static string? Reason(JsonElement answer) => answer.GetProperty("error").GetProperty("data").GetProperty("reason").GetString();

    [SkippableFact]
    public async Task ATerminal_MayOnlyLook()
    {
        var folder = _rig.Leave("old/file");
        _rig.Restart(mode: null);
        foreach (var (method, args) in new (string, object)[] { (CleanupRpcHandler.RunMethod, new { }), (CleanupRpcHandler.UndoMethod, new { name = "x" }), (CleanupRpcHandler.SettingMethod, new { mode = "auto" }), (CleanupRpcHandler.SettingMethod, new { limit = 9 }) })
            Assert.Equal("terminal-refused", Reason(await AskAsync(_rig.Duty, method, args, terminal: true)));
        Assert.Equal((HostDutyMode.Report, DiskCleanup.DefaultLimit, true), (_rig.Duty.Mode, _rig.Duty.Limit, Directory.Exists(folder)));
        var list = (await AskAsync(_rig.Duty, CleanupRpcHandler.ListMethod, new { }, terminal: true)).GetProperty("result");
        Assert.Equal(("due", folder), (list.GetProperty("items")[0].GetProperty("verdict").GetString(), list.GetProperty("items")[0].GetProperty("path").GetString()));
    }

    [SkippableFact]
    public async Task ARun_AndWhatItFreed_AreInTheList()
    {
        _rig.Leave("old/file");
        var run = (await AskAsync(_rig.Duty, CleanupRpcHandler.RunMethod, new { })).GetProperty("result");
        Assert.Equal("freed", run.GetProperty("done")[0].GetProperty("state").GetString());
        var list = (await AskAsync(_rig.Duty, CleanupRpcHandler.ListMethod, new { })).GetProperty("result");
        Assert.Equal(_rig.Duty.Total, list.GetProperty("freed").GetInt64());
        Assert.Equal(_rig.Duty.Total, list.GetProperty("hours")[0].GetProperty("bytes").GetInt64());
        Assert.Equal("freed", list.GetProperty("records")[0].GetProperty("state").GetString());
    }

    [SkippableFact]
    public async Task OnePath_IsAskedAbout_ByItselfOrByWhatIsInIt()
    {
        var folder = _rig.Leave("old/file");
        _rig.Leave("other/file");
        foreach (var path in new[] { folder, Path.Combine(folder, "file") })
            Assert.Equal(folder, Assert.Single((await AskAsync(_rig.Duty, CleanupRpcHandler.ListMethod, new { path })).GetProperty("result").GetProperty("items").EnumerateArray()).GetProperty("path").GetString());
    }

    [SkippableFact]
    public async Task ASetting_ChangesWhole_OrNotAtAll()
    {
        _rig.Restart(mode: null);
        foreach (var args in new object[] { new { mode = "sometimes" }, new { mode = "auto", limit = 0 }, new { limit = "3" }, new { limit = DiskCleanup.MostLimit + 1 } })
            Assert.Equal("bad-request", Reason(await AskAsync(_rig.Duty, CleanupRpcHandler.SettingMethod, args)));
        Assert.Equal((HostDutyMode.Report, DiskCleanup.DefaultLimit), (_rig.Duty.Mode, _rig.Duty.Limit));
        var now = (await AskAsync(_rig.Duty, CleanupRpcHandler.SettingMethod, new { mode = "auto", limit = 2 })).GetProperty("result");
        Assert.Equal(("auto", 2), (now.GetProperty("mode").GetString(), now.GetProperty("limit").GetInt32()));
        _rig.Restart(mode: "off");
        Assert.Equal("pinned", Reason(await AskAsync(_rig.Duty, CleanupRpcHandler.SettingMethod, new { mode = "auto" })));
    }

    [SkippableFact]
    public async Task AnUndo_ThatIsRefused_SaysWhy()
    {
        Assert.Equal("bad-request", Reason(await AskAsync(_rig.Duty, CleanupRpcHandler.UndoMethod, new { })));
        Assert.Equal("not-found", Reason(await AskAsync(_rig.Duty, CleanupRpcHandler.UndoMethod, new { name = "nothing" })));
    }

    [SkippableFact]
    public async Task WhereNothingIsCleanedUp_EveryMethodSaysSo()
    {
        Assert.False((await AskAsync(null, CleanupRpcHandler.ListMethod, new { })).GetProperty("result").GetProperty("supported").GetBoolean());
        foreach (var method in new[] { CleanupRpcHandler.RunMethod, CleanupRpcHandler.UndoMethod, CleanupRpcHandler.SettingMethod })
            Assert.Equal("unsupported", Reason(await AskAsync(null, method, new { })));
    }
}

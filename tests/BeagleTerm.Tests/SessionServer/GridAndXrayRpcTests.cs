using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Tests.Helpers;
using BeagleTerm.Tests.Integration;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// The daemon's half of the X-ray and the two-way grid, over the wire: <c>sm.exec { xray: true }</c> sends
/// <c>sm.xray</c> before <c>sm.complete</c>; <c>sm.grid.select</c> makes rows <c>$sel</c>; <c>sm.grid.editPlan</c>
/// answers the exact command and runs nothing.
/// </summary>
[Trait("Category", "Integration")]
[Collection("IntegrationServer")]
public class GridAndXrayRpcTests : IAsyncLifetime
{
    private InProcessSessionServer _server = null!;
    private ISessionBridge _bridge = null!;
    private readonly TestTempDir _temp = TestTempDir.Create("grid");
    private string _dir => _temp.Path;

    public async Task InitializeAsync()
    {
        (_server, _bridge) = await InProcessSessionServer.CreateAsync();
        File.WriteAllText(Path.Combine(_dir, "one.txt"), "1");
        File.WriteAllText(Path.Combine(_dir, "two.txt"), "22");
    }

    public async Task DisposeAsync()
    {
        await _server.DisposeAsync();
        _temp.Dispose();
    }

    private async Task<string> ConnectAsync(string key)
    {
        var connect = await _bridge.SendRequestAsync("sm.connect", new { connectionKind = "local", sessionKey = key });
        Assert.False(connect.IsError, connect.Error?.Message);
        return connect.Result!.Value.GetProperty("sessionManagerId").GetString()!;
    }

    /// <summary>Runs a command and returns the notifications it produced, in order, up to its sm.complete.</summary>
    private async Task<List<(string Method, JsonElement Params)>> ExecAsync(string smId, string command, bool xray, bool bashMode = false)
    {
        var seen = new ConcurrentQueue<(string, JsonElement)>();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void On(object? s, WorkspaceNotificationEventArgs e)
        {
            if (e.Params is { } p) seen.Enqueue((e.Method, p.Clone()));
            if (e.Method == "sm.complete") done.TrySetResult();
        }
        _bridge.NotificationReceived += On;
        try
        {
            var exec = await _bridge.SendRequestAsync("sm.exec", new { command, sessionId = smId, bashMode, xray });
            Assert.False(exec.IsError, exec.Error?.Message);
            await done.Task.WaitAsync(TestTimeouts.Hang);
        }
        finally { _bridge.NotificationReceived -= On; }
        return seen.ToList();
    }

    private string Quoted => "'" + _dir.Replace("'", "''") + "'";

    [Fact]
    public async Task An_xrayed_command_reports_its_stages_before_it_completes()
    {
        var smId = await ConnectAsync("xr-wire");
        var frames = await ExecAsync(smId, $"Get-ChildItem -LiteralPath {Quoted} | Where-Object Length -gt 1 | Sort-Object Name", xray: true);

        var methods = frames.Select(f => f.Method).ToList();
        var xrayAt = methods.IndexOf("sm.xray");
        Assert.True(xrayAt >= 0, string.Join(",", methods));
        Assert.True(xrayAt < methods.IndexOf("sm.complete"));
        var stages = frames[xrayAt].Params.GetProperty("stages");
        Assert.Equal(3, stages.GetArrayLength());
        Assert.Equal(2, stages[0].GetProperty("count").GetInt32());
        Assert.Equal("filtered", stages[0].GetProperty("nextStage").GetString());
    }

    [Theory]
    [InlineData("echo one | grep one", new[] { "echo one", "grep one" })]
    [InlineData("echo one | grep one | Select-Object -First 1", new[] { "echo one", "grep one", "Select-Object -First 1" })]
    [InlineData("echo 'one|two' | grep \"e|t\"", new[] { "echo 'one|two'", "grep \"e|t\"" })]
    public async Task A_bash_lines_stages_are_named_as_typed(string line, string[] typed)
    {
        Assert.Equal(typed, await BashStageTextsAsync(line));
    }

    [Fact]
    public async Task A_bash_line_that_ran_as_more_stages_than_typed_keeps_the_names_of_what_ran()
    {
        // Select-String reads text, so the translation puts a stage of its own in front of it.
        var texts = await BashStageTextsAsync("echo one | Select-String one");

        Assert.Equal(3, texts.Length);
        Assert.StartsWith("Invoke-BashEcho", texts[0]);
    }

    private async Task<string[]> BashStageTextsAsync(string line)
    {
        var smId = await ConnectAsync("xr-typed");
        var frames = await ExecAsync(smId, line, xray: true, bashMode: true);
        var report = Assert.Single(frames, f => f.Method == "sm.xray");
        return report.Params.GetProperty("stages").EnumerateArray().Select(s => s.GetProperty("text").GetString()!).ToArray();
    }

    [Fact]
    public async Task Without_the_flag_there_is_no_xray()
    {
        var smId = await ConnectAsync("xr-off");
        var frames = await ExecAsync(smId, "1..3 | Sort-Object -Descending", xray: false);
        Assert.DoesNotContain(frames, f => f.Method == "sm.xray");
    }

    [Fact]
    public async Task Selected_rows_become_sel_and_an_edit_is_planned_not_run()
    {
        var smId = await ConnectAsync("grid-sel");
        var frames = await ExecAsync(smId, $"Get-ChildItem -LiteralPath {Quoted} | Sort-Object Name", xray: false);
        var rowIds = frames.Where(f => f.Method == "sm.object")
            .Select(f => f.Params.GetProperty("data").GetProperty("id").GetString()!).ToList();
        Assert.Equal(2, rowIds.Count);

        var select = await _bridge.SendRequestAsync("sm.grid.select", new { sessionManagerId = smId, rowIds = new[] { rowIds[1], "gone" } });
        Assert.False(select.IsError, select.Error?.Message);
        Assert.Equal(1, select.Result!.Value.GetProperty("count").GetInt32());
        Assert.Equal("gone", select.Result!.Value.GetProperty("missing")[0].GetString());

        await ExecAsync(smId, "$global:selName = $sel[0].Name", xray: false);
        var name = await _bridge.SendRequestAsync("sm.variable.get", new { sessionManagerId = smId, name = "selName" });
        Assert.Equal("two.txt", name.Result!.Value.GetProperty("value").GetString());

        var cells = await _bridge.SendRequestAsync("sm.grid.editable", new { sessionManagerId = smId, rowIds = new[] { rowIds[0] } });
        Assert.Contains(cells.Result!.Value.GetProperty("cells").GetProperty(rowIds[0]).EnumerateArray(),
            c => c.GetProperty("property").GetString() == "Name");

        var plan = await _bridge.SendRequestAsync("sm.grid.editPlan",
            new { sessionManagerId = smId, rowId = rowIds[0], property = "Name", value = "uno.txt" });
        Assert.True(plan.Result!.Value.GetProperty("editable").GetBoolean());
        Assert.Equal($"Rename-Item -LiteralPath '{Path.Combine(_dir, "one.txt")}' -NewName 'uno.txt'",
            plan.Result!.Value.GetProperty("command").GetString());
        Assert.True(File.Exists(Path.Combine(_dir, "one.txt")), "a plan runs nothing");

        var refused = await _bridge.SendRequestAsync("sm.grid.editPlan",
            new { sessionManagerId = smId, rowId = rowIds[0], property = "Length", value = "5" });
        Assert.False(refused.Result!.Value.GetProperty("editable").GetBoolean());
    }

    [Fact]
    public async Task A_malformed_row_list_is_refused()
    {
        var smId = await ConnectAsync("grid-bad");
        var bad = await _bridge.SendRequestAsync("sm.grid.select", new { sessionManagerId = smId, rowIds = new object[] { 1, 2 } });
        Assert.True(bad.IsError);
    }
}

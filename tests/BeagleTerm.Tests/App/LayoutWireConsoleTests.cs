using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;

namespace BeagleTerm.Tests.App;

/// <summary>
/// Restore says what each row is to the desktop's console (docs/features/cli.md). Without it the window drew a
/// machine shell as a tab of its own, and the console's own record of that machine stayed "connecting".
/// </summary>
public sealed class LayoutWireConsoleTests
{
    [Fact]
    public void RestoredPayload_SaysWhichRowIsTheConsole_AndWhichAreItsMachineShells()
    {
        var settings = new ConsoleSettings([new("u@home:22", 1), new("u@box:22", 2, "m2")], "u@box:22", ConsoleSettings.Pwsh);
        var cli = new ProcessSnapshot("cli", "shell", "powershell", null, null, null, null, null, "running", true, 0,
            Role: CliRoles.Cli, Console: settings);
        var machine = new ProcessSnapshot("m2", "box", "powershell", null, null, "ssh", "workspace://u@box", null, "running", false, 1,
            Role: CliRoles.MachineShell, ConsoleOf: "cli");
        var desktop = new DesktopSnapshot("d1", "Desk", 0, true, "cli", DateTime.UtcNow, [cli, machine]);

        var rows = JsonSerializer.SerializeToElement(LayoutWire.ToRestoredPayload(new LayoutSnapshot([desktop], "d1")))
            .GetProperty("desktops")[0].GetProperty("processes");

        Assert.Equal("cli", rows[0].GetProperty("role").GetString());
        Assert.Equal("machine-shell", rows[1].GetProperty("role").GetString());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("console").ValueKind);
        var console = rows[0].GetProperty("console");
        Assert.Equal("u@box:22", console.GetProperty("target").GetString());
        Assert.Equal("pwsh", console.GetProperty("shell").GetString());
        var second = console.GetProperty("hosts")[1];
        Assert.Equal(("u@box:22", 2, "m2", false), (second.GetProperty("hostKey").GetString(), second.GetProperty("number").GetInt32(),
            second.GetProperty("processId").GetString(), second.GetProperty("closed").GetBoolean()));
    }
}

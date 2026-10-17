using System.Diagnostics;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using Xunit;
using Xunit.Abstractions;

namespace BeagleTerm.Tests.Perf;

/// <summary>
/// What the GUI's store costs per write: a history insert, and one layout mutation on a
/// realistically populated layout (every mutation reloads the layout from the store, because the
/// store is shared with other processes). Reported, never asserted — run it explicitly:
/// <c>tman testf "FullyQualifiedName~StoreWriteCostProbe"</c> with a detailed console logger.
/// </summary>
[Trait("Category", "Perf")]
public class StoreWriteCostProbe(ITestOutputHelper output)
{
    [Fact]
    public void HistoryInsert_And_LayoutMutation_Cost()
    {
        using var store = TempStore.Create();

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 500; i++)
        {
            store.AddHistoryEntry(new ConnectionHistoryEntry
            {
                SourceKind = "ssh", SourceUri = $"host-{i}", Command = "pwsh", UsedAt = DateTime.UtcNow,
            });
        }
        var historyMs = sw.Elapsed.TotalMilliseconds;

        var layout = new LayoutService(store);
        var desktops = new List<string>();
        for (var d = 0; d < 10; d++)
        {
            var id = layout.CreateDesktop($"D{d}");
            desktops.Add(id);
            for (var p = 0; p < 5; p++)
                layout.AddProcess(id, new DesktopProcess
                {
                    Id = $"{id}-p{p}", DesktopId = id, Name = $"p{p}", Type = "powershell",
                });
            for (var a = 0; a < 3; a++)
                layout.RecordAttachment(id, $"{id}-a{a}", DesktopAttachmentKinds.Pty, command: "htop");
        }

        const int mutations = 200;
        sw.Restart();
        for (var i = 0; i < mutations; i++)
            layout.RenameDesktop(desktops[i % desktops.Count], $"renamed-{i}");
        var renameMs = sw.Elapsed.TotalMilliseconds;

        sw.Restart();
        for (var i = 0; i < mutations; i++)
            layout.SetForeground(desktops[i % desktops.Count], $"{desktops[i % desktops.Count]}-p{i % 5}");
        var foregroundMs = sw.Elapsed.TotalMilliseconds;

        output.WriteLine($"500 history inserts: {historyMs:F0} ms ({historyMs / 500:F2} ms each)");
        output.WriteLine($"rename on 10 desktops x 5 processes x 3 attachments: {renameMs / mutations:F2} ms each");
        output.WriteLine($"setForeground, same layout: {foregroundMs / mutations:F2} ms each");
    }
}

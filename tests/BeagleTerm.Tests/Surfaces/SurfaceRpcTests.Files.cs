using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Posts;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

public partial class SurfaceRpcTests
{
    [Fact]
    public async Task AFormsFiles_ReachTheEmitter_BesideItsValues_AndOnlyFromTheDaemon()
    {
        using var root = TestTempDir.Create("surface-files");
        var rig = NewRig();
        var paste = new PasteRpcHandler(Path.Combine(root.Path, "pasted-images"));
        rig.Handler.FileSource = paste;
        await CallAsync(rig, rig.Cli, "surface.post", Approval());
        var upload = paste.Begin("a.txt", 1, AnswerFiles.SurfaceKey("p-agent", "plan", null))!;
        PasteUploads.Finish(paste, upload, [7]);

        Assert.Equal("bad-request", Reason(await CallAsync(rig, rig.Gui, "surface.action", new
        {
            ownerProcessId = "p-agent", id = "plan", actionId = "reject", values = new { attachedFiles = new[] { new { path = "/etc/passwd" } } },
        })));
        var firstRound = paste.Begin("b.txt", 1, AnswerFiles.SurfaceKey("p-agent", "plan", 1))!;
        PasteUploads.Finish(paste, firstRound, [8]);
        Assert.Equal(AnswerFiles.GoneReason, Reason(await CallAsync(rig, rig.Gui, "surface.action", new
        {
            ownerProcessId = "p-agent", id = "plan", actionId = "reject", values = new { round = 2 }, files = new[] { new { uploadId = firstRound } },
        })));
        Assert.Equal(0, rig.Handler.Store.EventCount("p-agent"));

        Result(await CallAsync(rig, rig.Gui, "surface.action", new
        {
            ownerProcessId = "p-agent", id = "plan", actionId = "reject", values = new { comment = "see this", round = 7 }, files = new[] { new { uploadId = upload, question = "q1" } },
        }));
        var e = Assert.Single(Result(await CallAsync(rig, rig.Cli, "surface.waitEvent", new { @as = "p-agent", surfaceId = "plan", waitMs = 10_000 }))
            .GetProperty("events").EnumerateArray());
        Assert.Equal("see this", e.GetProperty("values").GetProperty("comment").GetString());
        var file = Assert.Single(e.GetProperty("values").GetProperty("attachedFiles").EnumerateArray());
        Assert.Equal([7], await File.ReadAllBytesAsync(file.GetProperty("path").GetString()!));
        Assert.Equal("q1", file.GetProperty("question").GetString());
    }
}

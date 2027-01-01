using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.LiveUpgrade;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.SessionServer.Surfaces;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace BeagleTerm.Tests.Surfaces;

/// <summary>A page too large for one request: sent in parts, named to a window, read back in parts (docs/features/surfaces.md, Pages).</summary>
public partial class SurfaceRpcTests
{
    internal static string BigPage(int bytes) => "<p title=\"q\">" + new string('x', bytes - 17) + "</p>";
    internal static string Sha(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    /// <summary>What bctl does with <c>--html-file</c>: begin, the parts in order. The finished upload's id.</summary>
    internal static async Task<string> UploadAsync(Rig rig, Peer peer, string html)
    {
        var utf8 = Encoding.UTF8.GetBytes(html);
        var begun = Result(await CallAsync(rig, peer, "page.begin", new { bytes = utf8.Length, sha256 = Sha(html) }));
        var id = begun.GetProperty("page").GetString()!;
        var part = begun.GetProperty("partBytes").GetInt32();
        for (var at = 0; at < utf8.Length; at += part)
        {
            var n = Math.Min(part, utf8.Length - at);
            var r = Result(await CallAsync(rig, peer, "page.part", new { page = id, offset = at, data = Convert.ToBase64String(utf8, at, n) }));
            Assert.Equal(at + n == utf8.Length, r.GetProperty("done").GetBoolean());
        }
        return id;
    }

    internal static async Task<string> ReadPageAsync(Rig rig, Peer peer, string hash)
    {
        var all = new List<byte>();
        int total;
        do
        {
            var r = Result(await CallAsync(rig, peer, "page.read", new { hash, offset = all.Count }));
            total = r.GetProperty("bytes").GetInt32();
            all.AddRange(Convert.FromBase64String(r.GetProperty("data").GetString()!));
        } while (all.Count < total);
        return Encoding.UTF8.GetString(all.ToArray());
    }

    [Fact]
    public async Task APageWithPictures_IsSentInParts_NamedToAWindowThatReadsPages_AndCarriedWholeToAnOlderOne()
    {
        var rig = NewRig();
        await CallAsync(rig, rig.Gui, "surface.list", new { subscribe = true, pages = true });
        await CallAsync(rig, rig.Stranger, "surface.list", new { subscribe = true });
        rig.Gui.Sink.SetLength(0);
        rig.Stranger.Sink.SetLength(0);
        var html = BigPage(1_400_000);

        var upload = await UploadAsync(rig, rig.Cli, html);
        var reply = Result(await CallAsync(rig, rig.Cli, "surface.post", new { id = "report", kind = "frame", page = upload, data = new { step = 1 } }));

        // The poster is an agent: its page does not come back into its context.
        Assert.False(reply.GetProperty("surface").GetProperty("data").TryGetProperty("html", out _));
        var light = (await NotificationAsync(rig.Gui, "surface.changed")).GetProperty("surface").GetProperty("data");
        Assert.False(light.TryGetProperty("html", out _));
        Assert.Equal(1, light.GetProperty("step").GetInt32());
        Assert.Equal(Sha(html), light.GetProperty("page").GetProperty("hash").GetString());
        var whole = (await NotificationAsync(rig.Stranger, "surface.changed")).GetProperty("surface").GetProperty("data");
        Assert.Equal(html, whole.GetProperty("html").GetString());

        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));
        Assert.Equal(0, rig.Handler.Pages.CountForTest);
    }

    [Fact]
    public async Task NewValues_KeepThePage_AndAClosedSurfacesPageIsNotReadable()
    {
        var rig = NewRig();
        var html = BigPage(700_000);
        await CallAsync(rig, rig.Cli, "surface.post", new { id = "report", kind = "frame", page = await UploadAsync(rig, rig.Cli, html) });
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "report", data = new { step = 2 } }));

        var held = rig.Handler.Store.Get("p-agent", "report")!;
        Assert.Equal(html, held.Data.GetProperty("html").GetString());
        Assert.Equal(2, held.Data.GetProperty("step").GetInt32());
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, Sha(html)));

        Result(await CallAsync(rig, rig.Cli, "surface.post", new { id = "plain", kind = "frame", data = new { html = "<p>a</p>", step = 1 } }));
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "plain", data = new { html = "<p>b</p>" } }));
        Assert.False(rig.Handler.Store.Get("p-agent", "plain")!.Data.TryGetProperty("step", out _));
        // A new page alone keeps the values when the caller asks for it; without, data is replaced whole, as before.
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "report", keepData = true, data = new { html = "<p>small</p>" } }));
        held = rig.Handler.Store.Get("p-agent", "report")!;
        Assert.Equal("<p>small</p>", held.Data.GetProperty("html").GetString());
        Assert.Equal(2, held.Data.GetProperty("step").GetInt32());
        Result(await CallAsync(rig, rig.Cli, "surface.update", new { id = "report", keepData = true, page = await UploadAsync(rig, rig.Cli, html) }));
        Assert.Equal(2, rig.Handler.Store.Get("p-agent", "report")!.Data.GetProperty("step").GetInt32());

        Result(await CallAsync(rig, rig.Cli, "surface.close", new { id = "report" }));
        Assert.Equal("no-page", Reason(await CallAsync(rig, rig.Gui, "page.read", new { hash = Sha(html) })));
    }

    [Fact]
    public async Task APageOverTheOneRequestLimit_IsRefusedWithBothSizes_AndHowToSendIt()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new { id = "report", kind = "frame", data = new { html = BigPage(528 * 1024) } });

        Assert.Equal("too-large", Reason(reply));
        var said = reply.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("528 KB", said);
        Assert.Contains("512 KB", said);
        Assert.Contains("--html-file", said);
        // Counted as the page is, not as JSON spells it: a page of brackets and quotes under the limit fits.
        Result(await CallAsync(rig, rig.Cli, "surface.post", new { id = "marks", kind = "frame", data = new { html = new string('<', 500 * 1024) } }));
    }

    [Fact]
    public async Task TheDataBesideAPage_HasALimitOfItsOwn_WhichTheRefusalNames()
    {
        var rig = NewRig();
        var reply = await CallAsync(rig, rig.Cli, "surface.post", new { id = "report", kind = "frame", data = new { html = "<p>x</p>", rows = new string('x', 600 * 1024) } });

        Assert.Equal("too-large", Reason(reply));
        var said = reply.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("beside the page", said);
        Assert.Contains("512 KB", said);
    }

    [Fact]
    public async Task AnUpload_IsItsConnectionsOwn_InOrder_Whole_AndWhatWasDeclared()
    {
        var rig = NewRig();
        const string html = "<p>hello</p>";
        var utf8 = Encoding.UTF8.GetBytes(html);
        async Task<string> Begin(int bytes, string sha) =>
            Result(await CallAsync(rig, rig.Cli, "page.begin", new { bytes, sha256 = sha })).GetProperty("page").GetString()!;
        Task<JsonElement> Part(Peer who, string page, int offset, byte[] data) =>
            CallAsync(rig, who, "page.part", new { page, offset, data = Convert.ToBase64String(data) });

        var id = await Begin(utf8.Length, Sha(html));
        Assert.Equal("no-upload", Reason(await Part(rig.Stranger, id, 0, utf8)));
        Assert.Equal("bad-offset", Reason(await Part(rig.Cli, id, 3, utf8[3..])));
        Assert.Equal("bad-part", Reason(await Part(rig.Cli, id, 0, [.. utf8, 1])));
        Result(await Part(rig.Cli, id, 0, utf8[..5]));
        Assert.Equal("unfinished", Reason(await CallAsync(rig, rig.Cli, "surface.post", new { id = "r", kind = "frame", page = id })));
        Assert.True(Result(await Part(rig.Cli, id, 5, utf8[5..])).GetProperty("done").GetBoolean());

        var other = await Begin(utf8.Length, Sha("something else"));
        Assert.Equal("bad-page", Reason(await Part(rig.Cli, other, 0, utf8)));

        Assert.Equal("too-large", Reason(await CallAsync(rig, rig.Cli, "page.begin", new { bytes = PageUploads.MaxPageBytes + 1, sha256 = Sha(html) })));
        await Begin(10, Sha(html));
        Assert.Equal("too-many", Reason(await CallAsync(rig, rig.Cli, "page.begin", new { bytes = 10, sha256 = Sha(html) })));

        rig.Handler.CleanupClient(rig.Cli.Client.Id);
        Assert.Equal(0, rig.Handler.Pages.CountForTest);
    }

    [Fact]
    public void UploadsNobodyFinishes_AreBounded_AndGoAfterAWhile()
    {
        var time = new FakeTimeProvider();
        var pages = new PageUploads(time);
        var sha = Sha("x");
        var begun = 0;
        while (pages.Begin("c" + begun, PageUploads.MaxPageBytes, sha).Refused is null) begun++;
        Assert.Equal(PageUploads.MaxStagedBytes / PageUploads.MaxPageBytes, begun);

        time.Advance(PageUploads.IdleLimit + TimeSpan.FromSeconds(1));
        Assert.Null(pages.Begin("late", PageUploads.MaxPageBytes, sha).Refused);
        Assert.Equal(1, pages.CountForTest);
    }

    [Fact]
    public async Task AQuestionOverALargePage_KeepsThePageWithItsPost()
    {
        var rig = NewRig();
        var html = BigPage(700_000);
        await CallAsync(rig, rig.Cli, "surface.post", new
        {
            id = "design", kind = "frame", title = "Which layout?", page = await UploadAsync(rig, rig.Cli, html),
            actions = new[] { new { id = "a", label = "A" }, new { id = "b", label = "B" } },
        });
        // The question is a post once its asker waits: its page is readable by the same hash after the surface has gone.
        var waiting = CallAsync(rig, rig.Cli, "surface.waitEvent", new { surfaceId = "design", waitMs = 200 });
        await waiting.WaitAsync(Bound);
        var post = Assert.Single(rig.Handler.Delivery.Posts.List());
        Assert.Equal(Sha(html), post.Surface!.PageHash);
        Assert.Equal(html, await ReadPageAsync(rig, rig.Gui, post.Surface.PageHash!));
    }

    /// <summary>The surfaces travel in one document with the terminals, which are held still meanwhile (docs/design/live-upgrade.md).</summary>
    [Fact]
    public async Task ALiveUpgrade_CarriesTheLargestPages_AndTheyAreReadByTheSameName()
    {
        var donor = NewRig();
        var hashes = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var html = $"<h1>{i}</h1><img src=\"data:image/png;base64,"
                + Convert.ToBase64String(RandomNumberGenerator.GetBytes((PageUploads.MaxPageBytes - 100) / 4 * 3)) + "\">";
            var post = await CallAsync(donor, donor.Cli, "surface.post", new { id = $"big{i}", kind = "frame", page = await UploadAsync(donor, donor.Cli, html) });
            Assert.True(post.TryGetProperty("result", out _), post.ToString());
            hashes.Add(Sha(html));
        }

        var manifest = new HandoverManifest { Surfaces = [donor.Handler.Store.ExportOwner("p-agent")!] };
        var wire = JsonSerializer.SerializeToNode(manifest, HandoverManifest.Json)!.ToJsonString(HandoverManifest.Json);
        Assert.InRange(wire.Length, PageUploads.MaxPageBytes, HandoverManifestLimits.MaxDocumentChars / 4);

        var successor = NewRig();
        Assert.Equal(2, successor.Handler.Store.ImportOwner(Assert.Single(JsonSerializer.Deserialize<HandoverManifest>(wire, HandoverManifest.Json)!.Surfaces!)));
        foreach (var hash in hashes) Assert.Equal(hash, Sha(await ReadPageAsync(successor, successor.Gui, hash)));
    }
}

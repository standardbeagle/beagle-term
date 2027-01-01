using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/surface-page.kdl against the daemon's surfaces and pages (<see cref="DaemonOverFiles"/>): a claude terminal that shows a page
/// too large for memory, and the user's window that reads it.
///
/// Bindings (docs/features/surfaces.md, Pages):
///   show / showUnsaved      page.begin, page.part, then surface.post {id: design, page, actions}
///   ask / answer / withdraw surface.waitEvent {waitMs: 1}, surface.action from the window, surface.close
///   fills / frees           writes to pages fail inside SQLite, or work again (<see cref="PostsFile.Refuse"/>)
///   upgrade*                another daemon over the same file imports what this one exports; the first stays open
///   donorCleansUp           the first removes its copy, and an older build's clean-up statement runs on the file
///   settles / dies          the daemon that is left does what it does once it has the file to itself
/// Observed: surface.list {pages: true} and page.read for the surface and where its record has the text; the post and its page; and,
/// with one daemon, that the file has no page nothing shows.
/// </summary>
sealed class SurfacePageDriver : IScenarioDriver
{
    public const string Fixture = "a-surface-with-a-large-page";

    private static readonly byte[] Html = Encoding.UTF8.GetBytes($"<!doctype html><title>q</title><p>{new string('x', PageShelf.MaxInMemory + 1)}</p>");
    private static readonly string Hash = Convert.ToHexString(SHA256.HashData(Html)).ToLowerInvariant();

    private readonly PostsFile _file;
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _token;
    private readonly List<DaemonOverFiles> _ended = [];
    private DaemonOverFiles _daemon;
    private DaemonOverFiles? _donor;
    private bool _refuses;

    public SurfacePageDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _token = ProcessTokens.Issue(_asker);
        _daemon = Start();
    }

    private DaemonOverFiles Start()
    {
        var daemon = new DaemonOverFiles(_file.Path);
        daemon.Terminal(_asker, "claude");
        return daemon;
    }

    public void Dispose()
    {
        foreach (var d in _ended.Append(_daemon)) d.Dispose();
        _donor?.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    private Task<JsonElement> AgentAsync(Peer peer, string method, JsonObject args)
    {
        args["callerToken"] = _token;
        return Rpc.CallAsync(_daemon.Surfaces, peer, method, args);
    }

    private async Task<Reply> ShowAsync()
    {
        var cli = _daemon.NewPeer();
        var begun = await AgentAsync(cli, "page.begin", new JsonObject { ["bytes"] = Html.Length, ["sha256"] = Hash });
        if (Rpc.Refusal(begun) is { } refused) return refused;
        var page = begun.GetProperty("result").GetProperty("page").GetString();
        for (var at = 0; at < Html.Length; at += PageUploads.MaxPartBytes)
            if (Rpc.Refusal(await AgentAsync(cli, "page.part", new JsonObject
                {
                    ["page"] = page, ["offset"] = at, ["data"] = Convert.ToBase64String(Html, at, Math.Min(PageUploads.MaxPartBytes, Html.Length - at)),
                })) is { } part) return part;
        return Rpc.Refusal(await AgentAsync(cli, "surface.post", new JsonObject
        {
            ["id"] = "design", ["kind"] = "frame", ["title"] = "Which layout?", ["page"] = page,
            ["actions"] = new JsonArray(new JsonObject { ["id"] = "a", ["label"] = "A" }),
        })) ?? Reply.Done();
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "fills":
            case "frees":
                _refuses = r.Action == "fills";
                _file.Refuse("pages", _refuses, "INSERT");
                return Reply.Done();
            case "show":
            case "showUnsaved":
                return await ShowAsync();
            case "ask":
                return Rpc.Refusal(await AgentAsync(_daemon.NewPeer(), "surface.waitEvent", new JsonObject { ["surfaceId"] = "design", ["waitMs"] = 1 })) ?? Reply.Done();
            case "answer":
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.action",
                    new JsonObject { ["ownerProcessId"] = _asker, ["id"] = "design", ["actionId"] = "a" })) ?? Reply.Done();
            case "withdraw":
                return Rpc.Refusal(await AgentAsync(_daemon.NewPeer(), "surface.close", new JsonObject { ["id"] = "design" })) ?? Reply.Done();
            case "upgrade":
            case "upgradeUnsaved":
            {
                var handed = _daemon.Surfaces.Store.ExportOwner(_asker)!;
                _donor = _daemon;
                _daemon = Start();
                return _daemon.Surfaces.Store.ImportOwner(handed) == 1 ? Reply.Done() : Reply.Fault("the surface was not taken over");
            }
            case "donorCleansUp":
                _donor!.Surfaces.Store.Remove(_asker, "design", "ended");
                _file.Read("DELETE FROM pages WHERE hash NOT IN (SELECT page_hash FROM posts WHERE page_hash IS NOT NULL) RETURNING hash");
                return Reply.Done();
            case "settles":
                _ended.Add(_donor!);
                _donor = null;
                _daemon.Posts.Store.SettlePages();
                return Reply.Done();
            case "dies":
                _ended.Add(_daemon);
                _daemon = Start();
                _daemon.Posts.Store.SettlePages();
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private async Task<bool> ReadsAsync(string hash)
    {
        var got = new MemoryStream();
        while (got.Length < Html.Length)
        {
            var frame = await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "page.read", new JsonObject { ["hash"] = hash, ["offset"] = got.Length });
            if (Rpc.Refusal(frame) is not null) return false;
            var part = Convert.FromBase64String(frame.GetProperty("result").GetProperty("data").GetString()!);
            if (part.Length == 0) return false;
            got.Write(part);
        }
        return got.ToArray().AsSpan().SequenceEqual(Html);
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        var post = _daemon.Posts.Store.List().SingleOrDefault(p => p.Surface is not null);
        switch (machine)
        {
            case "File": return Reply.Ok(_refuses ? "Refuses" : "Takes");
            case "Daemons": return Reply.Ok(_donor is null ? "One" : "Two");
            case "Surface":
            {
                var frame = await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "surface.list", new JsonObject { ["pages"] = true });
                var up = frame.GetProperty("result").GetProperty("surfaces").EnumerateArray().ToList();
                if (up.Count == 0)
                    return Reply.Ok(post is null && _donor is null && _file.Read("SELECT hash FROM pages").Count > 0 ? "None, and its page was left" : "None");
                if (!await ReadsAsync(up[0].GetProperty("data").GetProperty("page").GetProperty("hash").GetString()!)) return Reply.Ok("Unreadable");
                return Reply.Ok(_daemon.Surfaces.Store.Get(_asker, "design")!.PageOnShelf ? "OnDisk" : "InMemory");
            }
            case "Question":
            {
                if (post is null) return Reply.Ok("Unasked");
                if (!await ReadsAsync(post.Surface!.PageHash!)) return Reply.Ok($"{post.State}, without its page");
                return Reply.Ok(post.State switch { "open" => "Open", "answered" => "Answered", "withdrawn" => "Withdrawn", var s => $"Other({s})" });
            }
        }
        return Reply.Unsupported($"no machine {machine}");
    }
}

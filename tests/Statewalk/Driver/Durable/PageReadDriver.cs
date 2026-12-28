using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Pages;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/page-read.kdl against the daemon's pages (<see cref="DaemonOverFiles"/>): a claude terminal that posts a report with
/// a question, and the user's window that reads it.
///
/// Bindings (docs/features/surfaces.md, Pages):
///   begin / finish      page.begin {bytes, sha256}, then page.part {page, offset, data}, on the agent's connection
///   connectionEnds      what the daemon does when that connection is gone; the agent has a new one
///   post / replace      post.post {key: report, page: the upload, question}
///   answer / dismiss    post.answer {choices} and post.dismiss {ids}, from the window
///   open / openSecond   post.get {pages: true} for the page's hash, then page.read {hash, offset: 0}
///   rest / restOfReplaced   page.read {hash, offset} to the end; what was read is compared with the two pages
///   restart             another daemon over the same file
/// Observed: post.get for the page and the question, with the page read whole each time; page.part {offset: -1}, which takes
/// nothing, for the upload.
/// </summary>
sealed class PageReadDriver : IScenarioDriver
{
    public const string Fixture = "a-report-in-parts";

    private static readonly byte[] FirstPage = PageOf('1');
    private static readonly byte[] SecondPage = PageOf('2');

    private readonly PostsFile _file;
    private readonly string _asker = "sw-asker-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _askerToken;
    private readonly List<DaemonOverFiles> _ended = [];
    private DaemonOverFiles _daemon;
    private Peer _cli;
    private string? _post;
    private string? _upload;
    private bool _replaced;
    private string _read = "Idle";
    private string? _readHash;
    private MemoryStream _got = new();

    /// <summary>Two parts and a bit, so a read is never one reply.</summary>
    private static byte[] PageOf(char fill) =>
        Encoding.UTF8.GetBytes($"<!doctype html><title>{fill}</title><p>{new string(fill, PageUploads.MaxPartBytes * 2)}</p>");

    private static string Sha(byte[] page) => Convert.ToHexString(SHA256.HashData(page)).ToLowerInvariant();

    public PageReadDriver(string directory)
    {
        Directory.CreateDirectory(directory);
        _file = new PostsFile(directory);
        _askerToken = ProcessTokens.Issue(_asker);
        (_daemon, _cli) = Start();
    }

    private (DaemonOverFiles, Peer) Start()
    {
        var daemon = new DaemonOverFiles(_file.Path);
        daemon.Terminal(_asker, "claude");
        return (daemon, daemon.NewPeer());
    }

    public void Dispose()
    {
        foreach (var d in _ended.Append(_daemon)) d.Dispose();
        ProcessTokens.Revoke(_asker);
    }

    private byte[] Sending => _post is null ? FirstPage : SecondPage;

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "restart":
                _ended.Add(_daemon);
                (_daemon, _cli) = Start();
                return Reply.Done();
            case "begin":
            {
                var frame = await Rpc.CallAsync(_daemon.Surfaces, _cli, "page.begin",
                    new JsonObject { ["bytes"] = Sending.Length, ["sha256"] = Sha(Sending) });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                _upload = frame.GetProperty("result").GetProperty("page").GetString();
                return await SendAsync(0) ?? Reply.Done();
            }
            case "finish":
                for (var at = PageUploads.MaxPartBytes; at < Sending.Length; at += PageUploads.MaxPartBytes)
                    if (await SendAsync(at) is { } refused) return refused;
                return Reply.Done();
            case "connectionEnds":
                _daemon.Surfaces.CleanupClient(_cli.Client.Id);
                _cli = _daemon.NewPeer();
                return Reply.Done();
            case "post":
            case "replace":
            {
                var frame = await Rpc.CallAsync(_daemon.Posts, _cli, "post.post", new JsonObject
                {
                    ["callerToken"] = _askerToken, ["kind"] = "action", ["key"] = "report", ["scope"] = "host", ["title"] = "Which layout?",
                    ["page"] = _upload,
                    ["question"] = new JsonObject
                    {
                        ["options"] = new JsonArray(new JsonObject { ["id"] = "board", ["label"] = "Board" }, new JsonObject { ["id"] = "list", ["label"] = "List" }),
                    },
                });
                if (Rpc.Refusal(frame) is { } refused) return refused;
                var id = frame.GetProperty("result").GetProperty("post").GetProperty("id").GetString();
                if (_post is not null && id != _post) return Reply.Refused("another-post", $"posting the key again made {id} beside {_post}");
                _post = id;
                _replaced = r.Action == "replace";
                return Reply.Done();
            }
            case "answer":
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.answer",
                    new JsonObject { ["id"] = _post, ["choices"] = new JsonArray("board") })) ?? Reply.Done();
            case "dismiss":
                return Rpc.Refusal(await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.dismiss",
                    new JsonObject { ["ids"] = new JsonArray(_post) })) ?? Reply.Done();
            case "open":
            case "openSecond":
            {
                (_readHash, _got) = ((await PostAsync())?.Hash, new MemoryStream());
                if (_readHash is null) return Reply.Refused("no-page", "the post names no page");
                if (await PartAsync(_readHash, _got) is { } refused) return refused;
                _read = r.Action == "open" ? "PartOfFirst" : "PartOfSecond";
                return Reply.Done();
            }
            case "rest":
            case "restOfReplaced":
                while (true)
                {
                    var before = _got.Length;
                    if (await PartAsync(_readHash!, _got) is { } refused)
                    {
                        if (refused.Code != "no-page") return refused;
                        _read = "Refused";
                        return Reply.Done();
                    }
                    if (_got.Length == before || _got.Length >= Math.Max(FirstPage.Length, SecondPage.Length)) break;
                }
                _read = NameOf(_got.ToArray(), "Mixed");
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    private static string NameOf(byte[] page, string neither) =>
        page.AsSpan().SequenceEqual(FirstPage) ? "First" : page.AsSpan().SequenceEqual(SecondPage) ? "Second" : neither;

    private async Task<Reply?> SendAsync(int at) => Rpc.Refusal(await Rpc.CallAsync(_daemon.Surfaces, _cli, "page.part", new JsonObject
    {
        ["page"] = _upload, ["offset"] = at,
        ["data"] = Convert.ToBase64String(Sending, at, Math.Min(PageUploads.MaxPartBytes, Sending.Length - at)),
    }));

    /// <summary>The window's next page.read, added to what it has.</summary>
    private async Task<Reply?> PartAsync(string hash, MemoryStream got)
    {
        var frame = await Rpc.CallAsync(_daemon.Surfaces, _daemon.Window, "page.read", new JsonObject { ["hash"] = hash, ["offset"] = got.Length });
        if (Rpc.Refusal(frame) is { } refused) return refused;
        got.Write(Convert.FromBase64String(frame.GetProperty("result").GetProperty("data").GetString()!));
        return null;
    }

    private async Task<(string? Hash, string State, string? Resolved)?> PostAsync()
    {
        if (_post is null) return null;
        var frame = await Rpc.CallAsync(_daemon.Posts, _daemon.Window, "post.get", new JsonObject { ["id"] = _post, ["pages"] = true });
        if (Rpc.Refusal(frame) is { } refused) throw new InvalidOperationException($"post.get refused: {refused.Code}");
        var post = frame.GetProperty("result").GetProperty("post");
        return (post.TryGetProperty("page", out var page) && page.ValueKind == JsonValueKind.Object ? page.GetProperty("hash").GetString() : null,
            post.GetProperty("state").GetString()!,
            post.TryGetProperty("resolved", out var resolved) && resolved.ValueKind == JsonValueKind.Object ? resolved.GetProperty("reason").GetString() : null);
    }

    public async Task<Reply> ObserveAsync(string machine, string instance)
    {
        switch (machine)
        {
            case "Daemon": return Reply.Ok("Serving");
            // Its page has been replaced since: that is the scenario's to know, the window finds out with its next part.
            case "Read": return Reply.Ok(_read == "PartOfFirst" && _replaced ? "Stale" : _read);
            case "Upload":
            {
                var frame = await Rpc.CallAsync(_daemon.Surfaces, _cli, "page.part", new JsonObject { ["page"] = _upload ?? "pg-none", ["offset"] = -1, ["data"] = "" });
                if (Rpc.Refusal(frame) is not { } refused) return Reply.Fault("the daemon took a part at -1");
                if (refused.Code == "no-upload") return Reply.Ok("None");
                return Reply.Ok(refused.Message?.EndsWith($" {Sending.Length}", StringComparison.Ordinal) == true ? "Whole" : "Half");
            }
            case "Question":
            {
                if (await PostAsync() is not { } post) return Reply.Ok("Unasked");
                return Reply.Ok((post.State, post.Resolved) switch
                {
                    ("open", _) => "Open",
                    ("answered", _) => "Answered",
                    ("dismissed", _) => "Dismissed",
                    var (state, why) => $"Other({state}/{why})",
                });
            }
            case "Page":
            {
                if (await PostAsync() is not { } post) return Reply.Ok("None");
                if (post.Hash is null) return Reply.Ok("Unnamed");
                var whole = new MemoryStream();
                long before;
                do
                {
                    before = whole.Length;
                    if (whole.Length < FirstPage.Length && await PartAsync(post.Hash, whole) is { } refused) return Reply.Ok($"Unread({refused.Code})");
                } while (whole.Length != before);
                return Reply.Ok(NameOf(whole.ToArray(), "Other"));
            }
        }
        return Reply.Unsupported($"no machine {machine}");
    }
}

using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.SessionServer.Pages;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Surfaces;

/// <summary>
/// The pages of frame surfaces and HTML notices, in parts (docs/features/surfaces.md, Pages): <c>page.begin</c> and
/// <c>page.part</c> bring one in, <c>page.read</c> takes one out by its SHA-256.
/// </summary>
internal sealed partial class SurfaceRpcHandler
{
    /// <summary>A page up to this size travels with its surface; a larger one is named and fetched.</summary>
    internal const int MaxCarriedPageBytes = PageShelf.MaxInMemory;

    /// <summary>Pages being sent to this host. The post handler reads the same one (<c>post.post</c>'s <c>page</c>).</summary>
    internal PageUploads Pages { get; } = new();

    /// <summary>Subscribed windows that fetch a large page themselves.</summary>
    private readonly ConcurrentDictionary<string, bool> _pageReaders = new();

    /// <summary>
    /// Pages being read, as bytes: a window reads one in many parts, and encoding 16 MB for each would cost as many copies. One goes
    /// with its last part; one whose reader left goes when the room is needed, or when none was asked for in <see cref="PageUploads.IdleLimit"/>.
    /// </summary>
    private readonly List<(string Hash, byte[] Utf8)> _reading = [];
    private const int MaxReading = 3;
    private Timer? _readingOver;

    private void RegisterPages()
    {
        Register("page.begin", RpcWork.Plumbing, HandlePageBegin);
        Register("page.part", RpcWork.Plumbing, HandlePagePart);
        Register("page.read", RpcWork.Plumbing, HandlePageRead);
    }

    private static Refusal Refused(PageUploads.Refusal r) =>
        new(r.Message, new { reason = r.Reason, maxPageBytes = PageUploads.MaxPageBytes });

    /// <summary><c>page.begin {bytes, sha256}</c> → <c>{page, partBytes, maxBytes}</c>.</summary>
    private async Task HandlePageBegin(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var bytes = request.GetParam("bytes") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var b) ? b : 0;
        var (id, refused) = Pages.Begin(client.Id, bytes, request.GetStringParam("sha256"));
        if (refused is not null) { await RefuseAsync(client, request, Refused(refused), ct); return; }
        if (LateRegistration.UndoIfClientGone(client, () => Pages.ClientGone(client.Id))) return;
        await client.ReplyAsync(request, new { page = id, partBytes = PageUploads.MaxPartBytes, maxBytes = PageUploads.MaxPageBytes }, ct);
    }

    /// <summary><c>page.part {page, offset, data}</c> → <c>{received, done}</c>; <c>data</c> is base64, in order.</summary>
    private async Task HandlePagePart(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var offset = request.GetParam("offset") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var o) ? o : -1;
        var (received, done, refused) = Pages.Part(client.Id, request.GetStringParam("page"), offset, request.GetStringParam("data"));
        if (refused is not null) { await RefuseAsync(client, request, Refused(refused), ct); return; }
        await client.ReplyAsync(request, new { received, done }, ct);
    }

    /// <summary>
    /// <c>page.read {hash, offset?}</c> → <c>{hash, offset, bytes, data}</c>: one part of a page a surface or post shows, in
    /// base64; <c>bytes</c> is the whole page's size. Read-only; any authenticated client, as every surface's content is.
    /// </summary>
    private async Task HandlePageRead(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var hash = request.GetStringParam("hash");
        var offset = request.GetParam("offset") is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var o) ? o : 0;
        var page = hash is { Length: 64 } ? PageBytesOf(hash) : null;
        if (page is null || offset < 0 || offset >= page.Length)
        {
            await RefuseAsync(client, request, new("That page is no longer on this host", new { reason = "no-page" }), ct);
            return;
        }
        var length = (int)Math.Min(PageUploads.MaxPartBytes, page.Length - offset);
        await client.ReplyAsync(request, new
        {
            hash, offset, bytes = page.Length, data = Convert.ToBase64String(page, (int)offset, length),
        }, ct);
        if (offset + length == page.Length) lock (_reading) _reading.RemoveAll(r => r.Hash == hash);
    }

    private byte[]? PageBytesOf(string hash)
    {
        // Asked each time, so a page nothing shows any more is not readable from the last read's copy.
        if (!Delivery.Posts.ShowsPage(hash) && !Store.ShowsPage(hash)) return null;
        lock (_reading)
        {
            _readingOver ??= new Timer(BeagleTerm.Utilities.CallbackGuard.ForTimer("pages being read", m => ServerLog.Log(m), () => { lock (_reading) _reading.Clear(); }),
                null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _readingOver.Change(PageUploads.IdleLimit, Timeout.InfiniteTimeSpan);
            if (_reading.FirstOrDefault(r => r.Hash == hash).Utf8 is { } held) return held;
        }
        if ((Store.PageOf(hash) ?? Delivery.Posts.PageOf(hash)) is not { } html) return null;
        var utf8 = Encoding.UTF8.GetBytes(html);
        lock (_reading)
        {
            if (_reading.Count == MaxReading) _reading.RemoveAt(0);
            _reading.Add((hash, utf8));
        }
        return utf8;
    }

    private void BroadcastChanged(SurfaceRecord r)
    {
        if (_subscribers.IsEmpty) return;
        string? whole = null, light = null;
        foreach (var c in _subscribers.Values)
        {
            var line = r.PageBytes > MaxCarriedPageBytes && _pageReaders.ContainsKey(c.Id)
                ? light ??= JsonRpcProtocol.SerializeNotification("surface.changed", new { surface = Wire(r, light: true) })
                : whole ??= JsonRpcProtocol.SerializeNotification("surface.changed", new { surface = Wire(Store.Whole(r)) });
            _ = c.WriteLineAsync(line, CancellationToken.None);
        }
    }

    /// <summary>A frame's data without its page: <c>page {hash, bytes}</c> stands for it when it is large.</summary>
    private static JsonElement LightData(SurfaceRecord r)
    {
        if (r.PageHash is null || r.PageBytes <= MaxCarriedPageBytes) return r.Data;
        var obj = new JsonObject();
        foreach (var p in r.Data.EnumerateObject())
            if (p.Name is not ("html" or "page")) obj[p.Name] = JsonNode.Parse(p.Value.GetRawText());
        obj["page"] = new JsonObject { ["hash"] = r.PageHash, ["bytes"] = r.PageBytes };
        return JsonSerializer.SerializeToElement(obj);
    }

    /// <summary>
    /// The request's <c>data</c> with its page in place: an uploaded one (<c>page</c>), the one it carries, or — an update that
    /// sends only new values — the one already up (left where it is when that is on disk: <see cref="Build"/> names it). A page over the one-request limit is refused, with how to send it.
    /// </summary>
    private (JsonElement? Data, Refusal? Refused) WithPage(ServerClient client, JsonRpcRequest request, string? kind, SurfaceRecord? prior)
    {
        var data = request.GetParam("data");
        if (kind != "frame") return (data, null);
        // A new page alone keeps the values the old one was given.
        var keep = prior is not null && request.GetParam("keepData") is { ValueKind: JsonValueKind.True };
        string? html;
        if (request.GetStringParam("page") is { } upload)
        {
            (html, var refused) = Pages.Finished(client.Id, upload);
            if (refused is not null) return (null, Refused(refused));
        }
        else
        {
            if (data is not { ValueKind: JsonValueKind.Object } sent) return (data, null);
            if (Str(sent, "html") is { } carried)
            {
                var bytes = Utf8(carried);
                if (bytes > SurfaceStore.MaxFrameBytes) return (null, new(
                    $"The page is {PageUploads.Megabytes(bytes)}; one request carries up to {PageUploads.Megabytes(SurfaceStore.MaxFrameBytes)}. "
                    + $"Give the file instead (bctl surface post … --html-file <page.html>, or html_file): it is sent in parts, up to {PageUploads.Megabytes(PageUploads.MaxPageBytes)}, pictures included.",
                    new { reason = "too-large", bytes, limitBytes = SurfaceStore.MaxFrameBytes, maxFrameBytes = SurfaceStore.MaxFrameBytes, maxPageBytes = PageUploads.MaxPageBytes }));
                if (!keep) return (data, null);
                html = carried;
            }
            else html = prior is null ? null : Str(prior.Data, "html");
            if (html is null && prior is not { PageOnShelf: true }) return (data, null);
        }
        var obj = new JsonObject();
        if (keep)
            foreach (var p in prior!.Data.EnumerateObject())
                if (p.Name != "html") obj[p.Name] = JsonNode.Parse(p.Value.GetRawText());
        if (data is { ValueKind: JsonValueKind.Object } d)
            foreach (var p in d.EnumerateObject())
                if (p.Name != "html") obj[p.Name] = JsonNode.Parse(p.Value.GetRawText());
        obj.Remove("page");
        return (html is null ? JsonSerializer.SerializeToElement(obj) : PageJson.WithHtml(obj, html), null);
    }

    /// <summary>What <c>data</c> weighs: a page by its own size, not by how JSON spells it (an escaped quote or bracket is up to six bytes).</summary>
    private static int DataBytes(JsonElement data, int? pageBytes)
    {
        if (pageBytes is not { } page) return Utf8(data.GetRawText());
        var rest = 2;
        foreach (var p in data.EnumerateObject())
            if (p.Name != "html") rest += Utf8(p.Name) + Utf8(p.Value.GetRawText()) + 4;
        return page + rest;
    }

    private static string TooLargeText(SurfaceRecord r)
    {
        var limit = SurfaceStore.LimitOf(r);
        if (r.PageBytes > 0 && r.Bytes - r.PageBytes > limit - PageUploads.MaxPageBytes)
            return $"The data beside the page is {PageUploads.Megabytes(r.Bytes - r.PageBytes)}; a frame holds up to {PageUploads.Megabytes(limit - PageUploads.MaxPageBytes)} besides its page. Send less, or write it into the page.";
        var fix = r.Kind switch
        {
            "frame" => "Save its pictures smaller, or split it into two pages.",
            "table" or "list" => "Send fewer rows, or show the whole of it as a page (--html-file, html_file).",
            _ => "Shorten it, or show it as a page (--html-file, html_file).",
        };
        return $"The surface is {PageUploads.Megabytes(r.Bytes)}; a {(r.Published ? "published widget" : r.Kind)} holds up to {PageUploads.Megabytes(limit)}. {fix}";
    }
}

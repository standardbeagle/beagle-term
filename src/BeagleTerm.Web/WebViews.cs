using System.Security.Cryptography;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Transfers;
using BeagleTerm.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Net.Http.Headers;

namespace BeagleTerm.Web;

/// <summary>What <see cref="WebViews.BeginAsync"/> answers: the file, its type and its link, or why not.</summary>
internal sealed record BegunView(string? Id, string? Link, string? Name, long Size, string? Type, string? Error = null, string? Message = null);

/// <summary>
/// Files a paired device looks at without saving them: a picture of any size, a video, a sound, an HTML page
/// (docs/design/web-client/DESIGN.md, "Files"). The page asks for a file (<see cref="BeginAsync"/>), gets a link and gives it to an
/// element of its own, which reads it in parts as it needs them (<see cref="SendAsync"/>).
/// <para>The link is for the device that asked and the one path that was resolved then; it is never logged, and works until the
/// page closes the file, <see cref="IdleFor"/> after it was last read, or until the device's access ends (<see cref="Cut"/>), which
/// also stops what is being sent.</para>
/// <para>What is in a file is nobody's we trust, and this is the app's own address. So every answer is a sandbox without scripts, in
/// an origin of its own, that can load nothing (<see cref="Policy"/>), and only the app's own page may frame it.</para>
/// <para>One slice is held per connection, and the next is read when the browser took the last (<see cref="WebDownloads"/>).</para>
/// </summary>
internal sealed class WebViews : IDisposable
{
    public const string BeginPath = "/api/files/view/begin";
    public const string FilePath = "/api/files/view/file/";
    public const string ClosePath = "/api/files/view/close";

    internal const string Policy =
        "sandbox; default-src 'none'; img-src data:; media-src data:; font-src data:; style-src 'unsafe-inline'; frame-ancestors 'self'";

    internal const int MaxPerDevice = 8;
    internal const int MaxInAll = 64;
    /// <summary>Of one device. A player may ask for another part before it leaves the last one.</summary>
    internal const int MaxConnections = 6;
    private const int PieceBytes = 64 * 1024;

    internal static readonly TimeSpan IdleFor = TimeSpan.FromHours(4);
    /// <summary>How long a browser may take none of the bytes. A paused player asks again for what it lacks.</summary>
    internal static readonly TimeSpan ReceiverPatience = TimeSpan.FromMinutes(2);

    private sealed class Connection(CancellationTokenSource stop, DateTimeOffset now)
    {
        public readonly CancellationTokenSource Stop = stop;
        public DateTimeOffset Moved = now;
    }

    /// <summary>opening (no link yet) → open → over, when it is no longer in the table.</summary>
    private sealed class View(DeviceSession session, DateTimeOffset now)
    {
        public readonly string Id = "vw_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), DeviceId = session.DeviceId;
        /// <summary>The sign-in that last asked for it.</summary>
        public string SessionId = session.SessionId;
        public readonly CancellationTokenSource Stop = new();
        public readonly List<Connection> Connections = [];
        public DateTimeOffset Used = now;
        public byte[]? LinkHash;
        public Look? File;
    }

    /// <summary>The file as it was at one look, and the ETag that stands for it.</summary>
    private sealed record Look(OpenHostFile File, string ETag)
    {
        public HostFileStream Content => File.Content;
    }

    private readonly WebAuth _auth;
    private readonly Func<DownloadTarget, CancellationToken, Task<OpenHostFile>> _open;
    private readonly object _lock = new();
    private readonly Dictionary<string, View> _views = new(StringComparer.Ordinal);
    private bool _disposed;

    public WebViews(WebAuth auth, Func<DownloadTarget, CancellationToken, Task<OpenHostFile>> open)
    {
        (_auth, _open) = (auth, open);
        auth.Views = this;
    }

    /// <summary>The types an element of the page shows. Anything else is read as text, or saved.</summary>
    internal static bool Shows(string type) =>
        type == "text/html" || type.StartsWith("image/", StringComparison.Ordinal)
        || type.StartsWith("video/", StringComparison.Ordinal) || type.StartsWith("audio/", StringComparison.Ordinal);

    /// <summary>Finds the file on its host and reads its first slice, so a refusal is told in words and not by a broken picture.</summary>
    public async Task<BegunView> BeginAsync(DeviceSession session, DownloadTarget target, CancellationToken ct)
    {
        var v = new View(session, _auth.Time.GetUtcNow());
        Sweep();
        View? oldest = null;
        lock (_lock)
        {
            var mine = _views.Values.Where(x => x.DeviceId == v.DeviceId).ToList();
            // The page closes what it leaves; one that was reloaded did not. The view nobody read for longest makes room.
            if (mine.Count >= MaxPerDevice) oldest = mine.MinBy(x => x.Used);
            else if (_views.Count >= MaxInAll) return Refused("busy", "Too many files are open. Close one and try again.");
            if (_disposed) return Refused("busy", "BeagleTerm is closing.");
            if (oldest is not null) _views.Remove(oldest.Id);
            _views[v.Id] = v;
        }
        if (oldest is not null) Cancel(oldest.Stop);
        try
        {
            // Listed before this look at the table: access taken away from here on finds the view (Cut).
            if (_auth.Store.GetWebDevice(v.DeviceId) is not { IsActive: true } device || !device.Scopes.Contains(DeviceGate.Files))
                Cut(v.DeviceId);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(v.Stop.Token, ct);
            var file = await _open(target, stop.Token).ConfigureAwait(false);
            var type = HostMediaType.Read(file.Content.MimeType);
            if (!Shows(type))
            {
                End([v]);
                return Refused("unsupported", "This kind of file is not shown on this device.");
            }
            var link = WebDownloads.Random(32);
            var version = await HeldAsync(file, stop.Token).ConfigureAwait(false);
            lock (_lock)
            {
                if (!_views.ContainsKey(v.Id)) return Refused("cancelled", "The file was closed.");
                (v.LinkHash, v.File, v.Used) = (WebDownloads.Hash(link), version, _auth.Time.GetUtcNow());
            }
            return new BegunView(v.Id, link, file.Name, file.Content.TotalSize, type);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            End([v]);
            if (ex is FileDownloadException f) return Refused(f.Code, f.Message);
            if (ex is OperationCanceledException) return Refused("cancelled", "The file was closed.");
            LogFailure("not opened", ex);
            return Refused("failed", ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// Sends the file <paramref name="link"/> stands for, or the part of it that was asked for. Otherwise the refusal, with nothing
    /// written: 410 for every link that is not this device's to use now, whether it is unknown, another's, or closed.
    /// </summary>
    public async Task<(int Status, string Error)?> SendAsync(HttpContext context, DeviceSession session, string link)
    {
        if (link.Length != WebDownloads.LinkChars) return Gone;
        Sweep();
        var hash = WebDownloads.Hash(link);
        View? v;
        Look version;
        Connection connection, stillest;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        lock (_lock)
        {
            v = _views.Values.FirstOrDefault(x => x.LinkHash is { } h && CryptographicOperations.FixedTimeEquals(h, hash));
            if (v is null || v.DeviceId != session.DeviceId) return Gone;
            (v.Used, v.SessionId, version) = (_auth.Time.GetUtcNow(), session.SessionId, v.File!);
            connection = new Connection(stop, v.Used);
            v.Connections.Add(connection);
            // A connection the phone lost without a word looks alive for minutes; the one that has stood still longest makes room.
            var mine = _views.Values.Where(x => x.DeviceId == v.DeviceId).SelectMany(x => x.Connections).ToList();
            stillest = mine.Count > MaxConnections ? mine.Where(c => c != connection).MinBy(c => c.Moved)! : connection;
            if (stillest != connection)
                foreach (var x in _views.Values) x.Connections.Remove(stillest);
        }
        if (stillest != connection) Cancel(stillest.Stop);

        var response = context.Response;
        using var ended = v.Stop.Token.UnsafeRegister(static c => Cancel((CancellationTokenSource)c!), stop);
        using var silence = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _auth.Time);
        var answering = false;
        try
        {
            var headers = context.Request.Headers;
            var part = Wanted(headers, version);
            var content = await ReadAsync(version, part, stop.Token).ConfigureAwait(false);
            if (content is null)
            {
                // Another file by now, or one whose host cannot say whether it is: looked at again, as another version.
                var file = await version.File.Reopen(stop.Token).ConfigureAwait(false);
                version = new Look(file, NewTag());
                part = Wanted(headers, version);
                if (part.Whole) content = file.Content;
                else
                {
                    await file.Content.NextAsync(stop.Token).ConfigureAwait(false);
                    content = await ReadAsync(version, part, stop.Token).ConfigureAwait(false) ?? throw FileDownloadException.Changed();
                }
                lock (_lock) v.File = version;
            }
            var size = version.Content.TotalSize;
            if (!part.Satisfiable)
            {
                response.Headers.ContentRange = $"bytes */{size}";
                return (416, "range");
            }
            var slice = part.End > part.From ? await content.NextAsync(stop.Token).ConfigureAwait(false) ?? [] : [];

            var type = HostMediaType.Read(version.Content.MimeType);
            // It may have become something else since it was opened.
            if (!Shows(type)) return (415, "unsupported");
            stop.Token.ThrowIfCancellationRequested();
            answering = true;
            // The browser may be slow or paused; ReceiverPatience is the bound here.
            if (context.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = null;
            response.StatusCode = part.Whole ? 200 : 206;
            // Its text encoding is told from the first bytes, which only an answer from the start has.
            response.ContentType = part.From == 0 ? ServedContent.Ok(slice, type).HeaderContentType : type;
            response.ContentLength = part.End - part.From;
            if (!part.Whole) response.Headers.ContentRange = $"bytes {part.From}-{part.End - 1}/{size}";
            response.Headers.AcceptRanges = version.Content.CanResume ? "bytes" : "none";
            if (version.Content.CanResume) response.Headers.ETag = version.ETag;
            response.Headers.XFrameOptions = "SAMEORIGIN";
            response.Headers.ContentSecurityPolicy = Policy;

            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, silence.Token);
            await response.StartAsync(either.Token).ConfigureAwait(false);
            for (; slice is { Length: > 0 }; slice = await content.NextAsync(either.Token).ConfigureAwait(false))
                for (var at = 0; at < slice.Length; at += PieceBytes)
                {
                    silence.CancelAfter(ReceiverPatience);
                    await response.Body.WriteAsync(slice.AsMemory(at, Math.Min(PieceBytes, slice.Length - at)), either.Token).ConfigureAwait(false);
                    silence.CancelAfter(Timeout.InfiniteTimeSpan);
                    // A write that need not wait does not look at the token.
                    either.Token.ThrowIfCancellationRequested();
                    lock (_lock) v.Used = connection.Moved = _auth.Time.GetUtcNow();
                }
            silence.CancelAfter(ReceiverPatience);
            await response.CompleteAsync().WaitAsync(either.Token).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (ex is not (OperationCanceledException or IOException or FileDownloadException)) LogFailure("failed", ex);
            if (answering)
            {
                // Its length was promised: the browser must not take a part for the whole.
                context.Abort();
                return null;
            }
            return v.Stop.IsCancellationRequested ? Gone : (503, "unavailable");
        }
        finally
        {
            lock (_lock) v.Connections.Remove(connection);
        }
    }

    /// <summary>What a request is answered with: bytes <see cref="From"/> up to <see cref="End"/>, as the whole file or as a part.</summary>
    private readonly record struct Part(long From, long End, bool Whole, bool Satisfiable = true);

    /// <summary>
    /// One range (<c>a-b</c>, <c>a-</c>, <c>-n</c>), unless it goes with another version (<c>If-Range</c>). Several at once, and what
    /// is no range, are answered with the whole file, as HTTP allows.
    /// </summary>
    private static Part Wanted(IHeaderDictionary headers, Look version)
    {
        var size = version.Content.TotalSize;
        var whole = new Part(0, size, Whole: true);
        if (!version.Content.CanResume || headers.Range.Count != 1 || (headers.IfRange.Count > 0 && headers.IfRange != version.ETag)
            || !RangeHeaderValue.TryParse(headers.Range.ToString(), out var range)
            || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1) return whole;
        var one = range.Ranges.First();
        var from = one.From ?? Math.Max(0, size - one.To!.Value);
        var end = one.From is null ? size : Math.Min(one.To ?? long.MaxValue - 1, size - 1) + 1;
        return from < end ? new Part(from, end, Whole: false) : new Part(0, 0, Whole: false, Satisfiable: false);
    }

    /// <summary>A reader of the part, of exactly this version; null when the file is another by now, or its host cannot tell.</summary>
    private static async Task<HostFileStream?> ReadAsync(Look version, Part part, CancellationToken ct)
    {
        if (!version.Content.CanResume) return null;
        if (part.From >= part.End) return part.Satisfiable ? null : version.Content;
        try { return await version.Content.ResumeAsync(part.From, part.End, ct).ConfigureAwait(false); }
        catch (FileDownloadException ex) when (ex.Reason == FileDownloadFailure.Changed) { return null; }
    }

    /// <summary>The version, without the first slice its opening read: a view may stay open for hours.</summary>
    private static async Task<Look> HeldAsync(OpenHostFile file, CancellationToken ct)
    {
        await file.Content.NextAsync(ct).ConfigureAwait(false);
        return new Look(file, NewTag());
    }

    private static string NewTag() => $"\"{WebDownloads.Random(16)}\"";

    internal int ConnectionsOf(string deviceId)
    {
        lock (_lock) return _views.Values.Where(v => v.DeviceId == deviceId).Sum(v => v.Connections.Count);
    }

    /// <summary>The page left the file.</summary>
    public void Close(string deviceId, string? id)
    {
        if (id is not null) End(v => v.Id == id && v.DeviceId == deviceId);
    }

    /// <summary>Ends every view of a device that may no longer have files.</summary>
    public void Cut(string deviceId) => End(v => v.DeviceId == deviceId);

    /// <summary>Ends every view of the device a sign-in was on, for one that ran out before its owner signed out.</summary>
    public void CutSession(string sessionId)
    {
        string? device;
        lock (_lock) device = _views.Values.FirstOrDefault(v => v.SessionId == sessionId)?.DeviceId;
        if (device is not null) Cut(device);
    }

    public IReadOnlyList<string> Devices()
    {
        lock (_lock) return _views.Values.Select(v => v.DeviceId).Distinct().ToList();
    }

    /// <summary>Views nobody read for long: a page that was closed does not say so.</summary>
    public void Sweep()
    {
        var now = _auth.Time.GetUtcNow();
        End(v => v.LinkHash is not null && v.Connections.Count == 0 && now - v.Used >= IdleFor);
    }

    public void Dispose()
    {
        lock (_lock) _disposed = true;
        End(_ => true);
    }

    private void End(Func<View, bool> which)
    {
        List<View> views;
        lock (_lock) views = _views.Values.Where(which).ToList();
        End(views);
    }

    private void End(List<View> views)
    {
        lock (_lock)
            foreach (var v in views) _views.Remove(v.Id);
        // Outside the lock: what waits on it runs here.
        foreach (var v in views) Cancel(v.Stop);
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { } // It ended by itself meanwhile.
        catch (AggregateException ex) { LogFailure("did not end cleanly", ex); }
    }

    /// <summary>Without the exception's words, which may name the file.</summary>
    private static void LogFailure(string what, Exception ex) =>
        DiagnosticLog.Log($"[WebViews] A file shown on a device {what}: {ex.GetType().FullName}\n{ex.StackTrace}");

    private static BegunView Refused(string error, string message) => new(null, null, null, 0, null, error, message);

    private static readonly (int Status, string Error) Gone = (410, "gone");
}

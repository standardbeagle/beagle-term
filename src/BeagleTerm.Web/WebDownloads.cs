using System.Security.Cryptography;
using System.Text;
using BeagleTerm.App;
using BeagleTerm.App.Handlers;
using BeagleTerm.App.Transfers;
using BeagleTerm.Web.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace BeagleTerm.Web;

/// <summary>What <see cref="WebDownloads.BeginAsync"/> answers: the file and its link, or why not.</summary>
internal sealed record BegunDownload(string? Id, string? Link, string? Name, long Size, string? Error = null, string? Message = null);

/// <summary>Where a download is: <c>ready</c>, <c>sending</c>, <c>sent</c>, <c>failed</c>, <c>cancelled</c> or <c>expired</c>.</summary>
/// <param name="AsOf">Of one that was sent: when the file was as long as that, if it has grown since.</param>
internal sealed record DownloadStatus(string State, long Sent, long Size, string? Error, string? Message, DateTimeOffset? AsOf);

/// <summary>
/// Files a paired device saves, of any size (docs/design/web-client/DESIGN.md, "Files"). A page cannot write a file as it
/// arrives, so the bytes go to the browser's own download manager, which puts them on the device's disk: the page asks for a
/// file (<see cref="BeginAsync"/>), gets a link, and opens it (<see cref="SendAsync"/>).
/// <para>The link is for the device that asked and the one path that was resolved then. It has to be opened within
/// <see cref="LinkLifetime"/>, by the session that asked; after that the browser may ask again for <see cref="ResumeFor"/>, so a
/// download that lost its connection goes on where it was. It is never logged. What ends the device's access (<see cref="Cut"/>:
/// removed, Files turned off, signed out), Cancel, and this server's end stop its downloads at once, also the ones being sent, and
/// the link with them. After <see cref="ResumeFor"/> only what is being sent goes on.</para>
/// <para>A part is sent only to a browser that names the version it has (a strong ETag, made up here), and only when the host
/// says the file is still exactly the one it began with. Any other request gets the whole file as it is now.</para>
/// <para>One slice is held per connection. The next is read from the host when the browser took the last, so a slow phone slows
/// the reading and fills nothing. The length is sent first and any failure breaks the connection, so a browser never takes a
/// part for the whole.</para>
/// </summary>
internal sealed class WebDownloads : IDisposable
{
    public const string BeginPath = "/api/files/download/begin";
    public const string FilePath = "/api/files/download/file/";
    public const string StatusPath = "/api/files/download/status";
    public const string CancelPath = "/api/files/download/cancel";

    public const int MaxPathChars = 4096;
    public const int MaxIdChars = 256;
    internal const int MaxPerDevice = 4;
    internal const int MaxInAll = 16;
    /// <summary>Chrome on Android may fetch one file over several connections at once.</summary>
    internal const int MaxConnections = 4;
    /// <summary>Downloads that are not being sent, and can be asked for again.</summary>
    internal const int MaxIdlePerDevice = 8;
    internal const int MaxIdleInAll = 64;
    private const int MaxEndedPerDevice = 32;
    private const int PieceBytes = 64 * 1024;

    internal static readonly TimeSpan LinkLifetime = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan ResumeFor = TimeSpan.FromHours(24);
    /// <summary>How long a browser may take none of the bytes (it paused, or the phone is out of reach).</summary>
    internal static readonly TimeSpan ReceiverPatience = TimeSpan.FromMinutes(5);
    /// <summary>How lately a connection must have taken something to be kept from a second look that would replace it.</summary>
    internal static readonly TimeSpan Lively = TimeSpan.FromSeconds(30);
    /// <summary>How long the page can still ask how a download ended.</summary>
    internal static readonly TimeSpan EndedKept = TimeSpan.FromMinutes(10);

    /// <summary>One answer being sent: the bytes up to <see cref="End"/>, of which those before <see cref="At"/> are handed over.</summary>
    private sealed class Connection(CancellationTokenSource stop, DateTimeOffset now)
    {
        public readonly CancellationTokenSource Stop = stop;
        public DateTimeOffset Moved = now;
        public long At, End;
        /// <summary>It handed over its last byte, and only its end, or another connection, tells whether that arrived.</summary>
        public bool LastInDoubt;
        /// <summary>The whole file, asked for beside others: maybe anybody's second look, so what it takes counts only as a whole.</summary>
        public bool Aside;
        /// <summary>What it took aside, less what was asked for again since.</summary>
        public readonly List<(long From, long To)> Kept = [];
    }

    /// <summary>
    /// opening → ready → sending ⇄ interrupted, or sent; and over (failed, cancelled, expired), when the link is dead. A sent one can
    /// be sending again: its last bytes may have been lost on the way.
    /// </summary>
    private sealed class Download(string id, DeviceSession session, DateTimeOffset since)
    {
        public readonly string Id = id, DeviceId = session.DeviceId, SessionId = session.SessionId;
        /// <summary>The sign-in that last asked for its bytes.</summary>
        public string LastSessionId = session.SessionId;
        public readonly CancellationTokenSource Stop = new();
        public readonly List<Connection> Connections = [];
        /// <summary>What was handed over, in order and apart from each other.</summary>
        public readonly List<(long From, long To)> Handed = [];
        public DateTimeOffset Since = since, Started = since;
        public string State = "opening";
        public byte[]? LinkHash;
        public OpenHostFile? File;
        public string ETag = "";
        public long Size;
        public string? Error, Message;
        public DateTimeOffset? AsOf;
        public bool Running => State is "opening" or "ready" or "sending";
        public bool Idle => State is "interrupted" or "sent" && LinkHash is not null;
        public bool Over => !Running && !Idle;
        public long Sent => Handed.Sum(r => r.To - r.From);
        /// <summary>How far it is, for the page: a second look may turn out to be the one that brings the file.</summary>
        public long Progress => Connections.Where(c => c.Aside).Select(c => c.At).Append(Sent).Max();

        public void Hand(long from, long to) => Add(Handed, from, to);

        private static void Add(List<(long From, long To)> ranges, long from, long to)
        {
            var i = ranges.FindIndex(r => r.To >= from);
            if (i < 0) i = ranges.Count;
            while (i < ranges.Count && ranges[i].From <= to)
            {
                (from, to) = (Math.Min(from, ranges[i].From), Math.Max(to, ranges[i].To));
                ranges.RemoveAt(i);
            }
            ranges.Insert(i, (from, to));
        }

        /// <summary>When another connection last took something; null when none is being sent. One still asking its host is not.</summary>
        public DateTimeOffset? SentBeside(Connection connection) =>
            Connections.Where(c => c != connection && c.End > 0).Max(c => (DateTimeOffset?)c.Moved);

        /// <summary>These bytes are not with the browser, or may not be.</summary>
        public void Lack(long from, long to)
        {
            Settle(from, to);
            Remove(Handed, from, to);
            foreach (var c in Connections) Remove(c.Kept, from, to);
        }

        private static void Remove(List<(long From, long To)> ranges, long from, long to)
        {
            for (var i = ranges.Count - 1; i >= 0; i--)
            {
                var (f, t) = ranges[i];
                if (t <= from || f >= to) continue;
                ranges.RemoveAt(i);
                if (t > to) ranges.Insert(i, (to, t));
                if (f < from) ranges.Insert(i, (f, from));
            }
        }

        /// <summary>
        /// A connection that is over; broken off after its last byte, that byte may never have arrived, unless another brought it.
        /// One that ends well settles that byte for the others.
        /// </summary>
        public bool Remove(Connection connection, bool whole)
        {
            if (!Connections.Remove(connection)) return false;
            var end = connection.End;
            if (whole && connection.Aside)
                foreach (var (from, to) in connection.Kept)
                {
                    Settle(from, to);
                    Hand(from, to);
                }
            else if (whole && connection.LastInDoubt) Settle(end - 1, end);
            else if (connection.LastInDoubt && !Connections.Any(c => c.LastInDoubt && c.End == end))
            {
                Remove(Handed, end - 1, end);
                Give(end - 1, end);
            }
            return true;
        }

        /// <summary>Whether these bytes arrived no longer depends on how the connections that ended with one of them end.</summary>
        private void Settle(long from, long to)
        {
            foreach (var c in Connections)
                if (from < c.End && c.End <= to) c.LastInDoubt = false;
        }

        /// <summary>
        /// Pieces given to a connection that has not said it took them, or broke first: only the browser knows. The latest ones; a
        /// forgotten one counts as not handed over.
        /// </summary>
        private readonly List<(long From, long To)> _unsure = [];

        public void Give(Connection connection, long to)
        {
            // All that a second look has so far is one piece.
            if (connection.Aside) _unsure.Remove((0, connection.At));
            Give(connection.Aside ? 0 : connection.At, to);
        }

        private void Give(long from, long to)
        {
            if (_unsure.Count == 2 * MaxConnections) _unsure.RemoveAt(0);
            _unsure.Add((from, to));
        }

        public void Took(Connection connection, long to)
        {
            var from = connection.At;
            connection.At = to;
            if (connection.Aside)
            {
                Add(connection.Kept, from, to);
                return;
            }
            _unsure.Remove((from, to));
            var last = to == connection.End;
            // One that goes on has what it was handed. One that ends here may not, unless this byte is with the browser for sure.
            Settle(from, last ? to - 1 : to);
            connection.LastInDoubt = last
                && (!Handed.Any(r => r.From < to && to <= r.To) || Connections.Any(c => c.LastInDoubt && c.End == to));
            Hand(from, to);
        }

        /// <summary>The browser goes on from here with the copy it has: what a lost connection gave it up to here did arrive.</summary>
        public void GoesOnFrom(long at)
        {
            foreach (var (from, to) in _unsure)
                if (from < at && at <= to) Hand(from, at);
            _unsure.Clear();
            Settle(at - 1, at);
        }

        public void Forget()
        {
            Handed.Clear();
            _unsure.Clear();
        }
    }

    private readonly WebAuth _auth;
    private readonly Func<DownloadTarget, CancellationToken, Task<OpenHostFile>> _open;
    private readonly object _lock = new();
    private readonly Dictionary<string, Download> _downloads = new(StringComparer.Ordinal);
    private bool _disposed;

    public WebDownloads(WebAuth auth, Func<DownloadTarget, CancellationToken, Task<OpenHostFile>> open)
    {
        (_auth, _open) = (auth, open);
        auth.Downloads = this;
    }

    /// <summary>Finds the file on its host and reads its first slice, so a refusal is told on the page and not in a download list.</summary>
    public async Task<BegunDownload> BeginAsync(DeviceSession session, DownloadTarget target, CancellationToken ct)
    {
        var d = new Download("dl_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), session, _auth.Time.GetUtcNow());
        Sweep();
        lock (_lock)
        {
            var active = _downloads.Values.Where(x => x.Running).ToList();
            if (_disposed || active.Count >= MaxInAll || active.Count(x => x.DeviceId == d.DeviceId) >= MaxPerDevice)
                return Refused("busy", "Too many downloads are running. Try again when one is done.");
            foreach (var old in _downloads.Values.Where(x => x.Over && x.DeviceId == d.DeviceId).OrderByDescending(x => x.Since).Skip(MaxEndedPerDevice - 1).ToList())
                _downloads.Remove(old.Id);
            _downloads[d.Id] = d;
        }
        try
        {
            // Listed before this look at the table: access taken away from here on finds the download (Cut).
            if (_auth.Store.GetWebDevice(d.DeviceId) is not { IsActive: true } device || !device.Scopes.Contains(DeviceGate.Files))
                Cut(d.DeviceId);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(d.Stop.Token, ct);
            var file = await _open(target, stop.Token).ConfigureAwait(false);
            var link = Random(32);
            lock (_lock)
            {
                if (d.State != "opening") return Refused("cancelled", "The download was cancelled.");
                (d.State, d.LinkHash, d.Since) = ("ready", Hash(link), _auth.Time.GetUtcNow());
                Take(d, file);
            }
            return new BegunDownload(d.Id, link, file.Name, file.Content.TotalSize);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var (code, message) = Describe(ex);
            if (ex is not (FileDownloadException or OperationCanceledException)) LogFailure("not opened", ex);
            End(d, "failed", code, message);
            return Refused(code, message);
        }
    }

    /// <summary>
    /// Sends the file <paramref name="link"/> stands for, or the part of it the browser still needs. Otherwise the refusal, with
    /// nothing written: 410 for every link that is not this device's to use now, whether it is unknown, another's, late or over.
    /// </summary>
    public async Task<(int Status, string Error)?> SendAsync(HttpContext context, DeviceSession session, string link)
    {
        if (link.Length != LinkChars) return Gone;
        Sweep();
        var hash = Hash(link);
        Download? d;
        OpenHostFile file;
        string etag;
        bool first;
        Connection connection;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        lock (_lock)
        {
            var now = _auth.Time.GetUtcNow();
            d = _downloads.Values.FirstOrDefault(x => x.LinkHash is { } h && CryptographicOperations.FixedTimeEquals(h, hash));
            if (d is null || d.DeviceId != session.DeviceId) return Gone;
            first = d.State == "ready";
            if (first ? d.SessionId != session.SessionId || now - d.Since >= LinkLifetime : now - d.Started >= ResumeFor) return Gone;
            // Of another version: refused before it takes the place of a connection that is sending.
            if (!first && Named(context.Request.Headers) && context.Request.Headers.IfMatch != d.ETag) return (412, "changed");
            if (d.Idle)
            {
                var active = _downloads.Values.Where(x => x.Running).ToList();
                if (active.Count >= MaxInAll || active.Count(x => x.DeviceId == d.DeviceId) >= MaxPerDevice) return (503, "busy");
            }
            // One more than allowed may ask its question; which one makes room is seen when it is answered.
            if (d.Connections.Count > MaxConnections) return (503, "busy");
            if (first) d.Started = now;
            (d.State, d.Error, d.Message, d.AsOf, d.LastSessionId) = ("sending", null, null, null, session.SessionId);
            connection = new Connection(stop, now);
            d.Connections.Add(connection);
            (file, etag) = (d.File!, d.ETag);
        }

        var response = context.Response;
        using var ended = d.Stop.Token.UnsafeRegister(static c => Cancel((CancellationTokenSource)c!), stop);
        using var silence = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _auth.Time);
        var written = false;
        try
        {
            var wanted = first ? null : Wanted(context.Request.Headers, etag, file.Content.TotalSize);
            if (wanted is { Mismatch: true }) return (412, "changed");
            HostFileStream? content = first ? file.Content : null;
            var size = file.Content.TotalSize;
            var isPart = wanted is not null;
            var (from, end) = wanted is { } part ? (part.From, part.End) : (0, size);
            if (!first)
            {
                lock (_lock)
                {
                    if (d.State != "sending") return Gone;
                    if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                    // A part the browser asks for it does not have, whatever was handed over before, and whether or not it gets it now.
                    if (isPart)
                    {
                        // One of several connections (If-Match) starts anywhere, and says nothing about what comes before it.
                        if (!Named(context.Request.Headers)) d.GoesOnFrom(from);
                        d.Lack(from, end);
                    }
                }
                // The whole file is read as the same version while it is one, so that asking for it ends no other connection.
                if (file.Content.CanResume && from < end)
                    try { content = await file.Content.ResumeAsync(from, end, stop.Token).ConfigureAwait(false); }
                    catch (FileDownloadException ex) when (ex.Reason == FileDownloadFailure.Changed)
                    {
                        if (Named(context.Request.Headers)) Leave(d, connection, whole: false, ex.Code, ex.Message);
                    }
            }
            // One of several connections to one version, which the others go on sending.
            if (content is null && Named(context.Request.Headers)) return (412, "changed");
            // A plain look beside a running connection, at a file that grew or whose host cannot tell: it may be anybody's second look,
            // and what is being sent can still end well. A browser that wants the rest of its copy names a range, and one that cannot
            // gets the file once its lost connection has stood still for a while.
            if (content is null && context.Request.Headers.Range.Count == 0)
                lock (_lock)
                    if (d.SentBeside(connection) is { } moved && _auth.Time.GetUtcNow() - moved < Lively) return (503, "unavailable");
            if (content is null)
            {
                // The whole file, as it is now: another version, so what is being sent of the last one ends.
                file = await file.Reopen(stop.Token).ConfigureAwait(false);
                content = file.Content;
                size = content.TotalSize;
                (isPart, from, end) = (false, 0, size);
                List<Connection> dropped;
                lock (_lock)
                {
                    if (d.State != "sending") return Gone;
                    if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                    dropped = d.Connections.Where(c => c != connection).ToList();
                    d.Connections.RemoveAll(dropped.Contains);
                    Take(d, file);
                    etag = d.ETag;
                }
                Drop(dropped);
            }
            Connection? stillest = null;
            lock (_lock)
            {
                if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                (connection.At, connection.End, connection.Moved) = (from, end, _auth.Time.GetUtcNow());
                connection.Aside = !isPart && d.Connections.Count > 1;
                // The whole file again counts only once the host gives it: until then it may be anybody's second look, which, like one
                // beside a running connection, says nothing about what was sent.
                if (!isPart && d.SentBeside(connection) is null) d.Lack(from, end);
                // A connection the phone lost without a word looks alive for minutes; the one that has stood still longest makes room.
                if (d.Connections.Count > MaxConnections)
                {
                    stillest = d.Connections.Where(c => c != connection).MinBy(c => c.Moved)!;
                    d.Remove(stillest, whole: false);
                }
            }
            if (stillest is not null) Cancel(stillest.Stop);

            // The browser may be slow or paused; ReceiverPatience is the bound here.
            if (context.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = null;
            var name = new ContentDispositionHeaderValue("attachment");
            name.SetHttpFileName(FileTransferHandler.SafeFileName(file.Name) ?? "download");
            response.StatusCode = isPart ? 206 : 200;
            response.ContentType = "application/octet-stream";
            response.ContentLength = end - from;
            response.Headers.ContentDisposition = name.ToString();
            if (isPart) response.Headers.ContentRange = $"bytes {from}-{end - 1}/{size}";
            // The page opens the link in a frame of its own, so that a refusal never replaces the app.
            response.Headers.XFrameOptions = "SAMEORIGIN";
            response.Headers.AcceptRanges = file.Content.CanResume ? "bytes" : "none";
            if (file.Content.CanResume) response.Headers.ETag = etag;

            using var either = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, silence.Token);
            await response.StartAsync(either.Token).ConfigureAwait(false);
            while (await content.NextAsync(either.Token).ConfigureAwait(false) is { } slice)
                for (var at = 0; at < slice.Length; at += PieceBytes)
                {
                    var piece = slice.AsMemory(at, Math.Min(PieceBytes, slice.Length - at));
                    lock (_lock)
                        if (d.Connections.Contains(connection)) d.Give(connection, connection.At + piece.Length);
                    silence.CancelAfter(ReceiverPatience);
                    await response.Body.WriteAsync(piece, either.Token).ConfigureAwait(false);
                    silence.CancelAfter(Timeout.InfiniteTimeSpan);
                    // A write that need not wait does not look at the token.
                    either.Token.ThrowIfCancellationRequested();
                    lock (_lock)
                    {
                        // Dropped for another connection, or for another version.
                        if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                        d.Took(connection, connection.At + piece.Length);
                        connection.Moved = _auth.Time.GetUtcNow();
                    }
                }
            // Every byte went to a connection that was up. The browser may leave with the last one, before the answer is done.
            written = true;
            silence.CancelAfter(ReceiverPatience);
            await response.CompleteAsync().WaitAsync(either.Token).ConfigureAwait(false);
            Leave(d, connection, whole: true);
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // First: whoever learns the state must not still be receiving.
            var started = response.HasStarted;
            if (started) context.Abort();
            if (started && ex is FileDownloadException { Reason: FileDownloadFailure.Changed } changed) EndVersion(d, file, changed);
            else if (ex is FileDownloadException f) Leave(d, connection, whole: false, f.Code, f.Message);
            // One that takes nothing for too long loses here what it had yet to take.
            else if (ex is OperationCanceledException or IOException) Leave(d, connection, whole: written && !silence.IsCancellationRequested);
            else
            {
                LogFailure("failed", ex);
                End(d, "failed", "failed", ErrorSanitizer.ForClient(ex));
                Cancel(d.Stop);
            }
            if (started) return null;
            // The refusal is not the file.
            response.ContentLength = null;
            foreach (var name in (string[])["Content-Disposition", "Content-Range", "Accept-Ranges", "ETag"]) response.Headers.Remove(name);
            response.Headers.XFrameOptions = "DENY";
            return d.Stop.IsCancellationRequested ? Gone : (503, "unavailable");
        }
        finally { Leave(d, connection, whole: false); }
    }

    /// <summary>The file changed while it was sent: that ends the download, unless the browser has since been given the new one.</summary>
    private void EndVersion(Download d, OpenHostFile file, FileDownloadException changed)
    {
        lock (_lock)
        {
            if (d.File != file) return;
            EndLocked(d, "failed", changed.Code, changed.Message);
        }
        Cancel(d.Stop);
    }

    /// <summary>
    /// The part a request asks for: one range, of the version it names (<c>If-Range</c>; or <c>If-Match</c>, which the extra
    /// connections of a browser send). Null for the whole file: HTTP says to ignore a range that names no version, or another.
    /// </summary>
    private static (long From, long End, bool Mismatch)? Wanted(IHeaderDictionary headers, string etag, long size)
    {
        var (ifRange, ifMatch) = (headers.IfRange, headers.IfMatch);
        if (Named(headers) && ifMatch != etag) return (0, 0, true);
        if (ifRange.Count > 0 ? ifRange != etag : !Named(headers)) return null;
        if (headers.Range.Count != 1 || !RangeHeaderValue.TryParse(headers.Range.ToString(), out var range)
            || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1) return null;
        var one = range.Ranges.First();
        if (one.From is not { } from || from >= size) return null;
        return (from, Math.Min(one.To ?? long.MaxValue - 1, size - 1) + 1, false);
    }

    /// <summary>Whether the request is for one version only (<c>If-Match</c>); <c>*</c> is any.</summary>
    private static bool Named(IHeaderDictionary headers) => headers.IfMatch.Count > 0 && headers.IfMatch != "*";

    /// <summary>The connection is done. The last one decides: the file is with the browser, or can be asked for again.</summary>
    private void Leave(Download d, Connection connection, bool whole, string? error = null, string? message = null)
    {
        lock (_lock)
        {
            if (!d.Remove(connection, whole) || d.State != "sending") return;
            if (d.Connections.Count > 0) return;
            d.Since = _auth.Time.GetUtcNow();
            if (d.Sent == d.Size && (whole || d.Size > 0)) (d.State, d.AsOf) = ("sent", d.File!.Content.AsOf);
            else
                (d.State, d.Error, d.Message) = ("interrupted", error ?? "disconnected",
                    message ?? "The browser stopped the download, or the connection to this device was lost.");
            TrimLocked(d.DeviceId);
        }
    }

    /// <summary>
    /// Over the bounds, forgets the oldest of what is not being sent, and first those that were sent, which have the least to lose:
    /// they stay "sent" for the page and only their link goes.
    /// </summary>
    private void TrimLocked(string deviceId)
    {
        var idle = _downloads.Values.Where(x => x.Idle).OrderBy(x => x.State == "interrupted").ThenBy(x => x.Since).ToList();
        var mine = idle.Where(x => x.DeviceId == deviceId).ToList();
        foreach (var d in mine.Take(mine.Count - MaxIdlePerDevice).Union(idle.Take(idle.Count - MaxIdleInAll)).ToList())
            if (d.State == "sent") (d.LinkHash, d.File) = (null, null);
            else EndLocked(d, "expired", "expired", "The download can no longer be continued.");
    }

    private void Take(Download d, OpenHostFile file)
    {
        (d.File, d.Size, d.ETag) = (file, file.Content.TotalSize, $"\"{Random(16)}\"");
        d.Forget();
    }

    private static void Drop(List<Connection> connections)
    {
        // Outside the lock: what waits on it runs here.
        foreach (var c in connections) Cancel(c.Stop);
    }

    private static void Cancel(CancellationTokenSource source)
    {
        try { source.Cancel(); }
        catch (ObjectDisposedException) { } // It ended by itself meanwhile.
        catch (AggregateException ex) { LogFailure("did not end cleanly", ex); }
    }

    /// <summary>Without the exception's words, which may name the file.</summary>
    private static void LogFailure(string what, Exception ex) =>
        DiagnosticLog.Log($"[WebDownloads] A download {what}: {ex.GetType().FullName}\n{ex.StackTrace}");

    /// <summary>Where the device's download is; null when it has none by that id.</summary>
    public DownloadStatus? StatusOf(string deviceId, string? id)
    {
        Sweep();
        lock (_lock)
            return Of(deviceId, id) is { } d ? new DownloadStatus(d.State, d.Progress, d.Size, d.Error, d.Message, d.AsOf) : null;
    }

    internal int ConnectionsOf(string id)
    {
        lock (_lock) return _downloads[id].Connections.Count;
    }

    public void Cancel(string deviceId, string? id)
    {
        Download? d;
        lock (_lock) d = Of(deviceId, id);
        if (d is not null) Stop([d]);
    }

    /// <summary>Ends every download of a device that may no longer have files.</summary>
    public void Cut(string deviceId)
    {
        List<Download> mine;
        lock (_lock) mine = _downloads.Values.Where(d => d.DeviceId == deviceId && !d.Over).ToList();
        Stop(mine);
    }

    /// <summary>
    /// Ends every download of the device a sign-in was on, for one that ran out before its owner signed out: the downloads it
    /// started go on after that.
    /// </summary>
    public void CutSession(string sessionId)
    {
        string? device;
        lock (_lock) device = _downloads.Values.FirstOrDefault(d => !d.Over && (d.SessionId == sessionId || d.LastSessionId == sessionId))?.DeviceId;
        if (device is not null) Cut(device);
    }

    /// <summary>The devices with a download that is being sent or can be asked for again.</summary>
    public IReadOnlyList<string> Devices()
    {
        lock (_lock) return _downloads.Values.Where(d => !d.Over).Select(d => d.DeviceId).Distinct().ToList();
    }

    /// <summary>Links nobody opened or that are too old, and downloads that ended a while ago.</summary>
    public void Sweep()
    {
        var now = _auth.Time.GetUtcNow();
        lock (_lock)
            foreach (var d in _downloads.Values.ToList())
                if (d.State == "ready" && now - d.Since >= LinkLifetime)
                    EndLocked(d, "expired", "expired", "The browser did not start the download.");
                else if (d.Idle && now - d.Started >= ResumeFor)
                    EndLocked(d, "expired", "expired", "The download can no longer be continued.");
                else if (d.Over && now - d.Since >= EndedKept) _downloads.Remove(d.Id);
    }

    public void Dispose()
    {
        List<Download> active;
        lock (_lock)
        {
            _disposed = true;
            active = _downloads.Values.Where(d => !d.Over).ToList();
        }
        Stop(active);
    }

    private Download? Of(string deviceId, string? id) =>
        id is not null && _downloads.TryGetValue(id, out var d) && d.DeviceId == deviceId ? d : null;

    private void Stop(List<Download> downloads)
    {
        foreach (var d in downloads) End(d, "cancelled");
        // Outside the lock: what waits on it runs here.
        foreach (var d in downloads) Cancel(d.Stop);
    }

    private void End(Download d, string state, string? error = null, string? message = null)
    {
        lock (_lock) EndLocked(d, state, error, message);
    }

    /// <summary>The first end is the one that counts; the slice and the link go with it.</summary>
    private void EndLocked(Download d, string state, string? error = null, string? message = null)
    {
        if (d.Over) return;
        (d.State, d.Error, d.Message, d.LinkHash, d.File, d.Since) = (state, error, message, null, null, _auth.Time.GetUtcNow());
    }

    private static (string Code, string Message) Describe(Exception ex) => ex switch
    {
        FileDownloadException f => (f.Code, f.Message),
        OperationCanceledException => ("cancelled", "The download was cancelled."),
        _ => ("failed", ErrorSanitizer.ForClient(ex)),
    };

    private static BegunDownload Refused(string error, string message) => new(null, null, null, 0, error, message);

    private static readonly (int Status, string Error) Gone = (410, "gone");
    /// <summary>32 bytes, base64url.</summary>
    private const int LinkChars = 43;

    private static byte[] Hash(string link) => SHA256.HashData(Encoding.UTF8.GetBytes(link));

    private static string Random(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

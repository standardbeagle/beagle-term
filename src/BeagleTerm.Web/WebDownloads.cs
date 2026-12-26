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
/// <para>A part is sent only to a browser that names the copy it has (a strong ETag, made up here for each answer with the whole
/// file), and only when the host says the file is still exactly the one it began with. Any other request gets the whole file as it
/// is now, which is another copy: what was handed over is counted per copy, so that two never add up to a whole one.</para>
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
    /// <summary>Copies of one download that can be gone on with. One that was forgotten is asked for as a whole again.</summary>
    internal const int MaxCopies = 2 * MaxConnections;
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
        public long From, At, End;
        /// <summary>What it takes from here on reaches nobody: the browser went on from here over another connection.</summary>
        public long Until;
        /// <summary>It handed over its last byte, and only its end, or another connection, tells whether that arrived.</summary>
        public bool LastInDoubt;
        /// <summary>The copy its bytes are for; null while it has asked for the whole file and is not answered.</summary>
        public Copy? Copy;
    }

    /// <summary>
    /// One browser's copy of the file, and what of it was handed over: it begins with an answer of the whole file, and a part is of
    /// the copy whose ETag its request names. <paramref name="connections"/> are all of the download's.
    /// </summary>
    private sealed class Copy(string etag, List<Connection> connections)
    {
        public readonly string ETag = etag;
        /// <summary>What was handed over, in order and apart from each other.</summary>
        private readonly List<(long From, long To)> _handed = [];
        /// <summary>
        /// Pieces given to a connection that has not said it took them, or broke first: only the browser knows. The latest ones; a
        /// forgotten one counts as not handed over.
        /// </summary>
        private readonly List<(long From, long To)> _unsure = [];

        /// <summary>The file was asked for as a whole again since, so this copy counts no more, unless the browser goes on with it.</summary>
        public bool Doubted;
        public long Sent => _handed.Sum(r => r.To - r.From);
        public IEnumerable<Connection> Connections => connections.Where(c => c.Copy == this);

        private void Hand(long from, long to)
        {
            var i = _handed.FindIndex(r => r.To >= from);
            if (i < 0) i = _handed.Count;
            while (i < _handed.Count && _handed[i].From <= to)
            {
                (from, to) = (Math.Min(from, _handed[i].From), Math.Max(to, _handed[i].To));
                _handed.RemoveAt(i);
            }
            _handed.Insert(i, (from, to));
        }

        /// <summary>These bytes are not with the browser, or may not be.</summary>
        public void Lack(long from, long to)
        {
            Settle(from, to);
            Remove(from, to);
        }

        private void Remove(long from, long to)
        {
            for (var i = _handed.Count - 1; i >= 0; i--)
            {
                var (f, t) = _handed[i];
                if (t <= from || f >= to) continue;
                _handed.RemoveAt(i);
                if (t > to) _handed.Insert(i, (to, t));
                if (f < from) _handed.Insert(i, (f, from));
            }
        }

        /// <summary>
        /// A connection that is over; broken off after its last byte, that byte may never have arrived, unless another brought it.
        /// One that ends well settles that byte for the others.
        /// </summary>
        public void Left(Connection connection, bool whole)
        {
            if (!connection.LastInDoubt) return;
            var end = connection.End;
            if (whole) Settle(end - 1, end);
            else if (!Connections.Any(c => c.LastInDoubt && c.End == end))
            {
                Remove(end - 1, end);
                Give(end - 1, end);
            }
        }

        /// <summary>Whether these bytes arrived no longer depends on how the connections that ended with one of them end.</summary>
        private void Settle(long from, long to)
        {
            foreach (var c in Connections)
                if (from < c.End && c.End <= to) c.LastInDoubt = false;
        }

        /// <summary>The next piece is given to a connection.</summary>
        public void Give(Connection connection, long to)
        {
            to = Math.Min(to, connection.Until);
            if (to > connection.At) Give(connection.At, to);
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
            var last = to == connection.End && to <= connection.Until;
            to = Math.Min(to, connection.Until);
            if (to <= from) return;
            _unsure.Remove((from, to));
            // One that goes on has what it was handed. One that ends here may not, unless this byte is with the browser for sure.
            Settle(from, last ? to - 1 : to);
            connection.LastInDoubt = last
                && (!_handed.Any(r => r.From < to && to <= r.To) || Connections.Any(c => c.LastInDoubt && c.End == to));
            Hand(from, to);
        }

        /// <summary>
        /// The browser goes on with the copy it has, and asks for the part from <paramref name="at"/> on: what a lost connection gave
        /// it up to there did arrive. What a connection was to bring from there on is not counted, also when the part ends before
        /// it: the browser may have left that connection, and the server can still write into it while nobody reads.
        /// </summary>
        public void GoesOnFrom(long at, long size)
        {
            foreach (var (from, to) in _unsure)
                if (from < at && at <= to) Hand(from, at);
            _unsure.Clear();
            Settle(at - 1, at);
            // What comes after the part it does not speak of.
            if (Doubted) Lack(at, size);
            Doubted = false;
            foreach (var c in Connections)
                c.Until = Math.Min(c.Until, Math.Max(c.From, at));
        }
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
        /// <summary>The oldest first.</summary>
        public readonly List<Copy> Copies = [];
        public DateTimeOffset Since = since, Started = since;
        public string State = "opening";
        public byte[]? LinkHash;
        public OpenHostFile? File;
        public long Size;
        public string? Error, Message;
        public DateTimeOffset? AsOf;
        public bool Running => State is "opening" or "ready" or "sending";
        public bool Idle => State is "interrupted" or "sent" && LinkHash is not null;
        public bool Over => !Running && !Idle;
        /// <summary>Whether a browser was handed a whole copy.</summary>
        public bool Whole => Copies.Any(c => !c.Doubted && c.Sent == Size);
        /// <summary>How far it is, for the page: of the copies being sent, the one that has most.</summary>
        public long Progress => (Connections.Any(c => c.Copy is not null) ? Copies.Where(c => c.Connections.Any()) : Copies.Where(c => !c.Doubted))
            .Select(c => c.Sent).DefaultIfEmpty().Max();

        /// <summary>When another connection last took something; null when none is being sent. One still asking its host is not.</summary>
        public DateTimeOffset? SentBeside(Connection connection) =>
            Connections.Where(c => c != connection && c.End > 0).Max(c => (DateTimeOffset?)c.Moved);

        /// <summary>Begins a copy. Too many: the one without a connection that has least goes, the oldest first.</summary>
        public Copy Begin()
        {
            if (Copies.Count >= MaxCopies && Copies.Where(c => !c.Connections.Any()).MinBy(c => c.Sent) is { } least) Copies.Remove(least);
            var copy = new Copy($"\"{Random(16)}\"", Connections);
            Copies.Add(copy);
            return copy;
        }

        public bool Remove(Connection connection, bool whole)
        {
            if (!Connections.Remove(connection)) return false;
            connection.Copy?.Left(connection, whole);
            return true;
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
            // Of a copy that is not known, as of another version: refused before it takes the place of a connection that is sending.
            var copy = first ? d.Copies[0] : d.Copies.Find(c => c.ETag == CopyOf(context.Request.Headers));
            if (copy is null && Named(context.Request.Headers)) return (412, "changed");
            if (d.Idle)
            {
                var active = _downloads.Values.Where(x => x.Running).ToList();
                if (active.Count >= MaxInAll || active.Count(x => x.DeviceId == d.DeviceId) >= MaxPerDevice) return (503, "busy");
            }
            // One more than allowed may ask its question; which one makes room is seen when it is answered.
            if (d.Connections.Count > MaxConnections) return (503, "busy");
            if (first) d.Started = now;
            (d.State, d.Error, d.Message, d.AsOf, d.LastSessionId) = ("sending", null, null, null, session.SessionId);
            connection = new Connection(stop, now) { Copy = copy };
            d.Connections.Add(connection);
            file = d.File!;
        }

        var response = context.Response;
        using var ended = d.Stop.Token.UnsafeRegister(static c => Cancel((CancellationTokenSource)c!), stop);
        using var silence = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _auth.Time);
        var written = false;
        try
        {
            var wanted = first || connection.Copy is null ? null : Wanted(context.Request.Headers, connection.Copy.ETag, file.Content.TotalSize);
            HostFileStream? content = first ? file.Content : null;
            var size = file.Content.TotalSize;
            var (isPart, reopened) = (wanted is not null, false);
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
                        if (!Named(context.Request.Headers)) connection.Copy!.GoesOnFrom(from, size);
                        // Of any copy: the browser may have thrown away the others.
                        foreach (var copy in d.Copies) copy.Lack(from, end);
                        // From here on another may replace it, also while the host is asked.
                        (connection.From, connection.Until) = (from, end);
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
                (isPart, reopened, from, end) = (false, true, 0, size);
                List<Connection> dropped;
                lock (_lock)
                {
                    if (d.State != "sending") return Gone;
                    if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                    dropped = d.Connections.Where(c => c != connection).ToList();
                    d.Connections.RemoveAll(dropped.Contains);
                    connection.Copy = Take(d, file);
                }
                Drop(dropped);
            }
            Connection? stillest = null;
            string etag;
            lock (_lock)
            {
                if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                (connection.At, connection.End) = (from, end);
                if (!isPart) (connection.From, connection.Until) = (from, end);
                connection.Moved = _auth.Time.GetUtcNow();
                if (!isPart && !first && !reopened)
                {
                    // The whole file again counts only once the host gives it: until then it may be anybody's second look, which, like
                    // one beside a running connection, says nothing about a copy that was sent.
                    if (d.SentBeside(connection) is null)
                        foreach (var sent in d.Copies.Where(c => c.Sent == size)) sent.Doubted = true;
                    connection.Copy = d.Begin();
                }
                etag = connection.Copy!.ETag;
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
                        if (d.Connections.Contains(connection)) connection.Copy.Give(connection, connection.At + piece.Length);
                    silence.CancelAfter(ReceiverPatience);
                    await response.Body.WriteAsync(piece, either.Token).ConfigureAwait(false);
                    silence.CancelAfter(Timeout.InfiniteTimeSpan);
                    // A write that need not wait does not look at the token.
                    either.Token.ThrowIfCancellationRequested();
                    lock (_lock)
                    {
                        // Dropped for another connection, or for another version.
                        if (!d.Connections.Contains(connection)) throw new OperationCanceledException();
                        connection.Copy.Took(connection, connection.At + piece.Length);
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
    /// The part a request asks for: one range, of the copy it names (<c>If-Range</c>; or <c>If-Match</c>, which the extra
    /// connections of a browser send). Null for the whole file: HTTP says to ignore a range that names no version, or another.
    /// </summary>
    private static (long From, long End)? Wanted(IHeaderDictionary headers, string etag, long size)
    {
        if (headers.IfRange.Count > 0 ? headers.IfRange != etag : !Named(headers)) return null;
        if (headers.Range.Count != 1 || !RangeHeaderValue.TryParse(headers.Range.ToString(), out var range)
            || !range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) || range.Ranges.Count != 1) return null;
        var one = range.Ranges.First();
        if (one.From is not { } from || from >= size) return null;
        return (from, Math.Min(one.To ?? long.MaxValue - 1, size - 1) + 1);
    }

    /// <summary>Whether the request is for one version only (<c>If-Match</c>); <c>*</c> is any.</summary>
    private static bool Named(IHeaderDictionary headers) => headers.IfMatch.Count > 0 && headers.IfMatch != "*";

    /// <summary>The copy a request names; null when it names none.</summary>
    private static string? CopyOf(IHeaderDictionary headers) => Named(headers) ? headers.IfMatch : headers.IfRange;

    /// <summary>The connection is done. The last one decides: the file is with the browser, or can be asked for again.</summary>
    private void Leave(Download d, Connection connection, bool whole, string? error = null, string? message = null)
    {
        lock (_lock)
        {
            if (!d.Remove(connection, whole) || d.State != "sending") return;
            if (d.Connections.Count > 0) return;
            d.Since = _auth.Time.GetUtcNow();
            if (d.Whole && (whole || d.Size > 0)) (d.State, d.AsOf) = ("sent", d.File!.Content.AsOf);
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

    /// <summary>The file as it is now, and the first copy of it: what was sent of another version goes with none of this one.</summary>
    private static Copy Take(Download d, OpenHostFile file)
    {
        (d.File, d.Size) = (file, file.Content.TotalSize);
        d.Copies.Clear();
        return d.Begin();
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
    internal const int LinkChars = 43;

    internal static byte[] Hash(string link) => SHA256.HashData(Encoding.UTF8.GetBytes(link));

    internal static string Random(int bytes) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

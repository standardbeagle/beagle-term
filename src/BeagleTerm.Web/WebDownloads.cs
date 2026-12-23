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

/// <summary>What <see cref="WebDownloads.BeginAsync"/> answers: the file and its one-use token, or why not.</summary>
internal sealed record BegunDownload(string? Id, string? Token, string? Name, long Size, string? Error = null, string? Message = null);

/// <summary>Where a download is: <c>ready</c>, <c>sending</c>, <c>sent</c>, <c>failed</c>, <c>cancelled</c> or <c>expired</c>.</summary>
/// <param name="AsOf">Of one that was sent: when the file was as long as that, if it has grown since.</param>
internal sealed record DownloadStatus(string State, long Sent, long Size, string? Error, string? Message, DateTimeOffset? AsOf);

/// <summary>
/// Files a paired device saves, of any size (docs/design/web-client/DESIGN.md, "Files"). A page cannot write a file as it
/// arrives, so the bytes go to the browser's own download manager, which puts them on the device's disk: the page asks for a
/// file (<see cref="BeginAsync"/>), gets a token, and posts it in a form (<see cref="StreamAsync"/>).
/// <para>The token works once, for <see cref="TokenLifetime"/>, for the device and session that asked and the one path that was
/// resolved then. It is never logged. What ends the device's access (<see cref="Cut"/>: removed, Files turned off, signed out)
/// ends its downloads at once, also the ones already sending.</para>
/// <para>One slice is held per download. The next is read from the host when the browser took the last, so a slow phone slows
/// the reading and fills nothing. The length is sent first and any failure breaks the connection, so a browser never takes a
/// part for the whole.</para>
/// </summary>
internal sealed class WebDownloads : IDisposable
{
    public const string BeginPath = "/api/files/download/begin";
    public const string StartPath = "/api/files/download/start";
    public const string StatusPath = "/api/files/download/status";
    public const string CancelPath = "/api/files/download/cancel";

    public const int MaxPathChars = 4096;
    public const int MaxIdChars = 256;
    public const int MaxFormBytes = 128;
    internal const int MaxPerDevice = 4;
    internal const int MaxInAll = 16;
    private const int MaxEndedPerDevice = 32;
    private const int PieceBytes = 64 * 1024;

    internal static readonly TimeSpan TokenLifetime = TimeSpan.FromSeconds(60);
    /// <summary>How long a browser may take none of the bytes (it paused, or the phone is out of reach).</summary>
    internal static readonly TimeSpan ReceiverPatience = TimeSpan.FromMinutes(5);
    /// <summary>How long the page can still ask how a download ended.</summary>
    internal static readonly TimeSpan EndedKept = TimeSpan.FromMinutes(10);

    private sealed class Download(string id, string deviceId, string sessionId, DateTimeOffset since)
    {
        public readonly string Id = id, DeviceId = deviceId, SessionId = sessionId;
        public readonly CancellationTokenSource Stop = new();
        public DateTimeOffset Since = since;
        public string State = "opening";
        public byte[]? TokenHash;
        public OpenHostFile? File;
        public long Size, Sent;
        public string? Error, Message;
        public DateTimeOffset? AsOf;
        public bool Ended => State is not ("opening" or "ready" or "sending");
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
        var d = new Download("dl_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12)), session.DeviceId, session.SessionId, _auth.Time.GetUtcNow());
        Sweep();
        lock (_lock)
        {
            var active = _downloads.Values.Where(x => !x.Ended).ToList();
            if (_disposed || active.Count >= MaxInAll || active.Count(x => x.DeviceId == d.DeviceId) >= MaxPerDevice)
                return Refused("busy", "Too many downloads are running. Try again when one is done.");
            foreach (var old in _downloads.Values.Where(x => x.Ended && x.DeviceId == d.DeviceId).OrderByDescending(x => x.Since).Skip(MaxEndedPerDevice - 1).ToList())
                _downloads.Remove(old.Id);
            _downloads[d.Id] = d;
        }
        // Listed before this look at the table: access taken away from here on finds the download (Cut).
        if (_auth.Store.GetWebDevice(d.DeviceId) is not { IsActive: true } device || !device.Scopes.Contains(DeviceGate.Files))
            Cut(d.DeviceId);
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(d.Stop.Token, ct);
            var file = await _open(target, stop.Token).ConfigureAwait(false);
            var token = Base64Url(RandomNumberGenerator.GetBytes(32));
            lock (_lock)
            {
                if (d.State != "opening") return Refused("cancelled", "The download was cancelled.");
                (d.State, d.File, d.Size, d.TokenHash, d.Since) = ("ready", file, file.Content.TotalSize, Hash(token), _auth.Time.GetUtcNow());
            }
            return new BegunDownload(d.Id, token, file.Name, file.Content.TotalSize);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var (code, message) = Describe(ex);
            if (ex is not (FileDownloadException or OperationCanceledException)) DiagnosticLog.Log($"[WebDownloads] {d.Id} not opened: {ex}");
            End(d, "failed", code, message);
            return Refused(code, message);
        }
    }

    /// <summary>
    /// Sends the file <paramref name="token"/> stands for. False, with nothing written, when there is none: unknown, used, late,
    /// or another session's.
    /// </summary>
    public async Task<bool> StreamAsync(HttpContext context, DeviceSession session, string token)
    {
        if (token.Length is 0 or > MaxFormBytes) return false;
        var hash = Hash(token);
        Download? d;
        OpenHostFile file;
        lock (_lock)
        {
            var now = _auth.Time.GetUtcNow();
            d = _downloads.Values.FirstOrDefault(x => x.State == "ready" && x.TokenHash is { } h && CryptographicOperations.FixedTimeEquals(h, hash));
            if (d is null || d.DeviceId != session.DeviceId || d.SessionId != session.SessionId || now - d.Since >= TokenLifetime) return false;
            (d.State, d.TokenHash) = ("sending", null);
            file = d.File!;
        }
        var response = context.Response;
        try
        {
            // The browser may be slow or paused; ReceiverPatience is the bound here.
            if (context.Features.Get<IHttpMinResponseDataRateFeature>() is { } rate) rate.MinDataRate = null;
            var name = new ContentDispositionHeaderValue("attachment");
            name.SetHttpFileName(FileTransferHandler.SafeFileName(file.Name) ?? "download");
            response.StatusCode = 200;
            response.ContentType = "application/octet-stream";
            response.ContentLength = d.Size;
            response.Headers.ContentDisposition = name.ToString();
            // The page posts its form into a frame of its own, so that a refusal never replaces the app.
            response.Headers.XFrameOptions = "SAMEORIGIN";
            response.Headers.AcceptRanges = "none";

            using var silence = new CancellationTokenSource(Timeout.InfiniteTimeSpan, _auth.Time);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(d.Stop.Token, context.RequestAborted, silence.Token);
            await response.StartAsync(stop.Token).ConfigureAwait(false);
            while (await file.Content.NextAsync(stop.Token).ConfigureAwait(false) is { } slice)
                for (var at = 0; at < slice.Length; at += PieceBytes)
                {
                    var piece = slice.AsMemory(at, Math.Min(PieceBytes, slice.Length - at));
                    silence.CancelAfter(ReceiverPatience);
                    await response.Body.WriteAsync(piece, stop.Token).ConfigureAwait(false);
                    silence.CancelAfter(Timeout.InfiniteTimeSpan);
                    Interlocked.Add(ref d.Sent, piece.Length);
                    // A write that need not wait does not look at the token.
                    stop.Token.ThrowIfCancellationRequested();
                }
            await response.CompleteAsync().ConfigureAwait(false);
            lock (_lock)
            {
                if (!d.Ended) d.AsOf = file.Content.AsOf;
                EndLocked(d, "sent");
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // First: whoever learns the state must not still be receiving.
            context.Abort();
            if (ex is FileDownloadException) End(d, "failed", Describe(ex).Code, ex.Message);
            else if (d.Stop.IsCancellationRequested) End(d, "cancelled");
            else if (ex is OperationCanceledException or IOException)
                End(d, "failed", "disconnected", "The browser stopped the download, or the connection to this device was lost.");
            else
            {
                DiagnosticLog.Log($"[WebDownloads] {d.Id} failed: {ex}");
                End(d, "failed", "failed", ErrorSanitizer.ForClient(ex));
            }
        }
        return true;
    }

    /// <summary>Where the device's download is; null when it has none by that id.</summary>
    public DownloadStatus? StatusOf(string deviceId, string? id)
    {
        Sweep();
        lock (_lock)
            return Of(deviceId, id) is { } d ? new DownloadStatus(d.State, Interlocked.Read(ref d.Sent), d.Size, d.Error, d.Message, d.AsOf) : null;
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
        lock (_lock) mine = _downloads.Values.Where(d => d.DeviceId == deviceId && !d.Ended).ToList();
        Stop(mine);
    }

    /// <summary>The devices with a download that has not ended.</summary>
    public IReadOnlyList<string> Devices()
    {
        lock (_lock) return _downloads.Values.Where(d => !d.Ended).Select(d => d.DeviceId).Distinct().ToList();
    }

    /// <summary>Tokens nobody used, and downloads that ended a while ago.</summary>
    public void Sweep()
    {
        var now = _auth.Time.GetUtcNow();
        lock (_lock)
            foreach (var d in _downloads.Values.ToList())
                if (d.State == "ready" && now - d.Since >= TokenLifetime)
                    EndLocked(d, "expired", "expired", "The browser did not start the download.");
                else if (d.Ended && now - d.Since >= EndedKept) _downloads.Remove(d.Id);
    }

    public void Dispose()
    {
        List<Download> active;
        lock (_lock)
        {
            _disposed = true;
            active = _downloads.Values.Where(d => !d.Ended).ToList();
        }
        Stop(active);
    }

    private Download? Of(string deviceId, string? id) =>
        id is not null && _downloads.TryGetValue(id, out var d) && d.DeviceId == deviceId ? d : null;

    private void Stop(List<Download> downloads)
    {
        foreach (var d in downloads)
        {
            End(d, "cancelled");
            // Outside the lock: what waits on it runs here.
            d.Stop.Cancel();
        }
    }

    private void End(Download d, string state, string? error = null, string? message = null)
    {
        lock (_lock) EndLocked(d, state, error, message);
    }

    /// <summary>The first end is the one that counts; the slice and the token go with it.</summary>
    private void EndLocked(Download d, string state, string? error = null, string? message = null)
    {
        if (d.Ended) return;
        (d.State, d.Error, d.Message, d.TokenHash, d.File, d.Since) = (state, error, message, null, null, _auth.Time.GetUtcNow());
    }

    private static (string Code, string Message) Describe(Exception ex) => ex switch
    {
        FileDownloadException f => (f.Code, f.Message),
        OperationCanceledException => ("cancelled", "The download was cancelled."),
        _ => ("failed", ErrorSanitizer.ForClient(ex)),
    };

    private static BegunDownload Refused(string error, string message) => new(null, null, null, 0, error, message);

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

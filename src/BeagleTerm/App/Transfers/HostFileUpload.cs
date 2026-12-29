using System.Text.Json;
using BeagleTerm.App.Handlers;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Transfers;

/// <summary>One request to the session server on the file's host.</summary>
internal delegate Task<JsonRpcResponse> HostRequest(string method, Dictionary<string, object?> args, CancellationToken ct);

/// <summary>
/// Sends one file of this computer to a place on a host, whatever its size (docs/design/file-transfer.md). First the host says where
/// the file would go (<c>file.place</c> without an upload), then it takes the bytes in slices (<c>paste.file*</c>), then it puts the whole file
/// in its place. One slice is in memory at a time.
/// <para>
/// While the host does not answer, this waits, asks how far the upload is and goes on from there, for about two minutes, as
/// <c>host-file-transfer.ts</c> does for an attached file. An upload the host has forgotten (its session server was replaced) starts
/// again, unless the file may already be in its place: a second one could undo an edit made there since. Whatever the end is, the host's own copy is given up; if that can't be said to the host, it clears the copy away with the first upload after a day.
/// </para>
/// </summary>
internal sealed class HostFileUpload(HostRequest request, Func<TimeSpan, CancellationToken, Task>? pause = null)
{
    /// <summary>The waits between tries while the host does not answer, counted anew once it has taken a slice.</summary>
    internal static readonly IReadOnlyList<TimeSpan> RetryWaits =
        [.. new[] { 1, 2, 4, 8, 15, 30, 30, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    private const int MaxRestarts = 3;
    private const int DefaultSliceBytes = 160 * 1024;
    private const int MaxSliceBytes = 1024 * 1024;
    private static readonly TimeSpan GiveUpPatience = TimeSpan.FromSeconds(10);

    private readonly Func<TimeSpan, CancellationToken, Task> _pause = pause ?? Task.Delay;
    private int _misses;
    private int _restarts;
    private string? _uploadId;

    /// <summary>Whether what the host has is only guessed: it is asked before anything more is sent.</summary>
    private bool _unsure;

    /// <summary>Whether the source was looked at after its last byte was read. What happens to it later is no matter.</summary>
    private bool _whole;

    /// <summary>Whether <c>file.place</c> was asked for and not answered: the file may be in its place.</summary>
    private bool _maybePlaced;

    /// <param name="source">The file, open for reading. If it changes while it is sent, nothing is placed.</param>
    /// <param name="name">Its name, for when <paramref name="path"/> is a folder.</param>
    /// <param name="path">Where it goes, as the user wrote it: the host resolves it.</param>
    /// <param name="onSent">Told how many bytes the host has.</param>
    /// <returns>The file's path on the host.</returns>
    /// <exception cref="FileUploadException">It did not get there; what was at the path before is still there.</exception>
    public async Task<string> SendAsync(FileStream source, string name, string path, Action<long>? onSent, CancellationToken ct)
    {
        var length = source.Length;
        var written = File.GetLastWriteTimeUtc(source.SafeFileHandle);
        // One that only got longer can't be told from one that was rewritten.
        bool Changed() => source.Length != length || File.GetLastWriteTimeUtc(source.SafeFileHandle) != written;
        // Resolved once: a `cd` made while the bytes go must not change where they end up.
        var place = Text(await CheckAsync(new() { ["path"] = path, ["name"] = name, ["size"] = length }, ct), "path")
            ?? throw FileUploadException.Refused("The host did not say where the file goes.");
        try
        {
            while (true)
            {
                await UploadAsync(length, (offset, into, token) => ReadAsync(source, offset, into, token), Changed,
                    new() { ["name"] = name, ["size"] = length, ["toPlace"] = true }, null, onSent, ct);
                if (await AskAsync("file.place", new() { ["path"] = place, ["uploadId"] = _uploadId }, ct) is { } placed)
                    return Text(placed, "path") ?? place;
            }
        }
        finally
        {
            await GiveUpAsync();
        }
    }

    /// <summary>
    /// Sends a file to the host as one attached to <paramref name="question"/> (<c>paste.fileBegin {for}</c>), and leaves it there as an
    /// upload for whoever takes it.
    /// </summary>
    /// <param name="read">Fills the memory from an offset of the file; it throws when the file is not what it was.</param>
    /// <returns>The upload's id. Until it is taken, the caller gives it up (<see cref="GiveUpAsync"/>) when nothing comes of it.</returns>
    /// <exception cref="FileUploadException">It did not get there, and nothing is left of it.</exception>
    public async Task<string> AttachAsync(string name, long length, string? type, string question, Func<long, Memory<byte>, CancellationToken, Task> read, CancellationToken ct)
    {
        try
        {
            var begin = new Dictionary<string, object?> { ["name"] = name, ["size"] = length, ["for"] = question };
            if (type is not null) begin["type"] = type;
            // An older session server would take the file, and then not know what it is for.
            await UploadAsync(length, read, () => false, begin,
                begun => begun.TryGetProperty("forAnswer", out var a) && a.ValueKind == JsonValueKind.True ? null : FileUploadException.HostTooOld(), null, ct);
            return _uploadId!;
        }
        catch
        {
            await GiveUpAsync();
            throw;
        }
    }

    /// <summary>Until the host has every byte and has ended the upload (<see cref="_uploadId"/>). Called again, it asks the host how far that is.</summary>
    /// <param name="changed">Whether the file is another one since: the slices may be of two.</param>
    /// <param name="refuse">Why the host's answer to the first request won't do.</param>
    private async Task UploadAsync(long length, Func<long, Memory<byte>, CancellationToken, Task> read, Func<bool> changed,
        Dictionary<string, object?> begin, Func<JsonElement, FileUploadException?>? refuse, Action<long>? onSent, CancellationToken ct)
    {
        var slice = new byte[DefaultSliceBytes];
        long offset = 0;
        var ended = false;
        while (true)
        {
            if (_uploadId is null)
            {
                if (await AskAsync(PasteFileMethods.Begin, begin, ct) is not { } begun) continue;
                _uploadId = Text(begun, "uploadId") ?? throw FileUploadException.Refused("The host did not open the upload.");
                if (refuse?.Invoke(begun) is { } unfit) throw unfit;
                if (begun.TryGetProperty("chunkBytes", out var c) && c.TryGetInt32(out var bytes) && bytes > 0)
                    slice = new byte[Math.Min(bytes, MaxSliceBytes)];
                (offset, ended, _whole, _unsure) = (0, false, false, false);
            }
            else if (_unsure)
            {
                if (await AskAsync(PasteFileMethods.Status, new() { ["uploadId"] = _uploadId }, ct) is not { } status) continue;
                if (!status.TryGetProperty("received", out var r) || !r.TryGetInt64(out offset) || offset < 0 || offset > length)
                    throw FileUploadException.Refused("The host did not say how far the upload is.");
                (ended, _unsure) = (false, false);
                onSent?.Invoke(offset);
            }
            else if (offset < length)
            {
                var count = (int)Math.Min(slice.Length, length - offset);
                _whole = false;
                await read(offset, slice.AsMemory(0, count), ct);
                var args = new Dictionary<string, object?>
                {
                    ["uploadId"] = _uploadId, ["offset"] = offset, ["data"] = Convert.ToBase64String(slice, 0, count)
                };
                if (await AskAsync(PasteFileMethods.Append, args, ct) is null) continue;
                _misses = 0;
                offset += count;
                onSent?.Invoke(offset);
            }
            else if (!ended)
            {
                if (!_whole && changed()) throw FileUploadException.Changed();
                _whole = true;
                ended = await AskAsync(PasteFileMethods.End, new() { ["uploadId"] = _uploadId }, ct) is not null;
            }
            else return;
        }
    }

    /// <summary>The first request. Nothing has been sent, so a host that does not answer is said at once.</summary>
    private async Task<JsonElement> CheckAsync(Dictionary<string, object?> args, CancellationToken ct)
    {
        JsonRpcResponse response;
        try { response = await request("file.place", args, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is OperationCanceledException || !ErrorSanitizer.IsUserFacing(ex))
        {
            throw FileUploadException.ConnectionLost(ex);
        }
        return response.IsError ? throw Refusal(response.Error!) : ResultOf(response);
    }

    /// <summary>One step. Null when nothing came of it, and how far the upload is must be asked for.</summary>
    private async Task<JsonElement?> AskAsync(string method, Dictionary<string, object?> args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Exception? noAnswer = null;
        try
        {
            var response = await request(method, args, ct);
            if (!response.IsError) return ResultOf(response);
            var error = response.Error!;
            var code = BridgeRefusals.DataString(error, "code");
            _unsure = true;
            if (code == "unknown-upload")
            {
                if (_maybePlaced) throw FileUploadException.Unknown();
                if (++_restarts > MaxRestarts) throw Refusal(error);
                _uploadId = null;
                return null;
            }
            // Out of step: a slice whose answer was lost is still being written, or did arrive.
            if (code != "out-of-step" && !BridgeRefusals.IsUpgrading(error)) throw Refusal(error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not (FileUploadException or HostWorkUnavailableException or UnknownSessionException or SessionEndedException))
        {
            DiagnosticLog.Log($"[HostFileUpload] {method} was not answered: {ex.GetType().Name}");
            (noAnswer, _unsure) = (ex, true);
            _maybePlaced |= method == "file.place";
        }
        if (_misses >= RetryWaits.Count) throw _maybePlaced ? FileUploadException.Unknown(noAnswer) : FileUploadException.ConnectionLost(noAnswer);
        await _pause(RetryWaits[_misses++], ct);
        return null;
    }

    /// <summary>Has the host drop its copy, if there is one.</summary>
    public async Task GiveUpAsync()
    {
        if (_uploadId is not { } id) return;
        _uploadId = null;
        using var patience = new CancellationTokenSource(GiveUpPatience);
        try { await request(PasteFileMethods.Abort, new() { ["uploadId"] = id }, patience.Token); }
        catch (Exception ex)
        {
            // The host clears it away itself later.
            DiagnosticLog.Log($"[HostFileUpload] the host's copy was not given up: {ex.GetType().Name}");
        }
    }

    private static async Task ReadAsync(FileStream source, long offset, Memory<byte> into, CancellationToken ct)
    {
        try
        {
            source.Position = offset;
            await source.ReadExactlyAsync(into, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw FileUploadException.Changed(ex);
        }
    }

    private static FileUploadException Refusal(JsonRpcError error)
        => error.Code == JsonRpcProtocol.MethodNotFound ? FileUploadException.HostTooOld() : FileUploadException.Refused(error.Message);

    private static JsonElement ResultOf(JsonRpcResponse response)
        => response.Result is { ValueKind: JsonValueKind.Object } result ? result : throw FileUploadException.Refused("The host sent an empty answer.");

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { Length: > 0 } text ? text : null;
}

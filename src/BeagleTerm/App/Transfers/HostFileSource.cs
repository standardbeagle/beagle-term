using System.Text.Json;
using BeagleTerm.PowerShell;
using BeagleTerm.App.Handlers;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Transfers;

/// <summary>
/// A file somebody asks to save: its path as they have it, with the terminal that printed it (whose working directory a
/// relative path then means) and the session manager whose host has it.
/// </summary>
internal sealed record DownloadTarget(string Path, string? ProcessId, string? SessionManagerId);

/// <summary>One resolved file on its host, open for reading to the end.</summary>
internal sealed record OpenHostFile(string Name, HostFileStream Content);

/// <summary>
/// Opens files on whichever host has them, for a download whose bytes do not travel as window messages (the web host's).
/// The path is resolved once; every slice then reads that one path (<see cref="HostFileStream"/>).
/// </summary>
internal sealed class HostFileSource(SessionManagerBridgeResolver routes)
{
    internal const int SliceBytes = 1024 * 1024;

    /// <exception cref="FileDownloadException">The host refused, or cannot be reached.</exception>
    public async Task<OpenHostFile> OpenAsync(DownloadTarget target, CancellationToken ct)
    {
        var route = routes.RouteFor(target.SessionManagerId);
        ISessionBridge bridge;
        try { bridge = await route.Manager.GetOrCreateBridgeAsync(route.Config, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { throw FileDownloadException.ConnectionLost(ex); }

        var path = target.Path;
        if (target.ProcessId is { } processId)
        {
            JsonRpcResponse reply;
            try { reply = await bridge.SendRequestAsync("process.resolvePath", new { path, processId }, ct); }
            catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                throw FileDownloadException.ConnectionLost(ex);
            }
            if (reply.Error is { } error) throw FileDownloadException.Refused(error.Message ?? "The host could not find that path");
            if (reply.Result is not JsonElement { ValueKind: JsonValueKind.Object } r
                || !(r.TryGetProperty("exists", out var e) && e.ValueKind == JsonValueKind.True)
                || !(r.TryGetProperty("path", out var p) && p.GetString() is { Length: > 0 } absolute))
                throw FileDownloadException.Refused($"File not found: {path}");
            path = absolute;
        }
        var content = await HostFileStream.OpenAsync(async (offset, length, token) =>
        {
            var reply = await bridge.SendRequestAsync("file.serve", HostFileSlice.Request(path, null, offset, length), token);
            try { return HostFileSlice.From(reply, offset); }
            catch (FileDownloadException ex) when (ex.Reason == FileDownloadFailure.Refused && path != target.Path && ex.Message.Contains(path))
            {
                // The device named the file its own way, and learns no more about the host's folders than that.
                throw FileDownloadException.Refused(ex.Message.Replace(path, target.Path));
            }
        }, SliceBytes, ct);
        var name = path.Replace('\\', '/').TrimEnd('/').Split('/')[^1];
        return new OpenHostFile(name.Length == 0 ? "download" : name, content);
    }
}

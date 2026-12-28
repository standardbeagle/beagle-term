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

/// <summary>
/// One resolved file on its host, open for reading to the end. <paramref name="Reopen"/> looks at the same resolved path again: the
/// terminal a relative path was meant for may have moved on, or closed.
/// </summary>
internal sealed record OpenHostFile(string Name, HostFileStream Content, Func<CancellationToken, Task<OpenHostFile>> Reopen);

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
        if (route.Config.HostWorkRefusal is { } refusal) throw FileDownloadException.Refused(refusal);
        // Asked for every time: a link that drops or a host that restarts gets a new bridge, and the old one never works again.
        // A host's own route holds the one connection it was made with, so that is looked up again. Any other route is kept: an id
        // that is no longer known would be answered with this computer.
        Task<ISessionBridge> BridgeAsync(CancellationToken token)
        {
            var now = route.IsHostLink ? routes.RouteFor(target.SessionManagerId) : route;
            return now.Manager.GetOrCreateBridgeAsync(now.Config, token);
        }

        var path = target.Path;
        if (target.ProcessId is { } processId)
        {
            JsonRpcResponse reply;
            try { reply = await (await BridgeAsync(ct)).SendRequestAsync("process.resolvePath", new { path, processId, throughSessionManagerId = target.SessionManagerId }, ct); }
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
        var name = path.Replace('\\', '/').TrimEnd('/').Split('/')[^1];
        return await OpenResolvedAsync(ct);

        async Task<OpenHostFile> OpenResolvedAsync(CancellationToken opening) =>
            new(name.Length == 0 ? "download" : name, await HostFileStream.OpenAsync(ReadAsync, SliceBytes, opening), OpenResolvedAsync);

        async Task<HostFileSlice> ReadAsync(long offset, long length, CancellationToken token)
        {
            var bridge = await BridgeAsync(token);
            var reply = await bridge.SendRequestAsync("file.serve", HostFileSlice.RequestThrough(path, target.SessionManagerId, offset, length), token);
            var slice = HostFileSlice.From(reply, offset);
            // The device named the file its own way, and learns no more about the host's folders than that.
            return path == target.Path ? slice : slice with { Error = slice.Error?.Replace(path, target.Path) };
        }
    }
}

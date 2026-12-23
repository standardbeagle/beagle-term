using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>
/// A typed answer from the session server. A failure carries no value, so it cannot be mistaken
/// for a valid empty one (an empty job list is an answer; an unreachable manager is not).
/// </summary>
internal sealed record SessionRuntimeResult(JsonElement? Value, string? Error)
{
    public bool IsError => Error is not null;
}

/// <summary>
/// GUI-side thin forwarder for one session manager's runtime state: its background jobs, variables,
/// widgets, running/idle status and PowerShell modules. Every call is an <c>sm.*</c> RPC addressed
/// by the manager's id over its <see cref="ISessionBridge"/>, so the answer comes from the runspace
/// the user's commands actually run on — wherever that is — and never from a GUI-local stand-in.
/// No job, module or variable logic lives here; that is the daemon's <c>SmRuntimeRpcHandler</c>.
/// The bridge abstracts local / WSL / SSH, so this never branches on connection kind.
/// </summary>
internal sealed class SessionRuntimeProxy
{
    private readonly ISessionBridge _bridge;
    private readonly string _sessionManagerId;

    public SessionRuntimeProxy(ISessionBridge bridge, string sessionManagerId)
    {
        _bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        _sessionManagerId = sessionManagerId ?? throw new ArgumentNullException(nameof(sessionManagerId));
    }

    public string SessionManagerId => _sessionManagerId;

    /// <summary>
    /// The proxy for a registered session's manager: its bridge, addressed by the manager id the
    /// daemon keys it by (the context's own id when it was registered without one).
    /// </summary>
    public static async Task<SessionRuntimeProxy> ForContextAsync(
        BeagleTerm.PowerShell.BridgeSessionContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var smId = string.IsNullOrEmpty(context.SessionManagerId) ? context.Id : context.SessionManagerId;
        return new SessionRuntimeProxy(await context.GetSessionBridgeAsync(ct).ConfigureAwait(false), smId);
    }

    public Task<SessionRuntimeResult> ListJobsAsync(CancellationToken ct = default)
        => CallAsync("sm.jobs.list", new { }, ct);

    /// <param name="after">
    /// A reader's cursor (<c>{ output, errors, warnings }</c>). When given, the read returns only
    /// what is past it and consumes nothing; <paramref name="keep"/> is then irrelevant.
    /// </param>
    public Task<SessionRuntimeResult> GetJobOutputAsync(string instanceId, bool keep, JsonElement? after = null,
        CancellationToken ct = default)
        => CallAsync("sm.jobs.output", new { instanceId, keep, after }, ct);

    public Task<SessionRuntimeResult> StopJobAsync(string instanceId, CancellationToken ct = default)
        => CallAsync("sm.jobs.stop", new { instanceId }, ct);

    public Task<SessionRuntimeResult> MarkJobSeenAsync(string instanceId, CancellationToken ct = default)
        => CallAsync("sm.jobs.seen", new { instanceId }, ct);

    public Task<SessionRuntimeResult> RemoveJobAsync(string instanceId, bool force, CancellationToken ct = default)
        => CallAsync("sm.jobs.remove", new { instanceId, force }, ct);

    public Task<SessionRuntimeResult> GetVariableAsync(string name, CancellationToken ct = default)
        => CallAsync("sm.variable.get", new { name }, ct);

    public Task<SessionRuntimeResult> GetWidgetAsync(string id, CancellationToken ct = default)
        => CallAsync("sm.widget.get", new { id }, ct);

    public Task<SessionRuntimeResult> GetStatusAsync(CancellationToken ct = default)
        => CallAsync("sm.status", new { }, ct);

    public Task<SessionRuntimeResult> ListModulesAsync(CancellationToken ct = default)
        => CallAsync("sm.modules.list", new { }, ct);

    public Task<SessionRuntimeResult> ListInstalledModuleNamesAsync(CancellationToken ct = default)
        => CallAsync("sm.modules.installed", new { }, ct);

    public Task<SessionRuntimeResult> ImportModuleAsync(string name, string? version, CancellationToken ct = default)
        => CallAsync("sm.modules.import", new { name, version }, ct);

    /// <summary>
    /// Removes one installed version; <paramref name="path"/> (its manifest path, as listed) picks
    /// between two copies of the same version in different module directories.
    /// </summary>
    public Task<SessionRuntimeResult> RemoveModuleAsync(string name, string? version, string? path,
        CancellationToken ct = default)
        => CallAsync("sm.modules.remove", new { name, version, path }, ct);

    public Task<SessionRuntimeResult> AddModulePathAsync(string path, CancellationToken ct = default)
        => CallAsync("sm.modules.addPath", new { path }, ct);

    /// <summary>What one request of an upload carries (the daemon takes no more).</summary>
    internal const int PackageSliceBytes = 1024 * 1024;

    /// <summary>What a host from before slices takes, in the one request it knows.</summary>
    internal const long WholePackageBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Installs a downloaded module package on the manager's own host. The package goes there in slices, each sent once the
    /// one before is written, so its size costs neither side memory nor the other traffic on the connection its turn.
    /// </summary>
    public async Task<SessionRuntimeResult> InstallModuleAsync(string name, string version, Stream package,
        CancellationToken ct = default)
    {
        var uploadId = Guid.NewGuid().ToString("N");
        var length = package.Length;
        var buffer = new byte[(int)Math.Min(PackageSliceBytes, Math.Max(1, length))];
        var handedOver = false;
        package.Position = 0;
        try
        {
            for (long offset = 0; offset < length;)
            {
                var read = await package.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                if (read == 0) return new(null, "The downloaded module package could not be read back");
                var reply = await SendAsync("sm.modules.upload",
                    new { uploadId, offset, length, data = Convert.ToBase64String(buffer, 0, read) }, ct).ConfigureAwait(false);
                if (offset == 0 && reply.Error?.Code == JsonRpcProtocol.MethodNotFound)
                {
                    handedOver = true;
                    return await InstallWholeAsync(name, version, package, ct).ConfigureAwait(false);
                }
                var sent = ToResult("sm.modules.upload", reply);
                if (sent.IsError) return sent;
                offset += read;
            }
            var result = await CallAsync("sm.modules.install", new { name, version, uploadId }, ct).ConfigureAwait(false);
            handedOver = !result.IsError;
            return result;
        }
        catch (IOException ex)
        {
            DiagnosticLog.Log($"[SessionRuntimeProxy] sending a module package ended: {ex}");
            return new(null, "The connection to this host was lost during the install. Once it is back, check the module list and try again.");
        }
        finally
        {
            if (!handedOver) await DropUploadAsync(uploadId).ConfigureAwait(false);
        }
    }

    private async Task<SessionRuntimeResult> InstallWholeAsync(string name, string version, Stream package, CancellationToken ct)
    {
        if (package.Length > WholePackageBytes)
            return new(null, "This host's BeagleTerm server is too old for a module package this large. Reconnect to update it, then install the module again.");
        var whole = new byte[package.Length];
        package.Position = 0;
        await package.ReadExactlyAsync(whole, ct).ConfigureAwait(false);
        return await CallAsync("sm.modules.install", new { name, version, package = Convert.ToBase64String(whole) }, ct).ConfigureAwait(false);
    }

    /// <summary>Best effort: a host that cannot be told drops it when the connection ends.</summary>
    private async Task DropUploadAsync(string uploadId)
    {
        try
        {
            var reply = await SendAsync("sm.modules.dropUpload", new { uploadId }, CancellationToken.None).ConfigureAwait(false);
            if (reply.Error is { } error) DiagnosticLog.Log($"[SessionRuntimeProxy] a module package was not dropped: {error.Code}");
        }
        catch (Exception ex) { DiagnosticLog.Log($"[SessionRuntimeProxy] a module package was not dropped: {ex.GetType().Name}"); }
    }

    private async Task<SessionRuntimeResult> CallAsync(string method, object extra, CancellationToken ct)
        => ToResult(method, await SendAsync(method, extra, ct).ConfigureAwait(false));

    private Task<JsonRpcResponse> SendAsync(string method, object extra, CancellationToken ct)
    {
        // The extra fields ride beside the manager id. `sessionManagerId` is what the daemon reads,
        // and what the dispatcher's ordering key falls back to, so these calls chain with that
        // manager's other requests.
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var prop in JsonSerializer.SerializeToElement(extra).EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Null) continue;
            fields[prop.Name] = prop.Value.Clone();
        }
        fields["sessionManagerId"] = _sessionManagerId;

        return _bridge.SendRequestAsync(method, fields, ct);
    }

    private static SessionRuntimeResult ToResult(string method, JsonRpcResponse response)
    {
        if (response.IsError)
            return new(null, string.IsNullOrEmpty(response.Error?.Message) ? $"{method} failed" : response.Error!.Message);
        if (response.Result is not { } result)
            return new(null, $"The host returned no result for {method}");
        return new(result, null);
    }
}

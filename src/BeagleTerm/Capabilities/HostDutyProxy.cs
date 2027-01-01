using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>GUI-side thin forwarder for a duty of a host's session server: the daemon decides, its answer is carried as it came.</summary>
internal sealed class HostDutyProxy(ISessionBridge bridge)
{
    /// <summary>What the duty says now, or why it can't be told. Unsupported: the session server is too old to have the duty.</summary>
    public async Task<(object? Result, string? Error, bool Unsupported)> ListAsync(string method, string tooOld, string noList, CancellationToken ct)
    {
        var response = await bridge.SendRequestAsync(method, null, ct).ConfigureAwait(false);
        if (response.Error is not { } error) return (response.Result, null, false);
        return error.Code == JsonRpcProtocol.MethodNotFound ? (null, tooOld, true) : (null, noList, false);
    }

    public Task<JsonRpcResponse> ActAsync(string method, IReadOnlyDictionary<string, object?> args, CancellationToken ct) =>
        bridge.SendRequestAsync(method, args, ct);
}

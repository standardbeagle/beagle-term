using BeagleTerm.Pty.Transport;
using BeagleTerm.Terminal;

namespace BeagleTerm.App.Capabilities;

/// <summary>GUI-side thin forwarder for a host's idle containers (<c>container.*</c>): the daemon decides, its answer is carried as it came.</summary>
internal sealed class ContainerProxy(ISessionBridge bridge)
{
    internal const string TooOld = "This host's session server is too old to look after containers";

    public async Task<(object? Result, string? Error, bool Unsupported)> ListAsync(CancellationToken ct)
    {
        var response = await bridge.SendRequestAsync("container.list", null, ct).ConfigureAwait(false);
        if (response.Error is not { } error) return (response.Result, null, false);
        return error.Code == JsonRpcProtocol.MethodNotFound ? (null, TooOld, true) : (null, "The host could not list its containers", false);
    }

    public Task<JsonRpcResponse> ActAsync(string method, IReadOnlyDictionary<string, object?> args, CancellationToken ct) =>
        bridge.SendRequestAsync(method, args, ct);
}

using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Refuses a DESTRUCTIVE method issued by a client that does not hold the thing it names.
///
/// <para>
/// <see cref="AttachTakeover"/> already protects <c>attach</c> from a second GUI silently stealing
/// a terminal, but <c>close</c>, <c>kill</c> and <c>abort</c> had no such protection: they acted on
/// any id from any authenticated client. On the shared <c>default</c> instance — which the dev
/// backend, an installed app and every other checkout join by default — one window could destroy
/// another window's chat or terminal by id alone. The threat model here is an authenticated
/// client, so this is a two-window robustness gap rather than a privilege boundary; the point is
/// that a mistake cannot silently end someone else's work.
/// </para>
/// <para>
/// A thing with NO holder is fair game. That is not a hole, it is the tmux contract: a detached
/// session belongs to whoever reclaims it, and requiring ownership to close one would leave
/// abandoned sessions permanently unkillable. Only a live foreign holder refuses, and the refusal
/// carries the holder id so an informed caller can pass <c>force</c> — the same shape a takeover
/// takes on attach.
/// </para>
/// </summary>
internal static class OwnershipGuard
{
    /// <summary>Fixed public text; the holder id travels in <c>data</c>.</summary>
    public const string RefusedMessage = "Refused: another client holds this session";

    /// <summary>
    /// Whether the caller may act destructively on something held by <paramref name="holder"/>.
    /// True when nobody holds it, when the caller holds it, or when the caller named the holder
    /// it means to override via <c>force</c>.
    /// </summary>
    public static bool MayAct(string? holder, string callerClientId, JsonRpcRequest request)
    {
        if (string.IsNullOrEmpty(holder)) return true;
        if (string.Equals(holder, callerClientId, StringComparison.Ordinal)) return true;
        return string.Equals(ParseForce(request), holder, StringComparison.Ordinal);
    }

    /// <summary>
    /// The holder the caller declares it means to override. A string, like <c>takeover</c>, and
    /// for the same reason: a bare boolean is set unconditionally by every caller that has one,
    /// which turns the check off everywhere at once. A non-string (including <c>true</c>) is
    /// treated as absent so an older client degrades to the refusal rather than an InvalidParams.
    /// </summary>
    public static string? ParseForce(JsonRpcRequest request)
    {
        if (request.GetParam("force") is not { } el) return null;
        if (el.ValueKind != JsonValueKind.String) return null;
        var value = el.GetString();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>
    /// Writes the standard refusal. Returns true if it wrote one (i.e. the caller must stop);
    /// false when the caller may proceed.
    /// </summary>
    public static async Task<bool> RefuseIfForeignAsync(ServerClient client, JsonRpcRequest request,
        string? holder, CancellationToken ct)
    {
        if (MayAct(holder, client.Id, request)) return false;

        if (!request.IsNotification)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                RefusedMessage, new { holderClientId = holder }, ct);
        }
        return true;
    }
}

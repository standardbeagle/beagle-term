using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The wire contract for displacing a live holder on <c>session.attach</c> / <c>process.attach</c>.
///
/// <para>
/// <c>takeover</c> is a STRING naming the daemon-side client id the caller expects to displace.
/// The daemon honours it only when that is the current live holder. It used to be a boolean
/// that every production caller set unconditionally, which made the "second GUI may not steal a
/// terminal" refusal dead on the restore path: on the shared default instance two windows
/// restoring the same desktop took every PTY from each other on every reload, and the displaced
/// side was never told. A boolean <c>true</c> is now ignored (treated as absent) rather than
/// rejected, so an older client degrades to the refusal instead of an InvalidParams.
/// </para>
/// <para>
/// A refusal carries <c>data.holderClientId</c>, which is what an informed caller passes back —
/// a legitimate owner reconnecting after a VPN drop knows its own lost bridge's id from
/// <c>health</c> and never needs the round trip.
/// </para>
/// </summary>
internal static class AttachTakeover
{
    /// <summary>Fixed public text for the refusal; the holder id travels in <c>data</c>.</summary>
    public const string RefusedMessage = "Cannot attach: another client holds this session";

    /// <summary>The named holder, or null when absent, empty, or not a string.</summary>
    public static string? Parse(JsonRpcRequest request)
    {
        if (request.GetParam("takeover") is not { } el) return null;
        if (el.ValueKind != JsonValueKind.String) return null;
        var value = el.GetString();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}

using System.Net;
using System.Net.Sockets;

namespace BeagleTerm.Utilities;

/// <summary>
/// What a computer is called — the one rule for the name a person sees for a host.
///
/// <para>
/// The same machine used to be printed as <c>100.69.135.95</c> in a command block, as
/// <c>beagle@100.69.135.95</c> in the status bar and as <c>beagle-inspiron</c> in the fleet panel,
/// because each surface showed whatever address the connection was made with. A computer's name is
/// the one it reports for itself: every daemon answers <c>health</c> and <c>sm.connect</c> with
/// <see cref="Current"/> (<c>hostName</c>), and the GUI turns that, with the connection's config,
/// into the name it sends the page (<c>TransportConfig.ComputerNameFor</c>, <c>computerName</c> on
/// <c>sm:connected</c> / <c>sm:active-list</c>). Identity is untouched: the connection key, the URI
/// and every persisted record stay as they were; this is display only.
/// </para>
/// </summary>
public static class ComputerName
{
    private static readonly Lazy<string> CurrentName = new(Resolve);

    /// <summary>
    /// This computer's name: the DNS host name's first label (<c>beagle-ab</c>, in the case it was
    /// given — <see cref="Environment.MachineName"/> is the upper-cased NetBIOS name on Windows),
    /// else the machine name. Never empty.
    /// </summary>
    public static string Current => CurrentName.Value;

    /// <summary>
    /// A reported host name as a person reads it: trimmed, its domain dropped
    /// (<c>build3.tailnet.ts.net</c> → <c>build3</c>). An address is kept whole — it is not a name
    /// with a domain — and blank, <c>localhost</c> and over-long input are no name at all (null).
    /// </summary>
    public static string? Normalize(string? reported)
    {
        var s = reported?.Trim();
        if (string.IsNullOrEmpty(s) || s.Length > 253) return null;
        if (IsAddress(s)) return s;
        var first = s.Split('.', 2)[0];
        if (first.Length == 0 || first.Length > 63) return null;
        if (string.Equals(first, "localhost", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var c in first)
            if (!(char.IsLetterOrDigit(c) || c is '-' or '_')) return null;
        return first;
    }

    /// <summary>True when <paramref name="host"/> is an IP literal (v4, or v6 bare or bracketed).</summary>
    public static bool IsAddress(string? host)
        // A dot or colon is required: IPAddress.TryParse reads a bare number ("1234") as an address.
        => !string.IsNullOrEmpty(host) && (host.Contains('.') || host.Contains(':'))
           && IPAddress.TryParse(host.Trim('[', ']'), out var ip)
           && ip.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;

    private static string Resolve()
    {
        try
        {
            if (Normalize(Dns.GetHostName()) is { } dns && !IsAddress(dns)) return dns;
        }
        catch (SocketException)
        {
            // No resolver: the machine name below is what this computer calls itself.
        }
        return Normalize(Environment.MachineName) ?? Environment.MachineName;
    }
}

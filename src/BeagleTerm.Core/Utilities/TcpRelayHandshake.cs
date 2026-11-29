using System.Text;

namespace BeagleTerm.Utilities;

/// <summary>
/// The one line <c>workspace-server --tcp-relay &lt;port&gt;</c> writes before it relays: whether it
/// reached the port. It stands in for an SSH <c>direct-tcpip</c> channel on a host whose sshd
/// refuses those (<c>AllowTcpForwarding no</c>) — an exec channel is not affected by that setting —
/// and the line is what lets the GUI tell three things apart that would otherwise all look like an
/// empty response: connected, nothing listening there, and a server too old to have the mode at all
/// (which prints its usage to stderr and closes stdout without a word).
/// </summary>
public static class TcpRelayHandshake
{
    public const string Mode = "--tcp-relay";
    public const string Connected = "beagle-tcp-relay ok";
    public const string FailedPrefix = "beagle-tcp-relay failed: ";

    /// <summary>Bounds the greeting; a relay never writes more before its first newline.</summary>
    public const int MaxLineBytes = 512;

    public static byte[] LineFor(string line) => Encoding.UTF8.GetBytes(line + "\n");

    /// <summary>
    /// Reads the greeting byte by byte, so nothing after it is consumed (that is the relayed
    /// stream). Null on EOF or an over-long line: not a relay that spoke this protocol.
    /// </summary>
    public static async Task<string?> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(64);
        var one = new byte[1];
        while (bytes.Count < MaxLineBytes)
        {
            var n = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (n == 0) return null;
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(bytes.ToArray()).TrimEnd('\r');
            bytes.Add(one[0]);
        }
        return null;
    }
}

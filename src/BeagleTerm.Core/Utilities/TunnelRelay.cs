namespace BeagleTerm.Utilities;

/// <summary>
/// Duplex byte relay with independent half-close. EOF in one direction shuts down only the
/// peer's write side and lets the other direction finish — a client that uploads a request and
/// half-closes must still receive the full response. A fault (not EOF) in either direction
/// cancels both, since the tunnel is then unusable.
/// <para>
/// Shared by both ends of a forward: the GUI pumps a local socket into an SSH channel, and the
/// session server's <c>--tcp-relay</c> pumps its stdio into a loopback socket.
/// </para>
/// </summary>
public static class TunnelRelay
{
    public static async Task RunAsync(
        Stream local, Stream remote,
        Action shutdownLocalWrite, Action shutdownRemoteWrite,
        CancellationToken ct)
    {
        using var fault = CancellationTokenSource.CreateLinkedTokenSource(ct);

        async Task Pump(Stream from, Stream to, Action shutdownToWrite)
        {
            try
            {
                await from.CopyToAsync(to, fault.Token);
                await to.FlushAsync(fault.Token);
                shutdownToWrite(); // directional EOF only
            }
            catch
            {
                fault.Cancel();
                throw;
            }
        }

        var up = Pump(local, remote, shutdownRemoteWrite);
        var down = Pump(remote, local, shutdownLocalWrite);
        await Task.WhenAll(up, down);
    }
}

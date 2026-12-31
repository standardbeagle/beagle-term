using System.Net;
using System.Net.Sockets;

namespace BeagleTerm.App;

/// <summary>
/// Starts an <see cref="HttpListener"/> on this computer's loopback address: on a port the caller names, or on a free one.
/// HttpListener cannot bind port 0, so a free port is looked for first and bound after, and another program can take it in
/// between. Then another one is tried, a bounded number of times.
/// </summary>
internal static class LoopbackListener
{
    /// <summary>How many ports are tried before the last failure is the caller's.</summary>
    internal const int MaxTries = 8;

    /// <summary>A listener that is serving <paramref name="port"/> under each of <paramref name="hosts"/>.</summary>
    /// <exception cref="HttpListenerException">The port could not be bound; nothing is left open.</exception>
    public static HttpListener Start(int port, params string[] hosts)
    {
        var listener = new HttpListener();
        foreach (var host in hosts) listener.Prefixes.Add($"http://{host}:{port}/");
        try
        {
            listener.Start();
            return listener;
        }
        catch
        {
            // Never used again: off Windows a failed Start leaves the listener closed for good. Closing one there can also bind
            // its endpoints once more to remove the prefixes, and fail as Start did; the first failure is the one to report.
            try { listener.Close(); }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
            throw;
        }
    }

    /// <summary>A listener on a free port, and that port.</summary>
    /// <param name="choosePort">Asked again whenever the port it gave turns out to be taken; <see cref="FreePort"/>, but for a test.</param>
    /// <exception cref="HttpListenerException">Each of <see cref="MaxTries"/> ports was taken.</exception>
    public static (HttpListener Listener, int Port) StartOnFreePort(Func<int> choosePort, params string[] hosts)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = choosePort();
            try { return (Start(port, hosts), port); }
            catch (HttpListenerException) when (attempt < MaxTries) { }
        }
    }

    /// <summary>A loopback port that nothing holds at this moment.</summary>
    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}

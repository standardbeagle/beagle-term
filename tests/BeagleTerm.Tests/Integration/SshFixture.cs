using System.Net.Sockets;

namespace BeagleTerm.Tests.Integration;

/// <summary>
/// Shared reachability probe for the Docker SSH fixtures (tests/playwright/fixtures/ssh).
/// Replaces the old `!OperatingSystem.IsWindows()` gate, which assumed Docker-in-WSL with a
/// Windows backend and so skipped on a WSL-native box even when the fixtures were up.
/// A quick TCP connect keeps the skip fast on machines without the fixtures (CI), while
/// letting the tests run wherever the fixture port is actually open.
/// </summary>
internal static class SshFixture
{
    /// <summary>True if the fixture SSH port on 127.0.0.1 accepts a TCP connection quickly.</summary>
    public static bool IsReachable(int port, int timeoutMs = 500)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync("127.0.0.1", port);
            return connect.Wait(timeoutMs) && client.Connected;
        }
        catch
        {
            return false;
        }
    }
}

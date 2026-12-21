using System.Net.Sockets;
using System.Text;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Bidirectional bridge between stdin/stdout and a Unix domain socket.
/// Used in --attach mode to let SSH channels talk to the daemon.
/// </summary>
internal static class StdioBridge
{
    /// <summary>
    /// Connects to the daemon's Unix socket, authenticates using the auth key file,
    /// then copies data bidirectionally between stdin/stdout and the socket.
    /// </summary>
    public static async Task<int> RunAsync(string socketPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(socketPath))
        {
            await Console.Error.WriteLineAsync($"Socket not found: {socketPath}");
            return 1;
        }

        // The relay hands the daemon's key, and then every byte of the session, to whatever listens here: a directory
        // others could have made, or a listener the kernel says is another user's, is refused, and the reason given.
        if (BeagleTerm.Utilities.LocalDaemonProof.WhyNotSafeToConnect(socketPath) is { } unsafeWhy)
        {
            await Console.Error.WriteLineAsync($"Refusing to attach to {socketPath}: {unsafeWhy}");
            return 1;
        }

        // Read the auth key from the key file next to the socket
        var authKeyPath = socketPath + ".key";
        if (!File.Exists(authKeyPath))
        {
            await Console.Error.WriteLineAsync($"Auth key file not found: {authKeyPath}");
            return 1;
        }
        if (!OperatingSystem.IsWindows() && BeagleTerm.Utilities.LocalDaemonProof.WhyNotOwnedEntry(authKeyPath, expectSocket: false) is { } keyWhy)
        {
            await Console.Error.WriteLineAsync($"Refusing to read {authKeyPath}: {keyWhy}");
            return 1;
        }

        var authKey = (await File.ReadAllTextAsync(authKeyPath, cancellationToken)).Trim();
        if (string.IsNullOrEmpty(authKey))
        {
            await Console.Error.WriteLineAsync("Auth key file is empty");
            return 1;
        }

        ServerLog.Log($"Attach bridge connecting to {socketPath}");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
            if (BeagleTerm.Utilities.LocalDaemonProof.WhyNotSamePeer(socket, socketPath) is { } peerWhy)
            {
                await Console.Error.WriteLineAsync($"Refusing to attach to {socketPath}: {peerWhy}");
                return 1;
            }
            ServerLog.Log("Attach bridge connected to daemon");
        }
        catch (SocketException ex)
        {
            await Console.Error.WriteLineAsync($"Failed to connect to daemon: {ex.Message}");
            return 1;
        }
        catch (OperationCanceledException)
        {
            return Stopped("while connecting");
        }

        await using var networkStream = new NetworkStream(socket, ownsSocket: false);

        // Authenticate before starting the bidirectional copy. The daemon can go away in the
        // middle of it — a restart, a live upgrade, a client it refuses and closes — and so can
        // this relay (SIGTERM cancels the token). Every one of those is an ending, not a crash:
        // an exception escaping here leaves Main unhandled, and the runtime abort()s, which a
        // host reads as a crashed program (SIGABRT, "potentially unexpected fatal signal 6").
        bool authenticated;
        try
        {
            authenticated = await AuthenticateAsync(networkStream, authKey, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return Stopped("while authenticating");
        }
        catch (IOException ex)
        {
            // NetworkStream wraps the socket error: ECONNRESET when the daemon closed with our
            // auth request still unread, EPIPE when it was gone before we wrote it.
            ServerLog.Log($"Attach bridge: daemon connection lost during authentication: {ex.InnerException?.Message ?? ex.Message}");
            await Console.Error.WriteLineAsync("Daemon closed the connection during authentication");
            return 1;
        }

        if (!authenticated)
        {
            await Console.Error.WriteLineAsync("Authentication with daemon failed");
            return 1;
        }
        ServerLog.Log("Attach bridge authenticated");

        var stdinStream = Console.OpenStandardInput();
        var stdoutStream = Console.OpenStandardOutput();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var stdinToSocket = CopyAsync(stdinStream, networkStream, cts, "stdin->socket");
        var socketToStdout = CopyAsync(networkStream, stdoutStream, cts, "socket->stdout");

        // Wait for either direction to finish (EOF or error), then cancel the other
        var completed = await Task.WhenAny(stdinToSocket, socketToStdout);
        ServerLog.Log($"Bridge direction completed: {(completed == stdinToSocket ? "stdin->socket" : "socket->stdout")}");
        await cts.CancelAsync();

        // Let both settle
        await Task.WhenAll(
            stdinToSocket.ContinueWith(_ => { }, TaskScheduler.Default),
            socketToStdout.ContinueWith(_ => { }, TaskScheduler.Default));

        return 0;
    }

    /// <summary>The relay was told to stop (SIGTERM / SIGINT) before the bridge was up.</summary>
    private static int Stopped(string phase)
    {
        ServerLog.Log($"Attach bridge stopped {phase}");
        return 1;
    }

    /// <summary>
    /// Sends an auth request over the socket and validates the response.
    /// Reads the response byte-by-byte to avoid StreamReader buffering stealing
    /// bytes that belong to the subsequent bidirectional copy.
    /// </summary>
    private static async Task<bool> AuthenticateAsync(NetworkStream stream, string authKey,
        CancellationToken cancellationToken)
    {
        var authRequest = JsonRpcProtocol.SerializeRequest(1, "auth", new { key = authKey });
        var requestBytes = Encoding.UTF8.GetBytes(authRequest + "\n");
        await stream.WriteAsync(requestBytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);

        // Read response line byte-by-byte (avoids StreamReader buffering)
        var responseBytes = new List<byte>(256);
        var buf = new byte[1];
        while (true)
        {
            var n = await stream.ReadAsync(buf.AsMemory(0, 1), cancellationToken);
            if (n == 0)
                return false; // EOF before complete response

            if (buf[0] == (byte)'\n')
                break;

            responseBytes.Add(buf[0]);
        }

        var responseLine = Encoding.UTF8.GetString(responseBytes.ToArray()).TrimEnd('\r');
        var response = JsonRpcProtocol.TryParseResponse(responseLine);
        return response is not null && !response.IsError;
    }

    private static async Task CopyAsync(Stream source, Stream destination,
        CancellationTokenSource cts, string direction)
    {
        var buffer = new byte[8192];
        long totalBytes = 0;
        int chunks = 0;

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var bytesRead = await source.ReadAsync(buffer, cts.Token);
                if (bytesRead == 0)
                {
                    ServerLog.Log($"Bridge {direction} EOF after {totalBytes} bytes, {chunks} chunks");
                    break;
                }

                totalBytes += bytesRead;
                chunks++;

                if (chunks == 1)
                    ServerLog.Log($"Bridge {direction} first data: {bytesRead} bytes");

                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cts.Token);
                await destination.FlushAsync(cts.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when the other direction closes
        }
        catch (IOException)
        {
            // Stream closed — normal for stdin EOF or socket disconnect
        }
        catch (ObjectDisposedException)
        {
            // Stream already disposed
        }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BeagleTerm.Tests.Helpers;

/// <summary>
/// A real OpenSSH server for one test: run as the current user on a loopback port, with its own host
/// key and one accepted login key, everything in a directory of the test's. It reads no file under
/// <c>~/.ssh</c> or <c>/etc/ssh</c>. <see cref="TryStart"/> is null where OpenSSH's server is not installed.
/// </summary>
public sealed class LocalSshd : IDisposable
{
    private const string Sshd = "/usr/sbin/sshd";
    private const string SshKeygen = "/usr/bin/ssh-keygen";
    private readonly Process _process;
    private readonly StringBuilder _log = new();

    private LocalSshd(Process process, int port, string loginKey)
    {
        _process = process;
        Port = port;
        LoginKey = loginKey;
        process.ErrorDataReceived += (_, e) => { lock (_log) _log.AppendLine(e.Data); };
        process.BeginErrorReadLine();
    }

    public int Port { get; }

    /// <summary>The private key the server accepts for the current user.</summary>
    public string LoginKey { get; }

    public string Log { get { lock (_log) return _log.ToString(); } }

    public static async Task<LocalSshd?> TryStart(string directory, string passphrase = "")
    {
        if (OperatingSystem.IsWindows() || !File.Exists(Sshd) || !File.Exists(SshKeygen)) return null;
        var hostKey = Path.Combine(directory, "host_key");
        var loginKey = Path.Combine(directory, "login_key");
        await Keygen(hostKey, "");
        await Keygen(loginKey, passphrase);
        var config = Path.Combine(directory, "sshd_config");

        // The port is free when asked for and another process's a moment later: try again then.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var port = FreePort();
            await File.WriteAllTextAsync(config, $"""
                ListenAddress 127.0.0.1
                Port {port}
                HostKey {hostKey}
                AuthorizedKeysFile {loginKey}.pub
                PidFile none
                StrictModes no
                UsePAM no
                PasswordAuthentication no
                KbdInteractiveAuthentication no
                AllowTcpForwarding yes

                """);
            var process = Process.Start(new ProcessStartInfo(Sshd, ["-D", "-e", "-f", config])
                { WorkingDirectory = directory, RedirectStandardError = true, RedirectStandardInput = true })!;
            var server = new LocalSshd(process, port, loginKey);
            if (await server.Listens()) return server;
            var log = server.Log;
            server.Dispose();
            if (!log.Contains("Address already in use", StringComparison.Ordinal))
                throw new InvalidOperationException($"sshd did not start: {log}");
        }
        throw new InvalidOperationException("no free port for sshd");
    }

    private async Task<bool> Listens()
    {
        using var hang = TestTimeouts.HangToken();
        while (!_process.HasExited)
        {
            if (Log.Contains("Server listening on 127.0.0.1", StringComparison.Ordinal)) return true;
            await Task.Delay(10, hang.Token);
        }
        return false;
    }

    private static async Task Keygen(string path, string passphrase)
    {
        using var hang = TestTimeouts.HangToken();
        using var keygen = Process.Start(new ProcessStartInfo(SshKeygen, ["-q", "-t", "ed25519", "-N", passphrase, "-C", "test", "-f", path])
            { WorkingDirectory = Path.GetDirectoryName(path)! })!;
        await keygen.WaitForExitAsync(hang.Token);
        if (keygen.ExitCode != 0) throw new InvalidOperationException($"ssh-keygen exited with {keygen.ExitCode}");
    }

    private static int FreePort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }

    public void Dispose()
    {
        try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
        _process.Dispose();
    }
}

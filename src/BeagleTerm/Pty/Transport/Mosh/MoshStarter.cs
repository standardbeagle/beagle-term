using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BeagleTerm.App;
using BeagleTerm.Mosh;
using BeagleTerm.Utilities;
using Tmds.Ssh;

namespace BeagleTerm.Pty.Transport.Mosh;

/// <summary>
/// Starts a stock <c>mosh-server</c> on a host over SSH, with the sign-in every SSH connection of BeagleTerm has
/// (<see cref="SshClientDialer"/>), and returns where it listens and its key. Nothing else is done there, and the SSH connection is
/// closed again. What the host answers holds the key: it is read as bytes, wiped, and never logged.
/// </summary>
internal static class MoshStarter
{
    /// <summary>From the sign-in to the server's answer. It is a program start.</summary>
    internal static readonly TimeSpan StartWithin = TimeSpan.FromSeconds(20);

    /// <summary>Failed as a connect fails: <see cref="ConnectionFailedException"/>, with what the host needs where that is known.</summary>
    /// <param name="line">What to run there; null for the user's shell.</param>
    public static async Task<MoshStart> StartAsync(MoshTransportConfig config, string? line, IProgress<ConnectionProgress>? progress, CancellationToken ct)
    {
        var host = config.HostLabel;
        var phase = "ssh:auth";
        using var dialer = new SshClientDialer(config, WorkspaceConnection.SshAuthTimeoutMs, WorkspaceConnection.ResolveTcpConnectTimeoutMs());
        try
        {
            var asked = new CredentialHost(config.ConnectionKey, host);
            dialer.AskThrough(null, SshPtyTransport.DefaultPasswordProviderFor?.Invoke(asked), CredentialPrompter.DefaultPromptTimeoutMs,
                WorkspaceConnectionManager.Default.QuestionProviderFor?.Invoke(asked));
            using var signIn = CancellationTokenSource.CreateLinkedTokenSource(ct, dialer.MachineClock.Token);
            progress?.Report(new ConnectionProgress("ssh:auth", "Resolving SSH keys..."));
            using var client = await dialer.CreateClientAsync(signIn.Token).ConfigureAwait(false);
            phase = "ssh:connect";
            progress?.Report(new ConnectionProgress("ssh:connect", $"Connecting to {host}..."));
            await dialer.ConnectAsync(client, host, signIn.Token).ConfigureAwait(false);
            await dialer.KeepLoginPasswordAsync(ct).ConfigureAwait(false);

            phase = "mosh:start";
            progress?.Report(new ConnectionProgress("mosh:start", $"Starting mosh-server on {host}..."));
            using var start = CancellationTokenSource.CreateLinkedTokenSource(ct);
            start.CancelAfter(StartWithin);
            try { return await RunServerAsync(client, config, line, start.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw TimedOut(phase, host, StartWithin); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && dialer.MachineClock.IsExpired)
        {
            throw TimedOut(phase, host, dialer.MachineClock.Budget);
        }
        catch (Exception ex) when (WorkspaceConnection.WrapWithPhaseContext(ex, phase, out var wrapped, host, dialer.HostKeyGate.RefusalHint()))
        {
            DiagnosticLog.Log($"[MoshStarter] {config.ConnectionKey} failed during {phase}: {ex.GetType().Name}");
            throw wrapped;
        }
    }

    private static ConnectionFailedException TimedOut(string phase, string host, TimeSpan budget) =>
        new(ConnectionFailureReason.Timeout, detail: $"{phase} took longer than {budget.TotalSeconds:0} s", stage: phase, host: host);

    private static async Task<MoshStart> RunServerAsync(SshClient client, MoshTransportConfig config, string? line, CancellationToken ct)
    {
        using var process = await client.ExecuteAsync(WorkspaceConnection.WrapForLoginShell(MoshServerLaunch.Script(line)), ct).ConfigureAwait(false);
        await using var output = process.ReadAsStream(StderrHandler.Ignore);
        var answer = GC.AllocateArray<byte>(MoshServerLaunch.MaxAnswer, pinned: true);
        try
        {
            var length = 0;
            while (length < answer.Length && !MoshServerLaunch.IsComplete(answer.AsSpan(0, length)))
            {
                var n = await output.ReadAsync(answer.AsMemory(length), ct).ConfigureAwait(false);
                if (n == 0) break;
                length += n;
            }
            var (endpoint, problem) = MoshServerLaunch.Read(answer.AsSpan(0, length), config.SshUri);
            using (endpoint)
            {
                if (problem is not null)
                    throw ConnectionFailedException.HostSetupNeeded(problem, problem.Reason, "mosh:start", config.HostLabel);
                if (endpoint is null)
                    throw new ConnectionFailedException(ConnectionFailureReason.BootstrapFailed,
                        detail: $"mosh-server gave no address ({length} bytes of other output)", stage: "mosh:start", host: config.HostLabel,
                        hint: "mosh-server did not start. Run `mosh-server new` there to see what it says.");
                var hosts = await AddressesAsync(config, endpoint, ct).ConfigureAwait(false);
                var key = GC.AllocateArray<byte>(endpoint.Key.Length, pinned: true);
                endpoint.Key.CopyTo(key, 0);
                return new MoshStart(hosts, key);
            }
        }
        finally { CryptographicOperations.ZeroMemory(answer); }
    }

    /// <summary>
    /// Where to look for the server: every address the host's name has here, and the one the host itself says SSH came in at,
    /// which is the only good one behind a jump host. A sealed answer decides between them.
    /// </summary>
    internal static async Task<IReadOnlyList<IPEndPoint>> AddressesAsync(MoshTransportConfig config, MoshServerEndpoint endpoint, CancellationToken ct)
    {
        var addresses = new List<IPAddress>();
        try { addresses.AddRange(await Dns.GetHostAddressesAsync(config.Hostname, ct).ConfigureAwait(false)); }
        catch (SocketException) { } // a name that only the jump host knows
        // The host's word. Its loopback is this computer only when the name leads here too.
        if (endpoint.AddressThere is { } there && (!IPAddress.IsLoopback(there) || addresses.Any(IPAddress.IsLoopback))) addresses.Add(there);
        var hosts = addresses.Where(MoshStart.IsHost).Select(a => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).Distinct().Take(MoshStart.MaxAddresses)
            .Select(a => new IPEndPoint(a, endpoint.Port)).ToArray();
        return hosts.Length > 0 ? hosts : throw new ConnectionFailedException(ConnectionFailureReason.HostNotFound,
            detail: "no address for the UDP connection", stage: "mosh:start", host: config.HostLabel);
    }

    /// <summary>A program and its arguments as one line for the shell over there, begun in <paramref name="folder"/>.</summary>
    internal static string? LineOf(string? command, IReadOnlyList<string>? args, string? folder)
    {
        if (string.IsNullOrEmpty(command)) return folder is null ? null : $"cd {PosixShell.DirectoryExpression(folder)} && exec \"${{SHELL:-/bin/sh}}\" -l";
        // `sh -c <line>`: what a typed line becomes (SessionManagerInstance.RouteOverMosh). The user's own shell reads it.
        var line = command == "sh" && args is ["-c", var typed] ? typed : string.Join(' ', (args ?? []).Prepend(command).Select(PosixShell.Quote));
        return folder is null ? line : $"cd {PosixShell.DirectoryExpression(folder)} && {line}";
    }
}

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.SessionServer;

/// <summary>
/// EXPERIMENTAL, off by default: pushes an agent's mail into the agent's own inbox socket, so an agent sitting
/// at its prompt sees it without anything being typed into its terminal (docs/guides/deliver-to-agent.md).
///
/// <para>
/// <b>Why it is off.</b> Claude Code documents that each session has an inbox socket, exports its path to hooks as
/// <c>CLAUDE_CODE_MESSAGING_SOCKET</c>, and documents the optional first <c>auth</c> line. It does NOT document the
/// message framing after that; this writes the one its own built-in help shows
/// (<c>{"type":"user","message":{"role":"user","content":…}}</c>). An undocumented framing can change in any release,
/// and messaging is behind Claude Code's own feature gate, so this runs only with <c>BEAGLE_CC_SOCKET=on</c> and
/// never in place of the supported route: the mailbox and the plugin's hooks still deliver whatever this does not.
/// The daemon is not the session's own child, so the session applies its inbound policy to these messages
/// (<c>crossSessionInbound</c>: they may be held for the user rather than shown).
/// </para>
/// <para>
/// <b>Only into the terminal's own agent.</b> The socket is registered by a hook running under the agent, with that
/// terminal's token (<c>msg.registerInbox</c>), and on every connect the listening process is checked through
/// <c>SO_PEERCRED</c>: same uid as the daemon, and a process in that terminal's tree. A path to anyone else's socket
/// is refused, so a registration cannot point the daemon at a stranger's inbox.
/// </para>
/// <para>
/// <b>At least once.</b> A message is acked (<c>via: socket</c>) only after the frame was written; any failure leaves
/// it in the mailbox for the hooks, drops the registration, and rings the idle ping as an unregistered agent's
/// mail would.
/// </para>
/// </summary>
internal sealed class AgentInboxPush
{
    internal const string EnvVar = "BEAGLE_CC_SOCKET";
    internal const int MaxSocketPathBytes = 107;
    internal static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(5);

    private readonly MessageRpcHandler _messages;
    private readonly ConcurrentDictionary<string, Entry> _byProcess = new(StringComparer.Ordinal);

    private sealed record Entry(string Socket, SemaphoreSlim Gate);

    public AgentInboxPush(MessageRpcHandler messages) => _messages = messages;

    /// <summary>From <see cref="EnvVar"/>: on/1/true/yes. Test seam.</summary>
    internal bool Enabled { get; set; } = IsOn(Environment.GetEnvironmentVariable(EnvVar));

    internal static bool IsOn(string? setting) => setting?.Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes";

    public bool IsRegistered(string processId) => Enabled && _byProcess.ContainsKey(processId);

    /// <summary>
    /// Registers <paramref name="socket"/> as <paramref name="peer"/>'s agent inbox: <c>registered</c>, or why not
    /// (<c>disabled</c>, <c>unsupported</c>, <c>bad-path</c>, <c>unreachable</c>, <c>not-this-terminal</c>).
    /// </summary>
    public async Task<string> RegisterAsync(MessageRpcHandler.Peer peer, string? socket, CancellationToken ct)
    {
        if (!Enabled) return "disabled";
        if (!OperatingSystem.IsLinux()) return "unsupported";
        if (!IsUsablePath(socket)) return "bad-path";
        var check = await ConnectCheckedAsync(peer, socket!, ct);
        if (check.Socket is null) return check.Outcome;
        check.Socket.Dispose();
        _byProcess[peer.Id] = new Entry(socket!, new SemaphoreSlim(1, 1));
        ServerLog.Log($"msg.inbox: {peer.Address} registered its agent inbox");
        // Mail that arrived before the agent started.
        if (_messages.Mailboxes.Count(peer.Address) > 0) _ = PushAsync(peer, pingOnFailure: true);
        return "registered";
    }

    internal static bool IsUsablePath(string? path) =>
        path is { Length: > 0 } p && p[0] == '/' && p.EndsWith(".sock", StringComparison.Ordinal)
        && Encoding.UTF8.GetByteCount(p) <= MaxSocketPathBytes && !p.Any(char.IsControl) && !p.Contains("/../");

    /// <summary>
    /// Pushes what <paramref name="peer"/>'s mailbox holds into its registered inbox, framed for an agent
    /// (<see cref="AgentMessageFraming"/>), and acks what was written. False when nothing was pushed.
    /// </summary>
    public async Task<bool> PushAsync(MessageRpcHandler.Peer peer, bool pingOnFailure)
    {
        if (!Enabled || !_byProcess.TryGetValue(peer.Id, out var entry)) return false;
        await entry.Gate.WaitAsync();
        try
        {
            var waiting = await _messages.Mailboxes.ReceiveAsync(peer.Address, MessageRpcHandler.MaxRecvMax, peek: true,
                TimeSpan.Zero, CancellationToken.None);
            if (waiting.Count == 0) return false;
            var (shown, text) = AgentMessageFraming.Render(waiting);
            using var cts = new CancellationTokenSource(IoTimeout);
            var check = await ConnectCheckedAsync(peer, entry.Socket, cts.Token);
            if (check.Socket is null) throw new IOException(check.Outcome);
            using (var sock = check.Socket)
            {
                var frame = JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content = text } }) + "\n";
                await sock.SendAsync(Encoding.UTF8.GetBytes(frame), SocketFlags.None, cts.Token);
                sock.Shutdown(SocketShutdown.Send);
            }
            var acked = _messages.Mailboxes.Ack(peer.Address, shown.Select(m => m.Id).ToHashSet(StringComparer.Ordinal), "socket");
            ServerLog.Log($"msg.inbox: pushed {acked} message(s) to {peer.Address}'s agent inbox");
            return true;
        }
        catch (Exception ex)
        {
            _byProcess.TryRemove(peer.Id, out _);
            ServerLog.Log($"msg.inbox: push to {peer.Address} failed ({ex.GetType().Name}: {ex.Message}); unregistered, the hooks deliver it");
            if (pingOnFailure) _ = _messages.Ping.Trigger(peer, "arrived");
            return false;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    public void Forget(string processId) => _byProcess.TryRemove(processId, out _);

    private async Task<(Socket? Socket, string Outcome)> ConnectCheckedAsync(MessageRpcHandler.Peer peer, string path,
        CancellationToken ct)
    {
        var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(IoTimeout);
            await sock.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token);
        }
        catch (Exception)
        {
            sock.Dispose();
            return (null, "unreachable");
        }
        if (!PeerCredentials(sock, out var listenerPid, out var listenerUid) || listenerUid != geteuid()
            || peer.Process.Model.Pid is not { } terminalPid || !InTree(listenerPid, terminalPid))
        {
            sock.Dispose();
            return (null, "not-this-terminal");
        }
        return (sock, "ok");
    }

    /// <summary>Whether <paramref name="pid"/> is <paramref name="ancestor"/> or one of its descendants (bounded walk).</summary>
    private bool InTree(int pid, int ancestor)
    {
        if (pid == ancestor) return true;
        var parent = new Dictionary<int, int>();
        foreach (var p in _messages.ProcessSnapshot()) parent.TryAdd(p.Pid, p.ParentPid);
        for (var hop = 0; hop < 64 && parent.TryGetValue(pid, out var up) && up > 0 && up != pid; hop++)
        {
            if (up == ancestor) return true;
            pid = up;
        }
        return false;
    }

    private const int SolSocket = 1;
    private const int SoPeerCred = 17;

    /// <summary><c>SO_PEERCRED</c>: the pid and uid of the process listening on the other end (Linux).</summary>
    internal static bool PeerCredentials(Socket sock, out int pid, out uint uid)
    {
        pid = 0;
        uid = uint.MaxValue;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var cred = new byte[12];
            if (sock.GetRawSocketOption(SolSocket, SoPeerCred, cred) < 12) return false;
            pid = BinaryPrimitives.ReadInt32LittleEndian(cred.AsSpan(0, 4));
            uid = BinaryPrimitives.ReadUInt32LittleEndian(cred.AsSpan(4, 4));
            return pid > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [DllImport("libc")]
    private static extern uint geteuid();
}

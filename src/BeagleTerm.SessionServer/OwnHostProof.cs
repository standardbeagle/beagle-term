using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using BeagleTerm.Layout;
using BeagleTerm.Store;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Whether a desktop's record is of THIS host, when nothing of it is live here: the question
/// <see cref="DesktopWorkStop"/> has to answer before it may call the work gone. A desktop closed before
/// its daemon was replaced carries an earlier daemon's instance id and the URI a window reached this host
/// by, and the daemon could match neither, so no CLI or agent could ever shut it down.
///
/// <para>
/// A wrong yes forgets another host's work, so each of these is evidence and nothing is inferred:
/// </para>
/// <list type="bullet">
/// <item><b>An instance id of this daemon's own line</b> — its own, one it was adopted from, or one this
/// data directory's daemons wrote down when they started (<see cref="RecordInstance"/>).</item>
/// <item><b>A transcript kept here under the record's own key</b>: the shell, chat or process ran under a
/// daemon of this data directory, which is what wrote it.</item>
/// <item><b>The address of a real interface of this host</b>, as this daemon's user, on ssh's own port. A host
/// NAME is never matched: a name means whatever the computer that wrote it resolves it to. Nor is another port
/// (a container or a forward answers there), a loopback or link-local address, or a virtual bridge's, which
/// many hosts share. Only for a remote daemon outside WSL: a window on this computer, and a WSL distro that shares
/// its computer's address, are not what answers ssh at that address.</item>
/// </list>
/// Anything else is unproven, and a window that can reach the recorded host is asked instead.
/// </summary>
internal sealed class OwnHostProof
{
    private const int MaxInstances = 512;

    /// <summary>The ledger's file in the daemon's data directory, beside <c>desktops.db</c>.</summary>
    internal const string LedgerFile = "daemon-instances.json";

    /// <summary>Whether ssh to this machine's own address reaches this daemon's kind of host.</summary>
    internal static bool AnswersSshHere(bool localMode)
    {
        if (localMode || OperatingSystem.IsWindows()) return false;
        try { return !File.ReadAllText("/proc/sys/kernel/osrelease").Contains("microsoft", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return !OperatingSystem.IsLinux(); }
    }

    private readonly HashSet<string> _instances = new(StringComparer.Ordinal);
    private readonly TranscriptStore? _transcripts;

    /// <summary>This host's own addresses, or none when it cannot vouch for them. Test seam.</summary>
    internal Func<IReadOnlyCollection<IPAddress>> Addresses { get; init; } = RealInterfaceAddresses;
    internal string UserName { get; init; } = Environment.UserName;
    private readonly bool _byAddress;

    /// <param name="ledgerPath">Where this data directory's daemons write their instance ids; null keeps none.</param>
    /// <param name="byAddress">Whether ssh to one of this host's addresses lands on this daemon (a remote daemon, not in WSL).</param>
    public OwnHostProof(string? ledgerPath, TranscriptStore? transcripts, bool byAddress)
    {
        _transcripts = transcripts;
        _byAddress = byAddress;
        if (ledgerPath is not null) RecordInstance(ledgerPath);
    }

    /// <summary>Reads the ids written before and adds this daemon's. A ledger that cannot be used proves nothing, and stops nothing.</summary>
    private void RecordInstance(string path)
    {
        List<string> ids = [];
        try
        {
            if (File.Exists(path)) ids = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            ServerLog.Log($"daemon instance ledger not read: {ex.GetType().Name}");
        }
        foreach (var id in ids) if (!string.IsNullOrEmpty(id)) _instances.Add(id);
        if (_instances.Contains(SessionServer.InstanceId)) return;
        try
        {
            AtomicFile.WriteAllTextAsync(path, JsonSerializer.Serialize(ids.Append(SessionServer.InstanceId).TakeLast(MaxInstances)))
                .GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"daemon instance ledger not written: {ex.GetType().Name}");
        }
    }

    public bool IsOwnInstance(string? id) => !string.IsNullOrEmpty(id)
        && (id == SessionServer.InstanceId || SessionServer.PredecessorInstanceIds.Contains(id) || _instances.Contains(id));

    /// <summary>A shell or terminal tile.</summary>
    public bool Proves(ProcessSnapshot p) =>
        IsOwnInstance(p.DaemonInstanceId)
        || _transcripts?.Exists(ConsoleProcess.TranscriptKind, SessionManagerRegistry.IndexKeyFor(DesktopStopNames.ShellKey(p), null)) == true
        || IsOwnAddress(p.SourceUri);

    /// <summary>An inline terminal or a chat.</summary>
    public bool Proves(AttachmentSnapshot a, ProcessSnapshot? holder) =>
        IsOwnInstance(a.DaemonInstanceId)
        || KeptChat(a.Kind == DesktopAttachmentKinds.Acp ? ChatRecord.AcpKind : ChatRecord.ClaudeKind, a.Id)
        || IsOwnAddress(a.SourceUri)
        // No host of its own recorded: it ran where its tab ran.
        || (holder is not null && a.SourceKind is null && a.SourceUri is null && Proves(holder));

    private bool KeptChat(string kind, string chatId) => _transcripts is { } store && new ChatRecord(store, kind, chatId).Exists;

    internal bool IsOwnAddress(string? uri)
    {
        if (!_byAddress || uri is null || !Uri.TryCreate(uri, UriKind.Absolute, out var u)) return false;
        if (u.Scheme is not "workspace" || u.Port is not (-1 or 22)) return false;
        // No user in the URI means the ssh config of whoever wrote it decided: not something this host knows.
        if (u.UserInfo.Length == 0 || u.UserInfo != UserName) return false;
        return IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) && Addresses().Contains(ip);
    }

    private static readonly string[] VirtualInterfaces =
        ["docker", "br-", "virbr", "veth", "cni", "flannel", "lxc", "lxd", "incus", "podman", "vmnet", "vboxnet", "kube", "cali"];

    private static IReadOnlyCollection<IPAddress> RealInterfaceAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus is OperationalStatus.Up or OperationalStatus.Unknown
                    && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
                    && !VirtualInterfaces.Any(v => n.Name.StartsWith(v, StringComparison.OrdinalIgnoreCase)))
                .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
                .Where(a => !IPAddress.IsLoopback(a) && !a.IsIPv6LinkLocal
                    && !(a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes() is [169, 254, ..]))
                .ToHashSet();
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            ServerLog.Log($"own addresses not read: {ex.GetType().Name}");
            return [];
        }
    }
}

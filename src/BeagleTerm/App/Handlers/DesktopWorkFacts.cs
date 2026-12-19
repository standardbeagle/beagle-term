using BeagleTerm.Layout;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// One thing a desktop records as running: a terminal (a shell, a program in a tile or inline) or an agent
/// chat, and the host it was recorded on (null when the record names none this window can work out).
/// </summary>
internal sealed record DesktopWorkRecord(string Id, string Kind, TransportConfig? Host)
{
    public const string Terminal = "terminal";
    public const string Chat = "chat";
}

/// <summary>
/// What shutting a desktop down would end, read from its record — the facts the window's question is made of
/// (<c>desktop:shutdownPreview</c>), and how a failed stop names what it could not end. It decides nothing:
/// what is ended is the daemon's (<c>DesktopWorkStop</c>) and <see cref="DesktopShutdown"/>'s.
/// </summary>
internal static class DesktopWorkFacts
{
    public static IReadOnlyList<DesktopWorkRecord> Of(DesktopSnapshot desktop)
    {
        var records = new List<DesktopWorkRecord>();
        foreach (var p in desktop.Processes)
        {
            // A browser or viewer tile is a view; a program that already exited runs nothing.
            if (DesktopStopNames.IsWindowView(p) || p.State == "exited") continue;
            records.Add(new(p.Id, DesktopWorkRecord.Terminal, HostOf(p.SourceKind, p.SourceUri)));
        }
        foreach (var a in desktop.Attachments ?? [])
        {
            // A Copilot SDK chat (legacy) runs nowhere any more.
            if (!DesktopAttachmentKinds.IsSession(a.Kind) || a.Kind == DesktopAttachmentKinds.Copilot) continue;
            var holder = desktop.Processes.FirstOrDefault(p => p.Id == a.OwnerProcessId);
            var host = a.SourceKind is not null || a.SourceUri is not null ? HostOf(a.SourceKind, a.SourceUri)
                : holder is not null ? HostOf(holder.SourceKind, holder.SourceUri) : null;
            records.Add(new(a.Id, KindOf(a.Kind), host));
        }
        return records;
    }

    /// <summary>The user's word for a process type or an attachment kind.</summary>
    public static string KindOf(string kind) =>
        kind is DesktopAttachmentKinds.Acp or DesktopAttachmentKinds.Claude ? DesktopWorkRecord.Chat : DesktopWorkRecord.Terminal;

    /// <summary>How the window knows a host: the connection key its state is reported under, and its label.</summary>
    public static object? WireHost(TransportConfig? config) =>
        config is null ? null : new { key = config.ConnectionKey ?? config.Uri ?? config.Kind, label = config.HostLabel };

    private static TransportConfig? HostOf(string? kind, string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return kind is null or "local" ? new LocalTransportConfig() : null;
        try { return TransportConfig.Parse(uri); }
        catch (Exception) { return null; }
    }
}

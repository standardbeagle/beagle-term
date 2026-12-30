using System.Text.Json;
using BeagleTerm.Store;

namespace BeagleTerm.Layout;

/// <summary>What a console op answered, and the desktop whose rows it changed (announced as <c>desktop.changed</c>).</summary>
public sealed record ConsoleOpResult(string? DesktopId, object Result, bool ChangedRows);

/// <summary>
/// The CLI's ops as one table, parsed and bounded once, so the daemon (<c>desktop.*</c>) and the GUI's own layout
/// (no daemon) answer them with the same code. Each name is both the daemon method (<c>desktop.{op}</c>) and the
/// window message (<c>desktop:{op}</c>): imperative, in the existing <c>desktop</c> domain. An accepted command is
/// named by <c>acceptId</c>, minted once by the window per Enter — never by the request's correlation id, which a
/// retry does not keep.
/// </summary>
public static class ConsoleOps
{
    public const string Ensure = "ensureConsole";
    public const string AddMachineShell = "addMachineShell";
    public const string CloseMachineShell = "closeMachineShell";
    public const string SetTarget = "setConsoleTarget";
    public const string FoldIntoCli = "foldIntoCli";
    public const string ForgetSpare = "forgetSpareShell";
    public const string Accept = "consoleAccept";
    public const string Claim = "consoleClaim";
    public const string Read = "consoleRead";
    public const string RecordMove = "recordConsoleMove";
    public const string EndMove = "endConsoleMove";
    public const string ForgetMove = "forgetConsoleMove";

    public static readonly IReadOnlyList<string> All =
        [Ensure, AddMachineShell, CloseMachineShell, SetTarget, FoldIntoCli, ForgetSpare, Accept, Claim, Read, RecordMove, EndMove, ForgetMove];

    /// <summary>Ops that change the console's rows (machines, target, a shell row), as opposed to its queue or trail.</summary>
    private static bool ChangesRows(string op) => op is Ensure or AddMachineShell or CloseMachineShell or SetTarget or FoldIntoCli or ForgetSpare;

    private const int MaxIdChars = 128;
    private const int MaxHostKeyChars = 512;
    private const int MaxNameChars = 256;
    private const int MaxFieldChars = 4096;

    /// <summary>Runs <paramref name="op"/> against <paramref name="layout"/>. Throws <see cref="ConsoleOpException"/> on any refusal.</summary>
    public static ConsoleOpResult Invoke(LayoutService layout, string op, JsonElement p)
    {
        if (p.ValueKind != JsonValueKind.Object) throw Bad("Invalid parameters");
        var result = op switch
        {
            Ensure => DoEnsure(layout, p),
            AddMachineShell => DoAdd(layout, p),
            CloseMachineShell => DoClose(layout, p),
            SetTarget => DoTarget(layout, p),
            FoldIntoCli => DoFold(layout, p),
            ForgetSpare => DoForgetSpare(layout, p),
            Accept => DoAccept(layout, p),
            Claim => DoClaim(layout, p),
            Read => DoRead(layout, p),
            RecordMove => DoRecordMove(layout, p),
            EndMove => new ConsoleOpResult(null, new { move = layout.EndConsoleMove(Id(p, "daemonProcessId"), Word(p, "how") ?? "exited") }, false),
            ForgetMove => new ConsoleOpResult(null, new { forgotten = layout.ForgetConsoleMove(Id(p, "daemonProcessId")) }, false),
            _ => throw Bad("Unknown console op"),
        };
        return result with { ChangedRows = ChangesRows(op) };
    }

    private static ConsoleOpResult DoEnsure(LayoutService layout, JsonElement p)
    {
        var (desktopId, settings) = layout.EnsureConsole(Id(p, "consoleId"), HostKey(p, "homeHostKey"), Word(p, "shell"));
        return new(desktopId, new { console = settings }, true);
    }

    private static ConsoleOpResult DoAdd(LayoutService layout, JsonElement p)
    {
        var consoleId = Id(p, "consoleId");
        var hostKey = HostKey(p, "hostKey");
        if (!p.TryGetProperty("process", out var proc) || proc.ValueKind != JsonValueKind.Object) throw Bad("Invalid 'process'");
        var shell = new DesktopProcess
        {
            Id = Id(proc, "id"),
            DesktopId = "",
            Name = Text(proc, "name", MaxNameChars) ?? "shell",
            Type = CliRoles.ConsoleType,
            SourceKind = Text(proc, "sourceKind", MaxNameChars),
            SourceUri = Text(proc, "sourceUri", MaxFieldChars),
            Cwd = Text(proc, "cwd", MaxFieldChars),
            SessionKey = Text(proc, "sessionKey", MaxFieldChars),
            CreatedAt = DateTime.UtcNow,
        };
        var target = !(p.TryGetProperty("target", out var t) && t.ValueKind == JsonValueKind.False);
        var (desktopId, host, created, settings) = layout.AddMachineShell(consoleId, HostKey(p, "homeHostKey"), hostKey, shell, target);
        return new(desktopId, new { host, created, console = settings }, true);
    }

    private static ConsoleOpResult DoClose(LayoutService layout, JsonElement p)
    {
        var (desktopId, removed, cancelled, settings) = layout.CloseMachineShell(Id(p, "consoleId"), HostKey(p, "hostKey"));
        return new(desktopId, new
        {
            removed = removed is null ? null : new { id = removed.Id, sessionKey = removed.SessionKey, sourceKind = removed.SourceKind, sourceUri = removed.SourceUri },
            cancelled,
            console = settings,
        }, true);
    }

    private static ConsoleOpResult DoTarget(LayoutService layout, JsonElement p)
    {
        var hostKey = p.TryGetProperty("hostKey", out var h) && h.ValueKind == JsonValueKind.String ? HostKey(p, "hostKey") : null;
        // Present when the caller acts on what it last saw (a failed connect): it must not undo a newer choice.
        var ifTarget = p.TryGetProperty("ifTarget", out var t) && t.ValueKind == JsonValueKind.String ? HostKey(p, "ifTarget") : null;
        var (desktopId, settings) = layout.SetConsoleTarget(Id(p, "consoleId"), HostKey(p, "homeHostKey"), hostKey, Word(p, "shell"), ifTarget);
        return new(desktopId, new { console = settings }, true);
    }

    private static ConsoleOpResult DoFold(LayoutService layout, JsonElement p)
    {
        var (desktopId, host, settings) = layout.FoldIntoCli(Id(p, "processId"), HostKey(p, "homeHostKey"), HostKey(p, "hostKey"));
        return new(desktopId, new { host, console = settings }, true);
    }

    private static ConsoleOpResult DoForgetSpare(LayoutService layout, JsonElement p)
    {
        var (desktopId, removed, settings) = layout.ForgetSpareShell(Id(p, "consoleId"), Id(p, "processId"));
        return new(desktopId, new { forgotten = removed is not null, console = settings }, true);
    }

    private static ConsoleOpResult DoAccept(LayoutService layout, JsonElement p)
    {
        var command = p.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : "";
        var (desktopId, entry, created) = layout.AcceptConsoleCommand(Id(p, "consoleId"), HostKey(p, "homeHostKey"),
            Id(p, "acceptId"), HostKey(p, "hostKey"), command, Word(p, "place") ?? ConsolePlaces.Inline);
        return new(desktopId, new { entry, created }, false);
    }

    private static ConsoleOpResult DoClaim(LayoutService layout, JsonElement p)
    {
        var executionId = p.TryGetProperty("executionId", out var x) && x.ValueKind == JsonValueKind.String ? Id(p, "executionId") : null;
        // A dispatch lease: 5 s to 10 min, default 60 s (ConsoleQueueStates.Dispatching).
        TimeSpan? lease = p.TryGetProperty("leaseSeconds", out var ls) && ls.ValueKind == JsonValueKind.Number && ls.TryGetInt32(out var secs)
            ? TimeSpan.FromSeconds(Math.Clamp(secs, 5, 600)) : null;
        var (desktopId, entry, moved) = layout.MoveConsoleCommand(Id(p, "consoleId"), Id(p, "acceptId"),
            Word(p, "from") ?? "", Word(p, "to") ?? "", executionId, Word(p, "reason"), lease);
        return new(desktopId, new { entry, moved }, false);
    }

    private static ConsoleOpResult DoRead(LayoutService layout, JsonElement p)
    {
        var (desktopId, queue, moves) = layout.ReadConsole(Id(p, "consoleId"));
        return new(desktopId, new { queue, moves }, false);
    }

    private static ConsoleOpResult DoRecordMove(LayoutService layout, JsonElement p)
    {
        if (!p.TryGetProperty("place", out var pl) || pl.ValueKind != JsonValueKind.Object) throw Bad("Invalid 'place'");
        var place = new ConsoleMovePlace(pl.TryGetProperty("desktopId", out var dEl) && dEl.ValueKind == JsonValueKind.String ? Id(pl, "desktopId") : null,
            Word(pl, "kind") ?? throw Bad("Invalid 'place.kind'"));
        string? pending = null;
        if (p.TryGetProperty("pending", out var pe) && pe.ValueKind == JsonValueKind.Object)
        {
            pending = pe.GetRawText();
            if (pending.Length > MaxFieldChars) throw Bad("'pending' is too long");
        }
        long? seq = p.TryGetProperty("seq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) && n > 0 ? n : null;
        var now = DateTime.UtcNow;
        var move = new ConsoleMove(Id(p, "daemonProcessId"), Id(p, "consoleId"),
            p.TryGetProperty("executionId", out var x) && x.ValueKind == JsonValueKind.String ? Id(p, "executionId") : null,
            p.TryGetProperty("hostKey", out var h) && h.ValueKind == JsonValueKind.String ? HostKey(p, "hostKey") : null,
            seq, Text(p, "name", MaxNameChars), place, pending, null, null, now, now);
        var (desktopId, stored) = layout.RecordConsoleMove(move);
        return new(desktopId, new { move = stored }, false);
    }

    // -- Bounds ---------------------------------------------------------------

    private static ConsoleOpException Bad(string message) => new(message, "invalid");

    private static string Id(JsonElement p, string name)
    {
        var v = p.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (string.IsNullOrWhiteSpace(v) || v.Length > MaxIdChars || v.Any(char.IsControl)) throw Bad($"Invalid '{name}'");
        return v;
    }

    private static string HostKey(JsonElement p, string name)
    {
        var v = p.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (string.IsNullOrWhiteSpace(v) || v.Length > MaxHostKeyChars || v.Any(char.IsControl)) throw Bad($"Invalid '{name}'");
        return v;
    }

    private static string? Text(JsonElement p, string name, int max)
    {
        if (!p.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.String) return null;
        var v = e.GetString();
        if (v is null) return null;
        if (v.Length > max) throw Bad($"'{name}' is too long");
        return v;
    }

    /// <summary>A short identifier-like word (a state, a shell, a place kind).</summary>
    private static string? Word(JsonElement p, string name)
    {
        var v = Text(p, name, 32);
        if (v is null) return null;
        if (!v.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) throw Bad($"Invalid '{name}'");
        return v;
    }
}

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The reads a machine's poll is made of, by name: the fixed <c>tman</c> commands, the free disk, and the process chains of its runs
/// (<see cref="Proc"/>). A window that already holds a connection to the machine reads them there, through the machine's own daemon
/// (<c>fleet.hostRead {what}</c>), so a poll starts no ssh. Read-only, and only these: nothing a caller writes reaches a command line
/// (a proc read's pids are numbers, checked and bounded, and go to the probe as arguments).
/// </summary>
internal static class FleetHostRead
{
    public const string Disk = "disk";

    /// <summary>The process chains of some pids (<see cref="BeagleTerm.SessionServer.Provenance.ProcChain"/>), with <c>pids</c>.</summary>
    public const string Proc = "proc";

    /// <summary>The most pids one proc read names: two a run (its process and its runner), for the over-use check's 64.</summary>
    public const int MaxProcPids = 128;

    /// <summary>The pids a proc read may name, or null when <paramref name="pids"/> is not a list of at most <see cref="MaxProcPids"/> positive numbers.</summary>
    public static IReadOnlyList<int>? ProcPidsOf(JsonElement? pids)
    {
        if (pids is not { ValueKind: JsonValueKind.Array } a || a.GetArrayLength() is 0 or > MaxProcPids) return null;
        var list = new List<int>();
        foreach (var e in a.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out var pid) || pid <= 0) return null;
            if (!list.Contains(pid)) list.Add(pid);
        }
        return list;
    }

    /// <summary>
    /// Reads <paramref name="pids"/>' chains on THIS host: the probe's own output, and the pids it was given, which the asker checks (an older
    /// window drops the pids, and an answer for none is not an answer). Null where there is no probe to run (Windows) or it failed.
    /// </summary>
    public static async Task<object?> ProcHereAsync(IReadOnlyList<int> pids, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows()) return null;
        var output = await BeagleTerm.SessionServer.Provenance.ProcChain.RunShAsync("sh",
            ["-s", "--", .. pids.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            BeagleTerm.SessionServer.Provenance.ProcChain.Script, BeagleTerm.SessionServer.Provenance.ProcChain.LocalTimeout, ct).ConfigureAwait(false);
        return output is null ? null : new { pids, output };
    }

    /// <summary>The probe's output in a proc answer, when it read exactly <paramref name="pids"/>; null otherwise.</summary>
    public static string? ProcOutputOf(JsonElement r, IReadOnlyList<int> pids) =>
        r.ValueKind == JsonValueKind.Object
        && r.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.String
        && r.TryGetProperty("pids", out var read) && ProcPidsOf(read) is { } readPids
        && readPids.Count == pids.Count && !pids.Except(readPids).Any()
            ? output.GetString()
            : null;

    private static readonly (string What, string[] Args)[] Commands =
        [("queue", ["queue", "--json"]), ("runs", ["ls", "--json"]), ("hold-help", ["help", "hold"]), ("run-help", ["help", "run"])];

    /// <summary>The name of the read that runs <paramref name="tmanArgs"/>; null for any other command.</summary>
    public static string? WhatOf(IReadOnlyList<string> tmanArgs) => Commands.FirstOrDefault(c => c.Args.SequenceEqual(tmanArgs)).What;

    /// <summary>The reads in flight, per local transport: one daemon's, never another in-process daemon's (tests run several).</summary>
    private static readonly ConditionalWeakTable<ITmanTransport, ConcurrentDictionary<string, Lazy<Task<object>>>> RunningBy = new();

    /// <summary>Reads this host. Two windows asking this daemon at once share one read. Null for a name that is no read.</summary>
    public static async Task<object?> HereAsync(string what, ITmanTransport local)
    {
        var args = Commands.FirstOrDefault(c => c.What == what).Args;
        if (args is null && what != Disk) return null;
        var running = RunningBy.GetValue(local, _ => new ConcurrentDictionary<string, Lazy<Task<object>>>(StringComparer.Ordinal));
        var read = running.GetOrAdd(what, _ => new Lazy<Task<object>>(() => args is null ? DiskHereAsync() : TmanHereAsync(local, args)));
        try { return await read.Value.ConfigureAwait(false); }
        finally { running.TryRemove(KeyValuePair.Create(what, read)); }
    }

    private static async Task<object> TmanHereAsync(ITmanTransport local, string[] args)
    {
        var r = await TmanExec.RunAsync(local, args, FleetMachinePoller.CallTimeout, CancellationToken.None).ConfigureAwait(false);
        // "Could not start it" is the host saying it has no tman, as its shell says it over ssh.
        return r.StartFailed
            ? new { exit = 127, stdout = "", stderr = "tman: not found", timedOut = false }
            : new { exit = r.ExitCode, stdout = r.Stdout, stderr = r.Stderr.Length > 2000 ? r.Stderr[^2000..] : r.Stderr, timedOut = r.TimedOut };
    }

    private static async Task<object> DiskHereAsync() =>
        await FleetDisk.HereAsync(CancellationToken.None).ConfigureAwait(false) is { } d ? DiskWire(d) : new { mount = (string?)null, totalMb = 0L, freeMb = 0L };

    internal static object DiskWire(FleetDiskReading d) =>
        new { mount = d.Mount, totalMb = d.TotalMb, freeMb = d.FreeMb, files = d.Files, filesFree = d.FilesFree, inMemory = d.InMemory, temp = d.Temp is { } t ? DiskWire(t) : null, tempRead = d.TempRead };

    /// <summary>What <see cref="HereAsync"/> answered on the other host, as the result the same command gives over ssh; null when it is not one.</summary>
    public static TmanResult? TmanResultOf(JsonElement r) =>
        r.ValueKind == JsonValueKind.Object
        && r.TryGetProperty("exit", out var exit) && exit.ValueKind == JsonValueKind.Number && exit.TryGetInt32(out var code)
        && r.TryGetProperty("stdout", out var stdout) && stdout.ValueKind == JsonValueKind.String
            ? new TmanResult(code, stdout.GetString()!,
                r.TryGetProperty("stderr", out var stderr) && stderr.ValueKind == JsonValueKind.String ? stderr.GetString()! : "",
                r.TryGetProperty("timedOut", out var timedOut) && timedOut.ValueKind == JsonValueKind.True, StartFailed: false)
            : null;

    public static FleetDiskReading? DiskOf(JsonElement r) =>
        r.ValueKind == JsonValueKind.Object
        && r.TryGetProperty("mount", out var mount) && mount.ValueKind == JsonValueKind.String
        && r.TryGetProperty("totalMb", out var total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out var totalMb) && totalMb > 0
        && r.TryGetProperty("freeMb", out var free) && free.ValueKind == JsonValueKind.Number && free.TryGetInt64(out var freeMb)
            ? new FleetDiskReading(mount.GetString()!, totalMb, freeMb, CountOf(r, "files"), CountOf(r, "filesFree"),
                r.TryGetProperty("inMemory", out var memory) && memory.ValueKind == JsonValueKind.True,
                r.TryGetProperty("temp", out var temp) ? DiskOf(temp) : null,
                r.TryGetProperty("tempRead", out var tempRead) && tempRead.ValueKind == JsonValueKind.True)
            : null;

    private static long? CountOf(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;
}

/// <summary>
/// One machine's reads over the connection a window holds to it, when one does (<paramref name="ask"/>: the machine's URI and the read's name → the
/// answer, or null). Null always means "ask it the other way": no window, no connection, a daemon too old, an answer that is not one. A window
/// that takes the question and does not answer is not asked again for <see cref="QuietFor"/>, so a hung connection costs one
/// wait and not one a poll. "Does not answer" is the asker's own timeout, the window saying it gave up (<c>timeout</c>), or any
/// failure that took <see cref="SlowFailure"/> or longer: a window that gives up inside the asker's ten seconds and says only
/// <c>unreachable</c> (an older one) cost the same wait, and would cost it on every poll. Model: tests/Statewalk/models/checked/fleet-host-read.kdl.
/// </summary>
internal sealed class FleetHostReader(string uri, Func<string, string, IReadOnlyList<int>?, CancellationToken, Task<WindowRequests.Answer?>> ask, TimeProvider time)
{
    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan SlowFailure = TimeSpan.FromSeconds(5);

    private long _quietUntil;

    /// <summary>Whether the last read was answered over a held connection.</summary>
    public bool Held { get; private set; }

    public async Task<TmanResult?> TmanAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var read = FleetHostRead.WhatOf(args) is { } what && await ReadAsync(what, ct).ConfigureAwait(false) is { } r ? FleetHostRead.TmanResultOf(r) : null;
        if (read is null) Held = false;   // an answer that is not one goes the other way, as none does
        return read;
    }

    public async Task<FleetDiskReading?> DiskAsync(CancellationToken ct) =>
        await ReadAsync(FleetHostRead.Disk, ct).ConfigureAwait(false) is { } r ? FleetHostRead.DiskOf(r) : null;

    /// <summary>
    /// The probe's output for <paramref name="pids"/>, read on the machine; null means "read it the other way". It says nothing about
    /// <see cref="Held"/>, which is the poll's own reads' answer.
    /// </summary>
    public async Task<string?> ProcAsync(IReadOnlyList<int> pids, CancellationToken ct) =>
        pids.Count is > 0 and <= FleetHostRead.MaxProcPids && await AskAsync(FleetHostRead.Proc, pids, ct).ConfigureAwait(false) is { } r
            ? FleetHostRead.ProcOutputOf(r, pids)
            : null;

    private async Task<JsonElement?> ReadAsync(string what, CancellationToken ct)
    {
        Held = false;
        if (await AskAsync(what, null, ct).ConfigureAwait(false) is not { } result) return null;
        Held = true;
        return result;
    }

    private async Task<JsonElement?> AskAsync(string what, IReadOnlyList<int>? pids, CancellationToken ct)
    {
        if (time.GetUtcNow().UtcTicks < Interlocked.Read(ref _quietUntil)) return null;
        var started = time.GetUtcNow();
        var answer = await ask(uri, what, pids, ct).ConfigureAwait(false);
        if (answer is not { Ok: true } && (answer?.Reason == "timeout" || time.GetUtcNow() - started >= SlowFailure))
            Interlocked.Exchange(ref _quietUntil, (time.GetUtcNow() + QuietFor).UtcTicks);
        return answer is { Ok: true, Result: { } result } ? result : null;
    }
}

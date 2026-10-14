using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace BeagleTerm.Pty.Transport;

/// <summary>
/// Who holds a host's deploy lock, written into the lock so that two questions can be answered
/// that the bare directory could not.
///
/// <para>
/// <b>Is this lock mine?</b> Release used to be an unconditional <c>rm -rf</c>. A holder that
/// outlived the stale timeout and was stolen from then deleted its successor's lock on the way
/// out, and a connect cancelled after the host had made the directory could not release at all
/// without risking someone else's. The token makes release a compare-and-remove.
/// </para>
/// <para>
/// <b>Is the holder still alive?</b> A GUI that was force-quit mid-deploy ran no <c>finally</c>,
/// and the next launch — the same user, on the same machine, seconds later — waited out the full
/// stale timeout (five minutes of "Another deploy is in progress"). A holder on THIS machine can be
/// checked: its pid either names a process that started when the owner says it did, or it does
/// not. Only that proof breaks a lock early. A holder on another machine, an owner written by an
/// older build, or anything unreadable is "cannot tell", and cannot tell waits, as before.
/// </para>
/// </summary>
internal sealed record DeployLockOwner(string Token, string Machine, int Pid, long StartTicks)
{
    /// <summary>Prefix of the line a contended acquire prints the current holder on.</summary>
    internal const string BusyOwnerPrefix = "DEPLOY_LOCK_OWNER=";

    /// <summary>
    /// A start time read twice can differ by the clock arithmetic behind it (on Linux it is boot
    /// time plus ticks). Inside the tolerance the holder counts as the SAME process — the safe
    /// direction: a live deployer is never declared dead over a rounding difference.
    /// </summary>
    private static readonly long StartToleranceTicks = TimeSpan.FromSeconds(5).Ticks;

    private static readonly Lazy<string> ThisMachine = new(ReadMachineIdentity);

    /// <summary>A fresh token for one acquire by this process.</summary>
    public static DeployLockOwner ForThisProcess() =>
        new(Guid.NewGuid().ToString("N"), ThisMachine.Value, Environment.ProcessId, ThisProcessStart.Value);

    /// <summary>
    /// The owner as it is written into the lock. Every field is restricted to characters that
    /// need no quoting, because the line is interpolated into a host shell script.
    /// </summary>
    public string ToOwnerLine() =>
        $"token={Sanitize(Token)} machine={Sanitize(Machine)} pid={Pid} start={StartTicks}";

    /// <summary>The holder a contended acquire reported, or null when it named none it can parse.</summary>
    public static DeployLockOwner? ParseBusyOutput(string? output)
    {
        if (string.IsNullOrEmpty(output)) return null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(BusyOwnerPrefix, StringComparison.Ordinal)) continue;
            return ParseOwnerLine(line[BusyOwnerPrefix.Length..]);
        }
        return null;
    }

    internal static DeployLockOwner? ParseOwnerLine(string line)
    {
        string? token = null, machine = null;
        int? pid = null;
        long? start = null;
        foreach (var part in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var value = part[(eq + 1)..];
            switch (part[..eq])
            {
                case "token": token = value; break;
                case "machine": machine = value; break;
                case "pid" when int.TryParse(value, out var p): pid = p; break;
                case "start" when long.TryParse(value, out var s): start = s; break;
            }
        }
        // An owner an older build wrote ("pid=<remote shell> at=<epoch>") has no token: nothing
        // can be proven about it, and nothing may be removed in its name.
        if (string.IsNullOrEmpty(token) || machine is null || pid is null || start is null) return null;
        // Read back from the host and about to be written into a script: a token this side could
        // not have produced is not an owner.
        if (Sanitize(token) != token) return null;
        return new DeployLockOwner(token, machine, pid.Value, start.Value);
    }

    // Tokens this process is acquiring or holding right now, from the first acquire attempt until
    // the release. See IsProvablyDead: a lock in THIS process's name whose token is not here is an
    // orphan this process left behind, and nobody else can ever release it early.
    private static readonly ConcurrentDictionary<string, byte> HeldHere = new(StringComparer.Ordinal);

    private static readonly Lazy<long> ThisProcessStart = new(() =>
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            return self.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0;
        }
    });

    /// <summary>From the first acquire attempt: the host may make the lock before any reply arrives.</summary>
    internal static void MarkAcquiring(DeployLockOwner owner) => HeldHere[owner.Token] = 0;

    /// <summary>Once the lock is released, or provably never taken.</summary>
    internal static void MarkReleased(DeployLockOwner owner) => HeldHere.TryRemove(owner.Token, out _);

    internal static bool IsHeldByThisProcess(string token) => HeldHere.ContainsKey(token);

    /// <summary>
    /// True only when the holder is a process of this machine that no longer exists — or is THIS
    /// process, under a token it is no longer acquiring or holding. Every uncertain answer is false.
    /// </summary>
    public static bool IsProvablyDeadOnThisMachine(DeployLockOwner holder) =>
        IsProvablyDead(holder, ThisMachine.Value, StartTicksOf,
            Environment.ProcessId, ThisProcessStart.Value, IsHeldByThisProcess);

    /// <param name="thisPid">This process's pid, for the own-orphan proof; 0 disables it.</param>
    /// <param name="thisStart">This process's start ticks; 0 disables the own-orphan proof.</param>
    /// <param name="heldHere">Whether this process is acquiring or holding a token right now.</param>
    internal static bool IsProvablyDead(DeployLockOwner holder, string thisMachine, Func<int, long?> startTicksOf,
        int thisPid = 0, long thisStart = 0, Func<string, bool>? heldHere = null)
    {
        if (string.IsNullOrEmpty(thisMachine) || holder.StartTicks == 0) return false;
        if (!string.Equals(holder.Machine, Sanitize(thisMachine), StringComparison.Ordinal)) return false;

        // The holder is this very process. Its pid is alive — it is us — so the check below can
        // never call it dead; but a token we are neither acquiring nor holding was left behind by
        // a connect of ours that was cancelled while the host was still making the lock (the
        // release raced the remote mkdir and found nothing to remove). Nobody else could ever
        // release it early, and each later connect in this process waited out the full stale
        // timeout behind its own ghost. Proven, not guessed: same machine, same pid, same start.
        if (thisPid != 0 && thisStart != 0 && heldHere is not null
            && holder.Pid == thisPid
            && Math.Abs(holder.StartTicks - thisStart) <= StartToleranceTicks)
        {
            return !heldHere(holder.Token);
        }

        long? running;
        try
        {
            running = startTicksOf(holder.Pid);
        }
        catch
        {
            return false;
        }
        return running switch
        {
            // No process has that pid.
            null => true,
            // A process has it, and could not be asked when it started.
            0 => false,
            // The pid was reused by a later process: the holder itself is gone.
            _ => Math.Abs(running.Value - holder.StartTicks) > StartToleranceTicks,
        };
    }

    /// <summary>The start time of a live process, null when no process has the pid, 0 when unreadable.</summary>
    private static long? StartTicksOf(int pid)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (ArgumentException)
        {
            return null;
        }
        using (process)
        {
            try
            {
                if (process.HasExited) return null;
                return process.StartTime.ToUniversalTime().Ticks;
            }
            catch (InvalidOperationException)
            {
                // Exited between the lookup and the read.
                return null;
            }
            catch
            {
                // Access denied (another user's process, a protected one): alive, start unknown.
                return 0;
            }
        }
    }

    /// <summary>
    /// A name for this machine that a clone or a namesake does not share: the host name alone
    /// would let two machines called DESKTOP-1 each "prove" the other's deployer dead. Empty when
    /// the platform offers no stable id, which disables the early break here rather than weaken it.
    /// </summary>
    private static string ReadMachineIdentity()
    {
        try
        {
            string? id = null;
            if (OperatingSystem.IsWindows())
            {
                using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
                id = key?.GetValue("MachineGuid") as string;
            }
            else if (File.Exists("/etc/machine-id"))
            {
                id = File.ReadAllText("/etc/machine-id").Trim();
            }
            if (string.IsNullOrWhiteSpace(id)) return string.Empty;
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..12];
            return Sanitize($"{Environment.MachineName}.{digest}");
        }
        catch
        {
            return string.Empty;
        }
    }

    internal static string Sanitize(string value)
    {
        var chars = value.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')) chars[i] = '_';
        }
        return new string(chars);
    }
}

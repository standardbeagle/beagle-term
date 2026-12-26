using System.Diagnostics;
using System.Management.Automation;
using System.Security.Cryptography;
using System.Text;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Pty.Transport;
using BeagleTerm.SessionServer.PtyHost;
using BeagleTerm.SessionServer.RunspaceHost;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.RemoteTerminals;

/// <summary>
/// Names a connection. Everything that decides whom one talks to and how it is checked is in it: a connection that skips a
/// certificate check never serves one that does not.
/// </summary>
internal static class RemoteHolderKey
{
    public static string For(PsRemoteTransportConfig config, string? credentialUser)
    {
        var said = string.Join('\n', BeagleTermPaths.InstanceName, Environment.UserName, config.Hostname.ToLowerInvariant(),
            config.EffectivePort, config.EffectiveTransport, config.UseSsl, config.SkipCaCheck, config.SkipCnCheck, config.SkipRevocationCheck,
            config.ConfigurationName?.ToLowerInvariant(), config.Authentication, config.Proxy, config.Username?.ToLowerInvariant(),
            // Without a credential Windows signs in as this user, whatever name the address has.
            credentialUser is null ? "own logon" : "credential:" + credentialUser.ToLowerInvariant());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(said)))[..16].ToLowerInvariant();
    }

    /// <summary>The next session server finds the holder by this name alone. Current-user-only, as the PTY host's.</summary>
    public static string PipeName(string key) => $"bprt-v{PtyHostProtocol.Version}-{key}";
}

/// <summary>
/// <c>BeagleTerm.SessionServer --remote-host --pipe &lt;name&gt; --key &lt;key&gt; --lock &lt;path&gt; [--log &lt;path&gt;]
/// [--idle-seconds &lt;n&gt;]</c>: holds the terminals of one PowerShell remoting connection, so that a session server that is
/// updated, stopped or killed ends none of them. It ends by itself when it has had neither a terminal nor a session server for a
/// minute. It is the PTY host's server with another source of terminals.
/// </summary>
internal static class RemoteHolderMain
{
    public const string Mode = "--remote-host";

    /// <summary>The exit code of one that found another holder of its connection.</summary>
    internal const int Taken = 3;

    internal static readonly string[] Features =
        [PtyHostProtocol.Features.List, PtyHostProtocol.Features.KillTree, PtyHostProtocol.Features.Detach, PtyHostProtocol.Features.Note,
            PtyHostProtocol.Features.Ack, RemoteTerminalSource.Feature];

    public static async Task<int> RunAsync(string[] args)
    {
        string? Arg(string name)
        {
            for (var i = 0; i < args.Length - 1; i++)
                if (args[i] == name) return args[i + 1];
            return null;
        }

        if (Arg("--pipe") is not { Length: > 0 } pipe || Arg("--key") is not { Length: > 0 } key || Arg("--lock") is not { Length: > 0 } lockPath)
        {
            Console.Error.WriteLine($"usage: {Mode} --pipe <name> --key <key> --lock <path> [--log <path>] [--idle-seconds <n>]");
            return 2;
        }

        using var log = new BoundedLineLog(Arg("--log"), $"remote-host {Environment.ProcessId}",
            LogFiles.ParseFiles(Environment.GetEnvironmentVariable(LogFiles.FilesEnvVar)),
            LogFiles.ParseDays(Environment.GetEnvironmentVariable(LogFiles.DaysEnvVar)));
        FileStream only;
        try
        {
            // One holder per connection: of two that are started at once the second ends, and its server finds the first.
            only = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Write("another holder has this connection; exiting");
            return Taken;
        }

        await using (only.ConfigureAwait(false))
        {
            using var inUse = RunspaceHostMain.MarkInUse();
            var source = new RemoteTerminalSource(key, log.Write);
            await using (source.ConfigureAwait(false))
            {
                var idle = TimeSpan.FromSeconds(int.TryParse(Arg("--idle-seconds"), out var s) && s > 0 ? s : 60);
                try
                {
                    await new PtyHostServer(pipe, log, idle, PtyHostProtocol.Version, Features, source: source).RunAsync().ConfigureAwait(false);
                    return 0;
                }
                catch (Exception ex)
                {
                    log.Write($"stopped: {ex.GetType().Name}: {ex.Message}");
                    return 1;
                }
            }
        }
    }
}

/// <summary>Finds the holder of a connection, or starts it.</summary>
internal static class RemoteHolderLauncher
{
    /// <summary>The most holders of one user at once.</summary>
    internal const int MaxHolders = 16;

    internal static readonly TimeSpan ConnectWithin = TimeSpan.FromSeconds(90);

    private static readonly Lazy<RunspaceHostLauncher> Copies = new(() => new RunspaceHostLauncher(RunspaceHostLauncher.Read()));

    /// <summary>
    /// The holder of this connection, with the connection open. Refused by the other computer or by a bound:
    /// <see cref="RemoteTerminalRefusedException"/>, in words for the user.
    /// </summary>
    /// <param name="mayCompile">Whether the user has said yes to <see cref="RemoteTerminalRefusedException.CompileNotAgreed"/> for this computer.</param>
    public static async Task<(PtyHostClient Holder, RemoteTargetInfo Info)> ConnectAsync(
        PsRemoteTransportConfig config, PSCredential? credential, bool mayCompile, CancellationToken ct)
    {
        var key = RemoteHolderKey.For(config, credential?.UserName);
        var holder = await FindOrStartAsync(key, ct).ConfigureAwait(false);
        try
        {
            return (holder, await OpenConnectionAsync(holder, config, credential, mayCompile, ct).ConfigureAwait(false));
        }
        catch
        {
            await holder.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<RemoteTargetInfo> OpenConnectionAsync(
        PtyHostClient holder, PsRemoteTransportConfig config, PSCredential? credential, bool mayCompile, CancellationToken ct)
    {
        var reply = await holder.AskAsync(RemoteTerminalSource.ConnectRequest(config, credential, mayCompile), ConnectWithin, ct).ConfigureAwait(false);
        if (reply["ok"]?.GetValue<bool>() != true)
            throw new RemoteTerminalRefusedException(reply["reason"]?.GetValue<string>() ?? "Unknown",
                reply["message"]?.GetValue<string>() ?? $"{config.HostLabel} could not be reached.");
        var info = reply["info"];
        return new RemoteTargetInfo(info?["psVersion"]?.GetValue<string>(), info?["windowsBuild"]?.GetValue<int>(), info?["keptForSeconds"]?.GetValue<int>());
    }

    private static async Task<PtyHostClient> FindOrStartAsync(string key, CancellationToken ct)
    {
        var pipe = HostPipeEndpoint.For(RemoteHolderKey.PipeName(key));
        if (await FindAsync(pipe, ct).ConfigureAwait(false) is { } running) return running;

        var dir = await Task.Run(Copies.Value.EnsureInstalled, ct).ConfigureAwait(false);
        var settings = Copies.Value.Settings;
        Directory.CreateDirectory(settings.LogDir);
        var lockPath = Path.Combine(settings.LogDir, $"{LockPrefix}{key}.lock");
        if (RunningHolders(settings.LogDir, lockPath) >= MaxHolders)
            throw new RemoteTerminalRefusedException("TooManyConnections",
                $"Terminals are open on {MaxHolders} remote connections, the most BeagleTerm holds. Close those of one of them first.");
        await Task.Run(() => RunspaceHostLauncher.PruneCopies(settings, keep: dir), ct).ConfigureAwait(false);

        Process Start() => RunspaceHostLauncher.StartProcess(settings,
            [.. RunspaceHostLauncher.Program(dir), RemoteHolderMain.Mode, "--pipe", pipe, "--key", key,
                "--lock", lockPath, "--log", Path.Combine(settings.LogDir, $"pshost-remote-{key}-terminals.log")],
            $"pshost-remote-{key}.log");
        var process = Start();
        var waited = Stopwatch.StartNew();
        while (waited.Elapsed < RunspaceHostLauncher.StartTimeout)
        {
            // Also when this one has ended: then another session server's holder was first, and answers.
            var refused = process.HasExited && process.ExitCode == RemoteHolderMain.Taken;
            if (await FindAsync(pipe, ct).ConfigureAwait(false) is { } started) return started;
            await Task.Delay(refused ? 500 : 50, ct).ConfigureAwait(false);
            // The one that has the lock answers no more: it is ending, and makes room for a new one.
            if (refused) process = Start();
        }
        throw new IOException(process.HasExited
            ? $"the holder of remote terminals ended at its start ({process.ExitCode})"
            : "the holder of remote terminals did not open its pipe");
    }

    /// <summary>
    /// Each running holder keeps its lock file open; one that can be opened was left by a crash or a power cut, and does not count.
    /// Two servers that ask at once may go one over the bound, which is there against holders without end.
    /// </summary>
    internal static int RunningHolders(string folder, string own) => HeldLocks(folder).Count(file => file != own);

    /// <summary>
    /// The pipes of this user's holders that run, for a session server that finds what one before it left. This instance's only:
    /// the folder is the instance's.
    /// </summary>
    internal static IReadOnlyList<string> Running() => Running(RunspaceHostLauncher.Read().LogDir);

    internal static IReadOnlyList<string> Running(string folder) => !Directory.Exists(folder) ? [] :
        [.. HeldLocks(folder).Select(file => HostPipeEndpoint.For(RemoteHolderKey.PipeName(Path.GetFileNameWithoutExtension(file)[LockPrefix.Length..])))];

    private const string LockPrefix = "remote-";

    private static IEnumerable<string> HeldLocks(string folder)
    {
        return Directory.EnumerateFiles(folder, LockPrefix + "*.lock").Where(IsHeld);

        static bool IsHeld(string file)
        {
            try
            {
                using var free = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (FileNotFoundException) { return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
    }

    /// <summary>
    /// The holder that answers at <paramref name="pipe"/>, on a connection of its own. Null when none does, also when one took the
    /// connection and ended before it answered: it leaves when it has been idle, and a session server may come at that moment.
    /// </summary>
    internal static async Task<PtyHostClient?> FindAsync(string pipe, CancellationToken ct)
    {
        PtyHostClient? client;
        try { client = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false); }
        catch (IOException ex)
        {
            ServerLog.Log($"remote terminals: the holder went before it answered: {ex.GetType().Name}");
            return null;
        }
        if (client is null || client.Has(RemoteTerminalSource.Feature)) return client;
        await client.DisposeAsync().ConfigureAwait(false);
        throw new IOException("something else answers under the holder's name");
    }
}

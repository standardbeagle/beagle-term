using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Utilities;

// BeagleTerm.PtyHost --pipe <name> [--lock <path>] [--log <path>] [--idle-seconds <n>]
//                    [--advertise-protocol <n>] [--advertise-features <a,b>] [--longest-wait-ms <n>]
// The --advertise ones exist for the compatibility tests: they make this host say what an older (or newer)
// host would, so a daemon's handling of one is tested without keeping old binaries around. --longest-wait-ms
// shortens RingRoom.Longest for a test of a real host.

string? Arg(string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

// Each terminal keeps a pool thread for as long as it is quiet: a Windows pseudoconsole's output is read from a pipe that
// has no asynchronous read. The pool hands out one thread per core at once and more only after a delay that other work can
// put off for good, so with more terminals than cores the host left a session server's requests unanswered for tens of
// seconds. Threads are still made only when asked for.
ThreadPool.GetMinThreads(out var minWorkers, out var minIo);
ThreadPool.SetMinThreads(Math.Max(minWorkers, 512), minIo);

var pipe = Arg("--pipe");
if (string.IsNullOrEmpty(pipe))
{
    Console.Error.WriteLine("usage: BeagleTerm.PtyHost --pipe <name> [--lock <path>] [--log <path>] [--idle-seconds <n>]");
    return 2;
}

using var log = new BoundedLineLog(Arg("--log"), $"ptyhost {Environment.ProcessId}",
    LogFiles.ParseFiles(Environment.GetEnvironmentVariable(LogFiles.FilesEnvVar)),
    LogFiles.ParseDays(Environment.GetEnvironmentVariable(LogFiles.DaysEnvVar)));
FileStream? lockFile = null;
if (Arg("--lock") is { } lockPath)
{
    // One host per pipe: a second one started in a race exits instead of splitting the terminals.
    try
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(lockPath))!);
        lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    catch (IOException)
    {
        log.Write($"another PTY host holds {lockPath}; exiting");
        return 3;
    }
}

var idle = TimeSpan.FromSeconds(int.TryParse(Arg("--idle-seconds"), out var s) && s > 0 ? s : 60);
var protocol = int.TryParse(Arg("--advertise-protocol"), out var p) ? p : PtyHostProtocol.Version;
var features = Arg("--advertise-features") is { } list
    ? list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    : PtyHostProtocol.Features.All;

var server = new PtyHostServer(pipe, log, idle, protocol, features,
    int.TryParse(Arg("--longest-wait-ms"), out var ms) && ms > 0 ? TimeSpan.FromMilliseconds(ms) : null);
try
{
    await server.RunAsync();
    return 0;
}
catch (Exception ex)
{
    log.Write($"host stopped: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
finally
{
    lockFile?.Dispose();
}

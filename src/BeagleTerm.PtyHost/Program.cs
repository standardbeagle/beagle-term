using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;
using BeagleTerm.Utilities;

// BeagleTerm.PtyHost --pipe <name> [--lock <path>] [--log <path>] [--idle-seconds <n>]
//                    [--advertise-protocol <n>] [--advertise-features <a,b>] [--longest-wait-ms <n>]
// The --advertise ones exist for the compatibility tests: they make this host say what an older (or newer)
// host would, so a daemon's handling of one is tested without keeping old binaries around. --longest-wait-ms
// shortens RingRoom.Longest for a test of a real host.
//
// Exit codes: 0 ended by itself; 1 stopped by an error; 2 wrong arguments; 3 another host has the lock;
// 4 it cannot start: a file is gone from its folder, or its lock cannot be opened. 1 and 4 say why in one line.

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

// The runtime aborts, with a core dump, on an exception nobody caught. The reason in the log is worth more than that dump.
// This is for the other threads: what leaves the main program is not asked about here, so it catches its own below.
ExceptionHandling.SetUnhandledExceptionHandler(ex =>
{
    Say($"host stopped by an unhandled error: {ex}");
    Environment.Exit(1);
    return true;
});

try { LoadWhatIsNeededLater(); }
catch (Exception ex) when (ex is IOException or BadImageFormatException)
{
    Say($"host cannot start from {AppContext.BaseDirectory}: {ex.GetType().Name}: {ex.Message}");
    return 4;
}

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
    catch (UnauthorizedAccessException ex)
    {
        Say($"host cannot start: {ex.GetType().Name}: {ex.Message}");
        return 4;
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
    Say($"host stopped: {ex.GetType().Name}: {ex.Message}");
    return 1;
}
finally
{
    lockFile?.Dispose();
}

// One line, in the log and on stderr (which the session server closes, but a person or a test reads).
void Say(string why)
{
    var line = why.ReplaceLineEndings(" | ");
    log.Write(line);
    try { Console.Error.WriteLine(line); }
    catch (IOException) { /* nobody reads it */ }
}

// A host runs for as long as its terminals do, and its folder may be removed meanwhile. Porta.Pty and its native library
// would be loaded by the first terminal, so they are loaded now. Not on Windows, where a folder in use cannot be removed.
// Not inlined: a missing Porta.Pty is then an exception of this call, and not of the whole program's.
[MethodImpl(MethodImplOptions.NoInlining)]
void LoadWhatIsNeededLater()
{
    var porta = typeof(Porta.Pty.IPtyConnection).Assembly;
    if (OperatingSystem.IsWindows()) return;
    // Without it there are no terminals, but pipes processes need none.
    if (!NativeLibrary.TryLoad("libporta_pty", porta, null, out _))
        log.Write("libporta_pty cannot be loaded; terminals will be refused");
}

using BeagleTerm.PtyHost;
using BeagleTerm.PtyHost.Protocol;

// BeagleTerm.PtyHost --pipe <name> [--lock <path>] [--log <path>] [--idle-seconds <n>]
//                    [--advertise-protocol <n>] [--advertise-features <a,b>]
// The last two exist for the compatibility tests: they make this host say what an older (or newer)
// host would, so a daemon's handling of one is tested without keeping old binaries around.

string? Arg(string name)
{
    for (var i = 0; i < args.Length - 1; i++)
        if (args[i] == name) return args[i + 1];
    return null;
}

var pipe = Arg("--pipe");
if (string.IsNullOrEmpty(pipe))
{
    Console.Error.WriteLine("usage: BeagleTerm.PtyHost --pipe <name> [--lock <path>] [--log <path>] [--idle-seconds <n>]");
    return 2;
}

var log = new HostLog(Arg("--log"));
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

var server = new PtyHostServer(pipe, log, idle, protocol, features);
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

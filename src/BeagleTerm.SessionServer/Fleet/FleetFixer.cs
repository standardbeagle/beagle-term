using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using BeagleTerm.SessionServer.Addons;
using BeagleTerm.SessionServer.Kdl;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Fleet;

/// <summary>
/// The user's fixer: a program that is told of a disk that is almost full before the user is (docs/features/fleet-allocation.md, "A fixer
/// that goes first"). Declared in <c>fleet-fixer.kdl</c>, in the data directory of the daemon that sees the whole fleet:
/// <code>
/// fixer {
///     command "~/bin/make-room"
///     args "--quiet"
///     minutes 30     // how long it has before the user is told; 15-240, default 30
/// }
/// </code>
/// Only that file names it, never a machine that is read or a project. What was found goes to its standard input as JSON, never into its
/// command line. No shell reads any word of it, and BeagleTerm never ends it: it may be in the middle of deleting.
/// </summary>
internal sealed record FleetFixer(string Command, IReadOnlyList<string> Args, TimeSpan Time)
{
    internal const string FileName = "fleet-fixer.kdl";
    internal const int DefaultMinutes = 30, MinMinutes = 15, MaxMinutes = 240;
    private const int MaxFileBytes = 64 * 1024;

    /// <summary>The fixer the file names; neither a fixer nor a problem when there is no file.</summary>
    public static (FleetFixer? Fixer, string? Problem) Read(string path)
    {
        try
        {
            // As for addons.kdl: only a file that is certainly not there means that none is set.
            try { File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (null, null); }
            return AddonConfigFile.ReadBounded(path, MaxFileBytes) is { } text ? Parse(text) : (null, $"{FileName} is larger than {MaxFileBytes / 1024} KB");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, $"{FileName} could not be read"); }
    }

    internal static (FleetFixer? Fixer, string? Problem) Parse(string text)
    {
        List<KdlNode> nodes;
        try { nodes = new KdlTreeReader(text).ReadDocument(); }
        catch (FormatException ex) { return (null, $"{FileName}: {ex.Message}"); }
        if (nodes.Count == 0) return (null, null);
        if (nodes is not [{ Name: "fixer" } node]) return (null, $"{FileName} holds one fixer {{ … }} and nothing else");
        // Said, never passed over: a word left out ("--dry-run" in the wrong place) is not a thing to delete files without.
        if (node.Args.Count > 0 || node.Props.Count > 0) return (null, $"{FileName}: command, args and minutes each stand on a line of their own inside fixer {{ … }}");
        if (node.Children.FirstOrDefault(c => c.Name is not ("command" or "args" or "minutes")) is { } odd) return (null, $"{FileName} line {odd.Line}: unknown word '{odd.Name}'");
        if (node.Children.GroupBy(c => c.Name).FirstOrDefault(g => g.Count() > 1) is { } twice) return (null, $"{FileName}: {twice.Key} is there twice");
        if (node.Children.FirstOrDefault(c => c.Props.Count > 0 || c.Children.Count > 0 || (c.Name != "args" && c.Args.Count != 1)) is { } wrong)
            return (null, $"{FileName} line {wrong.Line}: {wrong.Name} takes {(wrong.Name == "args" ? "texts in quotes" : "one value")}");
        if (node.Value("command") is not string command || string.IsNullOrWhiteSpace(command)) return (null, $"{FileName}: the fixer has no command");
        var args = node.Child("args")?.Args ?? [];
        if (args.Count > AddonEntry.MaxArgs || args.Any(a => a is not string)) return (null, $"{FileName}: args are at most {AddonEntry.MaxArgs} texts in quotes");
        var minutes = (double)DefaultMinutes;
        if (node.Child("minutes") is { } m)
        {
            if (m.Args.FirstOrDefault() is not double given || given is not (>= MinMinutes and <= MaxMinutes))
                return (null, $"{FileName}: minutes is {MinMinutes} to {MaxMinutes}");
            minutes = given;
        }
        return (new FleetFixer(command, args.Cast<string>().ToList(), TimeSpan.FromMinutes(minutes)), null);
    }

    /// <summary>What it is given to read. The names in it come from the machine that is short of room: data, never instructions.</summary>
    internal string Finding(string machine, IReadOnlyList<DiskShortage> shortages, IReadOnlyList<(string Path, long Size)> largest) =>
        JsonSerializer.Serialize(new
        {
            kind = "disk-almost-full",
            machine,
            minutes = Time.TotalMinutes,
            // The first is the one the largest are of.
            shortOf = shortages.Select(s => new { folder = s.Mount, what = s.Files ? "files" : "space", temporary = s.Temp, inMemory = s.InMemory, free = s.Free, total = s.Total, unit = s.Files ? "files" : "MB" }),
            largest = largest.Select(l => new { path = l.Path, size = l.Size, unit = shortages[0].Files ? "files" : "KB" }),
        });

    /// <summary>
    /// Starts it on this host. The task ends with its exit code; null when it could not be started, or <see cref="FleetToolGate"/> is closed:
    /// it deletes files and may reach other machines, so no daemon of a test runs the one its developer has set.
    /// </summary>
    public Task<int>? Start(string finding) =>
        Program() is { } program && FleetToolGate.Allows(program, Args) ? Launch(program, finding) : null;

    /// <summary>The file its command names on this host; null when there is none.</summary>
    internal string? Program()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return AddonRules.Resolve(AddonRules.ExpandHome(Command, home), Environment.GetEnvironmentVariable("PATH"), File.Exists, OperatingSystem.IsWindows(), home,
            Environment.GetEnvironmentVariable("PATHEXT"));
    }

    /// <summary>The start behind the gate. Only <see cref="Start"/> calls it, and the test of the pipes, with a script of its own.</summary>
    internal Task<int>? Launch(string program, string finding)
    {
        // Its output goes nowhere by its own hand where that can be: a pipe to this daemon would break its next word after a restart.
        IEnumerable<string> words = OperatingSystem.IsWindows() ? Args : ["-c", "exec \"$0\" \"$@\" >/dev/null 2>&1", program, .. Args];
        var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? program : "/bin/sh")
        {
            WorkingDirectory = LaunchDirectory.ForChildren(),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var a in words) psi.ArgumentList.Add(a);
        try { return Process.Start(psi) is { } p ? RunAsync(p, finding) : null; }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static async Task<int> RunAsync(Process process, string finding)
    {
        // What it prints all the same is read and dropped, so that it never waits for a reader.
        var pipes = Task.WhenAll(
            QuietlyAsync(() => process.StandardOutput.BaseStream.CopyToAsync(Stream.Null)),
            QuietlyAsync(() => process.StandardError.BaseStream.CopyToAsync(Stream.Null)),
            QuietlyAsync(async () =>
            {
                await process.StandardInput.WriteAsync(finding).ConfigureAwait(false);
                process.StandardInput.Close();
            }));
        await process.WaitForExitAsync().ConfigureAwait(false);
        var code = process.ExitCode;
        // Something it left running may hold the pipes: they are closed when that ends, not under its hands.
        _ = pipes.ContinueWith(_ => process.Dispose(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return code;
    }

    private static async Task QuietlyAsync(Func<Task> io)
    {
        try { await io().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}

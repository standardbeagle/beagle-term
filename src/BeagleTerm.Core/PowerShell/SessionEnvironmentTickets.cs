using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BeagleTerm.PowerShell;

/// <summary>
/// The hand-off between a session runspace and the native command it starts, when that command
/// must be started with the session's environment rather than the process's (see
/// <see cref="SessionEnvironmentCommandBinder"/>). Each ticket is single-use: it is written as the
/// command is looked up and consumed by the command's own start.
/// </summary>
/// <remarks>
/// <para>
/// <b>Windows:</b> a JSON file naming the target executable and the environment to start it
/// with, read (and deleted) by the session server's launcher mode. The launcher learns which
/// ticket is its own from its program path, <c>&lt;ticket dir&gt;\beagle-ticket-&lt;token&gt;\&lt;launcher exe&gt;</c>,
/// where <c>beagle-ticket-&lt;token&gt;</c> is a directory junction to the launcher's own directory
/// (so the apphost finds its assembly beside it), removed as the launcher takes the ticket.
/// The path has to be one that is already canonical: ps-bash runs a program that a terminal-hosting
/// runspace starts through <c>Invoke-BashNative</c>, which looks the path up again, and a lookup
/// normalizes it. The first form, <c>&lt;launcher dir&gt;\beagle-ticket-&lt;token&gt;\..\&lt;launcher exe&gt;</c>,
/// came back from that lookup as the bare launcher, which then ran with no ticket and printed its
/// usage instead of the command. It remains the fallback where a junction cannot be made (a ticket
/// directory not on NTFS): PowerShell's own native-command start keeps it as written.
/// </para>
/// <para>
/// <b>Unix:</b> a self-deleting <c>sh</c> script that <c>exec</c>s <c>env</c> with the session's
/// changes and then the target, so the target replaces it and no extra process remains.
/// </para>
/// <para>
/// Tickets hold environment values, so they live in a directory only this user can read
/// (<c>%LOCALAPPDATA%\BeagleTerm\env-tickets</c>; <c>$XDG_RUNTIME_DIR/beagle-term-env</c> or
/// <c>~/.cache/beagle-term/env-tickets</c>, mode 0700), and any left unconsumed — a command whose
/// start failed — are swept after <see cref="StaleAfter"/>.
/// </para>
/// </remarks>
internal static class SessionEnvironmentTickets
{
    internal const string TicketMarker = "beagle-ticket-";
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(10);
    private static long s_lastSweepTicks;

    private static readonly Lazy<string> s_directory = new(CreateDirectory);

    internal static string Directory => s_directory.Value;

    private static string CreateDirectory()
    {
        string dir;
        // A configured runtime root is the user's private per-session place; tickets are exactly that.
        var configuredRuntime = Utilities.BeagleTermPaths.RuntimeRoot(Utilities.PathSettings.Current);
        if (configuredRuntime is not null)
        {
            dir = Path.Combine(configuredRuntime, "env-tickets");
            // A ticket names a program to start: never in a folder another account could write in, which on Windows a
            // root the user chose may be.
            Utilities.PrivateDirectory.EnsureSocketDirectory(dir);
            return dir;
        }
        else if (OperatingSystem.IsWindows())
        {
            dir = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "BeagleTerm", "env-tickets");
        }

        else
        {
        var runtimeDir = System.Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        dir = !string.IsNullOrEmpty(runtimeDir) && System.IO.Directory.Exists(runtimeDir)
            ? Path.Combine(runtimeDir, "beagle-term-env")
            : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
                ".cache", "beagle-term", "env-tickets");
        }
        // Whatever made it first, it must be a real directory only this user can enter.
        BeagleTerm.Utilities.PrivateDirectory.Ensure(dir);
        return dir;
    }

    private static string NewToken() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    /// <summary>A ticket's contents: what to start, and how this session's environment differs.</summary>
    internal sealed record Ticket(string Target, bool Legacy, Dictionary<string, string> Set, string[] Unset);

    /// <summary>
    /// Writes a Windows ticket and returns the program path that names it, rooted at
    /// <paramref name="launcherPath"/>.
    /// </summary>
    internal static string WriteWindowsTicket(string launcherPath, Ticket ticket)
    {
        SweepIfDue();
        var token = NewToken();
        var file = Path.Combine(Directory, token + ".json");
        File.WriteAllText(file, JsonSerializer.Serialize(ticket), new UTF8Encoding(false));
        var launcherDir = Path.GetDirectoryName(launcherPath)!;
        var junction = Path.Combine(Directory, TicketMarker + token);
        if (OperatingSystem.IsWindows() && WindowsJunction.TryCreate(junction, launcherDir))
            return Path.Combine(junction, Path.GetFileName(launcherPath));
        return Path.Combine(launcherDir, TicketMarker + token, "..", Path.GetFileName(launcherPath));
    }

    /// <summary>
    /// The ticket token in a launcher's program path, or null when the path names no ticket —
    /// which is every ordinary start of the session server.
    /// </summary>
    internal static string? TokenFromProgramPath(string programPath)
    {
        var start = programPath.IndexOf(TicketMarker, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return null;
        start += TicketMarker.Length;
        var end = start;
        while (end < programPath.Length && Uri.IsHexDigit(programPath[end])) end++;
        // Exactly the token NewToken() makes, followed by the path separator of the "..": anything
        // else is a path that merely contains the marker.
        if (end - start != 24 || end >= programPath.Length || programPath[end] is not ('\\' or '/'))
            return null;
        return programPath[start..end];
    }

    /// <summary>Reads and deletes a Windows ticket. Null when it does not exist or cannot be read.</summary>
    internal static Ticket? TakeWindowsTicket(string token)
    {
        var file = Path.Combine(Directory, token + ".json");
        try
        {
            var ticket = JsonSerializer.Deserialize<Ticket>(File.ReadAllText(file));
            return ticket is { Target.Length: > 0 } ? ticket with { Set = ticket.Set ?? [], Unset = ticket.Unset ?? [] } : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
        finally
        {
            try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Removes a Windows ticket's junction. The launcher calls it last, once it no longer needs its
    /// own directory: it was started through the junction, so that is where its runtime looks for
    /// anything it has not loaded yet.
    /// </summary>
    internal static void ReleaseWindowsTicket(string token)
    {
        if (OperatingSystem.IsWindows()) WindowsJunction.TryRemove(Path.Combine(Directory, TicketMarker + token));
    }

    /// <summary>
    /// Writes a Unix launch script for <paramref name="ticket"/> and returns its path. Null when the
    /// ticket cannot be expressed as one (a target whose path contains <c>=</c>, which <c>env</c>
    /// would read as an assignment).
    /// </summary>
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    internal static string? WriteUnixScript(Ticket ticket)
    {
        if (ticket.Target.Contains('=')) return null;
        SweepIfDue();

        var script = new StringBuilder();
        script.Append("#!/bin/sh\n");
        // Single use: the script removes itself before it becomes the target.
        script.Append("rm -f -- \"$0\"\n");
        script.Append("exec env");
        foreach (var name in ticket.Unset)
        {
            if (name.StartsWith('-')) continue;
            script.Append(" -u ").Append(Quote(name));
        }
        foreach (var (name, value) in ticket.Set)
        {
            if (name.StartsWith('-')) continue;
            script.Append(' ').Append(Quote(name + "=" + value));
        }
        script.Append(' ').Append(Quote(ticket.Target)).Append(" \"$@\"\n");

        var file = Path.Combine(Directory, NewToken());
        const UnixFileMode ownerRwx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        using (var stream = new FileStream(file, new FileStreamOptions
               {
                   Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = ownerRwx,
               }))
        {
            var bytes = new UTF8Encoding(false).GetBytes(script.ToString());
            stream.Write(bytes);
        }
        return file;
    }

    private static string Quote(string value) => BeagleTerm.Pty.Transport.PosixShell.Quote(value);

    /// <summary>Whether <paramref name="path"/> is a ticket this type issued.</summary>
    internal static bool IsTicketPath(string path) =>
        path.Contains(TicketMarker, StringComparison.OrdinalIgnoreCase)
        || (s_directory.IsValueCreated && path.StartsWith(s_directory.Value, StringComparison.Ordinal));

    private static void SweepIfDue()
    {
        var now = DateTime.UtcNow.Ticks;
        var last = Interlocked.Read(ref s_lastSweepTicks);
        if (now - last < SweepInterval.Ticks) return;
        if (Interlocked.CompareExchange(ref s_lastSweepTicks, now, last) != last) return;

        try
        {
            var cutoff = DateTime.UtcNow - StaleAfter;
            foreach (var file in System.IO.Directory.EnumerateFiles(Directory))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            // A ticket's junction outlives it when its command never started. Removed as a link, never
            // recursively, which would reach through it into the launcher's own directory.
            if (OperatingSystem.IsWindows())
            {
                foreach (var dir in System.IO.Directory.EnumerateDirectories(Directory, TicketMarker + "*"))
                {
                    try
                    {
                        if (System.IO.Directory.GetLastWriteTimeUtc(dir) < cutoff) WindowsJunction.TryRemove(dir);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

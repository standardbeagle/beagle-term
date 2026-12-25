using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Pty.Transport;
using Microsoft.Data.Sqlite;

namespace BeagleTerm.Store;

/// <summary>Why a database file cannot be used. Only <see cref="Damaged"/> ever lets a file be moved aside.</summary>
public enum StoreFaultCause
{
    /// <summary>The file's own content is broken.</summary>
    Damaged,
    /// <summary>Another program holds it (a lock, or Windows' own sharing rules).</summary>
    Locked,
    /// <summary>The file or its folder may not be written.</summary>
    NotWritable,
    DiskFull,
    /// <summary>A newer build wrote it.</summary>
    SchemaTooNew,
    /// <summary>Anything else: nothing is concluded from it, so nothing is touched.</summary>
    Other,
}

/// <summary>What a database failure means, in one place: for a person (<see cref="WhyOf"/>) and for the code that decides (<see cref="CauseOf"/>).</summary>
public static class StoreFault
{
    /// <summary>The cause in plain words, to follow "because" or a colon.</summary>
    public static string WhyOf(Exception ex) => ex switch
    {
        SessionStoreSchemaTooNewException => "its file was written by a newer version of BeagleTerm",
        StoreDamagedException => "its file is damaged",
        SqliteException { SqliteErrorCode: 13 } => "disk full",
        SqliteException { SqliteErrorCode: 5 or 6 } => "another program is using its file",
        SqliteException { SqliteErrorCode: 3 or 8 } or UnauthorizedAccessException => "its file is read-only",
        FileNotFoundException => "its file is gone",
        SqliteException { SqliteErrorCode: 10 } or IOException => "the disk reports an error",
        SqliteException { SqliteErrorCode: 14 } => "its file can't be opened",
        SqliteException { SqliteErrorCode: 11 or 26 } => "its file is damaged",
        _ => "its file did not take the change",
    };

    /// <summary>
    /// Which cause <paramref name="ex"/>, thrown opening <paramref name="path"/>, is. SQLite says "can't open" and "I/O error"
    /// for a file another program holds, a folder that refuses writes and a full disk alike, so those are asked of the
    /// file system itself. Never for a file this process has open: closing a second handle drops its SQLite locks on Unix.
    /// </summary>
    public static StoreFaultCause CauseOf(Exception ex, string path) => ex switch
    {
        _ when IsDamage(ex) => StoreFaultCause.Damaged,
        SessionStoreSchemaTooNewException => StoreFaultCause.SchemaTooNew,
        SqliteException { SqliteErrorCode: 5 or 6 } => StoreFaultCause.Locked,
        SqliteException { SqliteErrorCode: 13 } => StoreFaultCause.DiskFull,
        SqliteException { SqliteErrorCode: 3 or 8 } => StoreFaultCause.NotWritable,
        SqliteException { SqliteErrorCode: 10 or 14 } or IOException or UnauthorizedAccessException => AskTheFileSystem(ex, path),
        _ => StoreFaultCause.Other,
    };

    /// <summary>The file's content is broken, by SQLite's own word (codes 11 and 26) or a failed check. The file is not touched to find out.</summary>
    internal static bool IsDamage(Exception ex) =>
        ex is StoreDamagedException or SqliteException { SqliteErrorCode: 26 }
        || ex is SqliteException { SqliteErrorCode: 11 } && !IsUnreadableSchema(ex.Message);

    /// <summary>
    /// "malformed database schema (x) - near "STRICT": syntax error": SQLite read the file and did not understand a
    /// table's definition, which a newer build writes as well as damage does. A file that may be healthy is not damaged.
    /// </summary>
    private static bool IsUnreadableSchema(string message) =>
        message.Contains("malformed database schema", StringComparison.Ordinal) && message.Contains(" - ", StringComparison.Ordinal)
        && !message.Contains("invalid rootpage", StringComparison.Ordinal) && !message.Contains("orphan index", StringComparison.Ordinal);

    private static StoreFaultCause AskTheFileSystem(Exception ex, string path)
    {
        if (DiskRoom.IsDiskFull(ex)) return StoreFaultCause.DiskFull;
        if (IsHeldByAnother(ex)) return StoreFaultCause.Locked;
        foreach (var file in new[] { path, path + "-wal", path + "-shm" })
        {
            try { if (File.Exists(file)) using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete)) { } }
            catch (UnauthorizedAccessException) { return StoreFaultCause.NotWritable; }
            catch (IOException held) when (IsHeldByAnother(held)) { return StoreFaultCause.Locked; }
            catch (IOException) { }
        }
        // SQLite needs to make files beside it, so the folder is asked too.
        var probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".beagle-write-{Guid.NewGuid():N}");
        try
        {
            using var f = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            f.Write(new byte[4096]);
            f.Flush(flushToDisk: true);
        }
        catch (UnauthorizedAccessException) { return StoreFaultCause.NotWritable; }
        catch (IOException full) when (DiskRoom.IsDiskFull(full)) { return StoreFaultCause.DiskFull; }
        // A read-only mount, or a folder that could not be made.
        catch (IOException) { return StoreFaultCause.NotWritable; }
        return ex is UnauthorizedAccessException ? StoreFaultCause.NotWritable : StoreFaultCause.Other;
    }

    /// <summary>ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION: Windows only, where opening a file can itself be a lock.</summary>
    internal static bool IsHeldByAnother(Exception ex) =>
        OperatingSystem.IsWindows() && ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33;
}

/// <summary>The database answered, and its check found broken content.</summary>
public sealed class StoreDamagedException(string finding) : Exception($"The database check failed: {finding}");

/// <summary>
/// A database that cannot be opened now, said for the user: what is wrong, with which file, and what to do. The message is
/// made of fixed sentences and the file's own path on this computer, so it may be shown in this computer's window.
/// </summary>
public sealed partial class StoreUnavailableException : Exception
{
    /// <param name="what">What the file holds, as the user knows it: "saved desktops".</param>
    public StoreUnavailableException(StoreFaultCause cause, string path, string what, Exception? inner = null)
        : base(Say(cause, path, what, inner), inner)
    {
        Cause = cause;
        File = path;
    }

    public StoreFaultCause Cause { get; }
    public string File { get; }

    /// <summary>
    /// Whether the user can clear it without starting another version: then it is worth waiting for. A damaged file is reported
    /// here only while another BeagleTerm still uses it.
    /// </summary>
    public bool CanPass => Cause is StoreFaultCause.Locked or StoreFaultCause.NotWritable or StoreFaultCause.DiskFull or StoreFaultCause.Damaged;

    private static string Say(StoreFaultCause cause, string path, string what, Exception? inner)
    {
        var folder = Path.GetDirectoryName(path);
        return cause switch
        {
            StoreFaultCause.Locked => $"BeagleTerm can't open your {what}: another program is using the file {path}. " +
                                      "Close that program; backup, sync and security programs are the usual ones. Nothing in the file was changed.",
            StoreFaultCause.NotWritable => $"BeagleTerm can't write to the folder {folder}, where your {what} are kept. " +
                                           $"Allow your user to change that folder and the file {Path.GetFileName(path)} in it. Nothing was changed.",
            StoreFaultCause.DiskFull => $"The disk is full, so BeagleTerm can't open your {what} in {folder}. Free some space on that disk. Nothing was changed.",
            StoreFaultCause.Damaged => $"The file with your {what} is damaged, and another BeagleTerm is still using it: {path}. " +
                                       "Close the other BeagleTerm windows, so that this one can put it aside.",
            StoreFaultCause.SchemaTooNew => inner?.Message ?? $"Your {what} were written by a newer version of BeagleTerm. Update BeagleTerm.",
            _ => $"BeagleTerm can't open your {what}: {(inner is null ? "the file can't be read" : StoreFault.WhyOf(inner))} ({path}). " +
                 "Update BeagleTerm, or restart this computer, and try again. The file was left as it is.",
        };
    }

    /// <summary>What a server on another host writes to its log and stderr, so that the window reading them back knows the cause.</summary>
    public string LogTag => $"[store:{Cause}]";

    [GeneratedRegex(@"\[store:([A-Za-z]{1,20})\]", RegexOptions.CultureInvariant)]
    private static partial Regex Tag();

    /// <summary>The cause named by <see cref="LogTag"/> somewhere in <paramref name="text"/>. Nothing else of the text is used.</summary>
    public static bool TryParse(string? text, out StoreFaultCause cause)
    {
        cause = default;
        return text is not null && Tag().Match(text) is { Success: true } m
            && Enum.TryParse(m.Groups[1].Value, out cause) && Enum.IsDefined(cause);
    }
}

/// <summary>
/// The line a starting local server prints instead of its socket path while its database keeps it from serving
/// (<c>store-problem: "…"</c>, one JSON string). It is repeated for as long as the server waits: silence means something else.
/// </summary>
public static class StoreProblemLine
{
    private const string Prefix = "store-problem: ";

    public static string Write(string message) => Prefix + JsonSerializer.Serialize(message);

    public static string? Read(string? line)
    {
        if (line is null || !line.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<string>(line[Prefix.Length..]); }
        catch (JsonException) { return null; }
    }
}

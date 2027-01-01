using System.Text.Json;
using BeagleTerm.Utilities;

namespace BeagleTerm.Lifetimes;

/// <summary>The disk did not take a record, so the thing was not made.</summary>
public sealed class LifetimeNotRecordedException(Thing thing, Exception why)
    : IOException($"{thing} was not made: the disk did not take the record of whose it is", why);

/// <summary>
/// The <see cref="LifetimeRecord"/>s of this instance on this host, a small file each. Read from the disk every time: during a live
/// upgrade two servers write here. A record this version does not understand, from a newer one, counts as a disk that does not answer; one
/// that is damaged, as a power cut leaves it, as none.
/// </summary>
public sealed class LifetimeStore(string directory, TimeProvider? time = null, Action<string>? log = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The store of this process, for what has no server at hand; null where nothing is recorded (the window, a test).</summary>
    public static LifetimeStore? Current { get; set; }

    /// <summary>Puts a thing on record that is about to be made. When this throws, it must not be made.</summary>
    /// <exception cref="LifetimeNotRecordedException"/>
    public LifetimeRecord Write(Thing thing, LifetimeOwner owner, LifetimeEnd end, IReadOnlyList<Thing>? needs = null, IReadOnlyList<Thing>? with = null)
    {
        var record = new LifetimeRecord(thing, owner, end, _time.GetUtcNow(), ProcessIdentity.This) { Needs = needs ?? [], With = with ?? [] };
        Write(record);
        return record;
    }

    /// <inheritdoc cref="Write(Thing, LifetimeOwner, LifetimeEnd, IReadOnlyList{Thing}?, IReadOnlyList{Thing}?)"/>
    public void Write(LifetimeRecord record)
    {
        var path = PathOf(record.Thing);
        // Its own name: two servers can write one record at the same moment.
        var fresh = $"{path}.{Guid.NewGuid():N}.new";
        try
        {
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // A terminal does not outlast the power cut that would lose its record.
            OwnerOnlyFile.WriteAllText(fresh, JsonSerializer.Serialize(record), flushToDisk: record.Thing.Kind != ThingKind.Terminal);
            WithReaders(() => File.Move(fresh, path, overwrite: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(fresh); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw new LifetimeNotRecordedException(record.Thing, ex);
        }
    }

    /// <summary>Adds which process a host is, once it has started. It runs by then, so a disk that does not take this is only logged.</summary>
    public void NameProcess(LifetimeRecord record, int pid)
    {
        try { Write(record with { Process = ProcessIdentity.Of(pid) }); }
        catch (LifetimeNotRecordedException) { log?.Invoke($"lifetimes: the process of {record.Thing} could not be added to its record"); }
    }

    /// <summary>The record of a thing; null when it has none that can be read.</summary>
    /// <exception cref="IOException">The disk did not answer.</exception>
    public LifetimeRecord? Get(Thing thing) => Read(PathOf(thing));

    /// <exception cref="IOException">The disk did not answer, so what is missing is not known.</exception>
    public IReadOnlyList<LifetimeRecord> List() =>
        Directory.Exists(directory) ? [.. Directory.EnumerateFiles(directory, "*.json").Select(Read).OfType<LifetimeRecord>()] : [];

    /// <summary>As <see cref="List"/>, without the records that can't be read: for what looks at each by itself, and ends nothing for a missing one.</summary>
    public IEnumerable<LifetimeRecord> Readable()
    {
        if (!Directory.Exists(directory)) yield break;
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            LifetimeRecord? record;
            try { record = Read(path); }
            catch (IOException) { continue; }
            if (record is not null) yield return record;
        }
    }

    /// <summary>Whether it was made is not known, and this server will not learn it: only the next one can find it, or not.</summary>
    public void NoteUnsure(Thing thing) => _unsure[thing] = true;
    public bool IsUnsure(Thing thing) => _unsure.ContainsKey(thing);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Thing, bool> _unsure = new();

    /// <summary>The thing is gone, or was not made. Not deleted, its record is found to be stale later.</summary>
    public void Forget(Thing thing)
    {
        try { WithReaders(() => File.Delete(PathOf(thing))); }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log?.Invoke($"lifetimes: the record of {thing} could not be removed ({ex.GetType().Name})"); }
    }

    /// <summary>The worktree on record that <paramref name="path"/> is in, the innermost; null when it is in none.</summary>
    public Thing? WorktreeHolding(string path)
    {
        for (var at = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); at is not null; at = Path.GetDirectoryName(at))
            if (Thing.Worktree(at) is var tree && File.Exists(PathOf(tree))) return tree;
        return null;
    }

    private string PathOf(Thing thing) => Path.Combine(directory, thing.Id + ".json");

    private LifetimeRecord? Read(string path)
    {
        try
        {
            string text;
            using (var file = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))) text = file.ReadToEnd();
            if (!IsWhole(text)) return null;
            return JsonSerializer.Deserialize<LifetimeRecord>(text) is { Thing.Name: not null, Owner: not null, End: not null, By: not null, Needs: not null, With: not null } record
                ? record : throw new IOException("a record of whose things are has parts missing");
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (UnauthorizedAccessException ex) { throw new IOException("a record of whose things are could not be read", ex); }
        catch (JsonException ex) { throw new IOException("a record of whose things are is from a newer version", ex); }
    }

    private static bool IsWhole(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// Removes what a power cut left of records, and of writing them, when it is older than <paramref name="age"/>; a whole one that is not
    /// understood only after <paramref name="foreign"/>, or a return to an earlier version would stop every clean-up for good. Returns how many.
    /// </summary>
    public int RemoveDamaged(TimeSpan age, TimeSpan foreign)
    {
        if (!Directory.Exists(directory)) return 0;
        var removed = 0;
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            try
            {
                var old = _time.GetUtcNow() - File.GetLastWriteTimeUtc(path);
                if (old < age || (path.EndsWith(".json", StringComparison.Ordinal) && IsWhole(File.ReadAllText(path)) && (old < foreign || IsUnderstood(path)))) continue;
                WithReaders(() => File.Delete(path));
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (removed > 0) log?.Invoke($"lifetimes: {removed} damaged records were removed");
        return removed;
    }

    private bool IsUnderstood(string path)
    {
        try { return Read(path) is not null; }
        catch (IOException ex) { return ex.InnerException is UnauthorizedAccessException; } // not read is not the same as not understood
    }

    /// <summary>Windows neither replaces nor deletes a file somebody has open, and a reader has one open for a moment.</summary>
    private static void WithReaders(Action change)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                change();
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && tries < 20 && (ex is UnauthorizedAccessException or IOException { HResult: unchecked((int)0x80070020) })) { Thread.Sleep(10); }
        }
    }
}

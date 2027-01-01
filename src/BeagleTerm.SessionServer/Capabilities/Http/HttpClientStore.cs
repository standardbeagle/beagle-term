using System.Security.Cryptography;
using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>
/// An answer from the store: what it holds, and what it could not read (never fatal). <c>Unavailable</c>: the file may
/// be perfectly good and only could not be opened now (locked, no permission), so nothing may be written in its place.
/// </summary>
internal sealed record HttpStoreList<T>(IReadOnlyList<T> Items, string? Problem, bool Unavailable = false);

/// <summary>
/// Why a save or delete was refused, as an allowlisted message; null on success. <c>Redacted</c> names
/// the typed credentials that were blanked: in a collection <c>"&lt;request&gt;: Authorization header"</c>, in
/// an environment the variable.
/// </summary>
internal sealed record HttpStoreOutcome(string? Error, string? Preserved = null, IReadOnlyList<string>? Redacted = null)
{
    public static readonly HttpStoreOutcome Ok = new((string?)null);
}

/// <summary>
/// Collections and environments of the HTTP client, kept on the host that runs the session, in
/// <c>BeagleTermPaths.HttpClientDirectory</c> (per instance): <c>collections.json</c> and
/// <c>environments.json</c>, each <c>{ "version": 1, "items": [...] }</c>.
///
/// <para>
/// Bounded before anything is allocated from it: a file larger than <see cref="MaxFileBytes"/> is
/// not read; counts and name lengths are capped on save. Writes are temp + flush + rename, so a
/// crash leaves the old file or the new one, never half of one. A file that cannot be read is
/// reported (<c>problem</c>) and nothing breaks; the next save moves it aside as
/// <c>&lt;name&gt;.bad-&lt;stamp&gt;</c> rather than overwrite what the user had, and is refused when the file
/// could not be opened at all or not be moved.
/// </para>
/// <para>
/// A secret's VALUE is refused on save: an environment stores <c>{{secret:NAME}}</c>, and the value is
/// resolved at send time from the host's leases. The check is against every value this host holds.
/// A typed credential is blanked on save (<see cref="HttpCredentials"/>). One that stands in
/// <c>environments.json</c> already, written by hand or by an earlier version, is the user's and stays.
/// </para>
/// </summary>
internal sealed class HttpClientStore
{
    internal const long MaxFileBytes = 4 * 1024 * 1024;
    internal const int MaxCollections = 100;
    internal const int MaxItemsPerCollection = 500;
    internal const int MaxEnvironments = 50;
    internal const int MaxVariables = 500;
    internal const int MaxNameChars = 200;

    internal const string CollectionsFile = "collections.json";
    internal const string EnvironmentsFile = "environments.json";

    private const string NotRead = "The saved file could not be read just now; nothing was saved. Try again";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _directory;
    private readonly Func<string, bool> _containsSecretValue;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();

    private sealed record FileShape<T>(int Version, List<T> Items);

    public HttpClientStore(string directory, Func<string, bool>? containsSecretValue = null, TimeProvider? time = null)
    {
        _directory = directory;
        _containsSecretValue = containsSecretValue ?? Secrets.SecretText.ContainsHeldValue;
        _time = time ?? TimeProvider.System;
    }

    public HttpStoreList<HttpCollection> ListCollections()
    {
        lock (_gate) return Read<HttpCollection>(CollectionsFile);
    }

    public HttpStoreList<HttpEnvironment> ListEnvironments()
    {
        lock (_gate) return Read<HttpEnvironment>(EnvironmentsFile);
    }

    public HttpEnvironment? FindEnvironment(string name)
    {
        lock (_gate) return Read<HttpEnvironment>(EnvironmentsFile).Items.FirstOrDefault(e => e.Name == name);
    }

    public HttpStoreOutcome SaveCollection(HttpCollection collection)
    {
        if (ValidateName(collection.Name) is { } bad) return new(bad);
        if (collection.Items.Count > MaxItemsPerCollection) return new($"A collection holds at most {MaxItemsPerCollection} requests");
        foreach (var item in collection.Items)
        {
            if (ValidateName(item.Name) is { } badItem) return new(badItem);
            if (item.Folder.Length > MaxNameChars * 4) return new("Folder path is too long");
        }
        if (AnyString(JsonSerializer.SerializeToElement(collection, Json), _containsSecretValue))
            return new("This collection contains a secret's value; refer to it as {{secret:NAME}} instead");
        // A typed credential is never written to the file: blanked and marked, and the caller is told
        // which (HttpCredentials is the one rule; a {{secret:NAME}} reference is kept).
        var redacted = new List<string>();
        var withIds = collection with
        {
            Items = collection.Items.Select(i =>
            {
                var safe = HttpCredentials.ForPersistence(i.Request);
                foreach (var field in safe.RedactedFields ?? []) redacted.Add($"{i.Name}: {field}");
                return (string.IsNullOrEmpty(i.Id) ? i with { Id = Guid.NewGuid().ToString("N") } : i) with { Request = safe };
            }).ToList(),
        };
        var outcome = Upsert(CollectionsFile, withIds, c => c.Name, MaxCollections);
        return outcome.Error is null && redacted.Count > 0 ? outcome with { Redacted = redacted } : outcome;
    }

    /// <summary>
    /// Puts one request into a collection, over the one of the same name. The rest of the collection is
    /// read here: a window's copy of it can be old, or empty when its listing has not arrived.
    /// </summary>
    public HttpStoreOutcome SaveRequest(string collection, HttpCollectionItem item)
    {
        lock (_gate)
        {
            var current = Read<HttpCollection>(CollectionsFile);
            // Not "an empty collection": the save below reads the file again, and by then it may open.
            if (current.Unavailable) return new(NotRead);
            var items = current.Items.FirstOrDefault(c => c.Name == collection)?.Items.ToList() ?? [];
            var at = items.FindIndex(i => i.Name == item.Name);
            if (at < 0) items.Add(item);
            else items[at] = item with { Id = items[at].Id, Folder = item.Folder.Length > 0 ? item.Folder : items[at].Folder };
            var outcome = SaveCollection(new HttpCollection { Name = collection, Items = items });
            // What the others list already was reported when it was blanked.
            var known = items.Where(i => i.Name != item.Name)
                .SelectMany(i => (i.Request.RedactedFields ?? []).Select(field => $"{i.Name}: {field}")).ToHashSet(StringComparer.Ordinal);
            var redacted = outcome.Redacted?.Where(r => !known.Contains(r)).ToList();
            return outcome with { Redacted = redacted is { Count: > 0 } ? redacted : null };
        }
    }

    public HttpStoreOutcome SaveEnvironment(HttpEnvironment environment)
    {
        if (ValidateName(environment.Name) is { } bad) return new(bad);
        if (environment.Variables.Count > MaxVariables) return new($"An environment holds at most {MaxVariables} variables");
        foreach (var v in environment.Variables)
            if (v.Name.Length == 0 || v.Name.Length > MaxNameChars) return new("Every variable needs a name of at most 200 characters");
        if (AnyString(JsonSerializer.SerializeToElement(environment, Json), _containsSecretValue))
            return new("This environment contains a secret's value; refer to it as {{secret:NAME}} instead");
        var safe = HttpCredentials.ForPersistence(environment);
        var redacted = safe.Variables.Zip(environment.Variables).Where(v => v.First.Value != (v.Second.Value ?? ""))
            .Select(v => v.First.Name).Distinct(StringComparer.Ordinal).ToList();
        lock (_gate)
        {
            var current = Read<HttpEnvironment>(EnvironmentsFile);
            if (current.Unavailable) return new(NotRead);
            var saved = current.Items.FirstOrDefault(e => e.Name == environment.Name);
            if (WithSavedValues(safe, environment, saved, out var unmatched) is not { } whole)
                return new($"{unmatched} was listed without its value, and no saved variable matches it; nothing was saved. Keep its name and environment, or give its value as {{{{secret:NAME}}}}");
            var outcome = Upsert(EnvironmentsFile, whole, e => e.Name, MaxEnvironments);
            return outcome.Error is null && redacted.Count > 0 ? outcome with { Redacted = redacted } : outcome;
        }
    }

    /// <summary>
    /// A variable that came blank and marked, as a listing gives it, was not changed by the caller: what the
    /// file holds for it stays. Null when the file holds no such variable, or several that can't be told
    /// apart any more (renamed, one of them removed or moved): blank would lose a value nobody meant to drop.
    /// </summary>
    private static HttpEnvironment? WithSavedValues(HttpEnvironment safe, HttpEnvironment given, HttpEnvironment? saved, out string? unmatched)
    {
        unmatched = null;
        var held = (saved?.Variables ?? []).Where(v => v?.Name is not null).ToLookup(v => v.Name, StringComparer.Ordinal);
        var came = given.Variables.ToLookup(v => v.Name, StringComparer.Ordinal);
        var taken = new Dictionary<string, int>(StringComparer.Ordinal);
        var variables = new List<HttpKeyValue>(safe.Variables.Count);
        foreach (var (variable, original) in safe.Variables.Zip(given.Variables))
        {
            var at = taken.GetValueOrDefault(variable.Name);
            taken[variable.Name] = at + 1;
            if (original is not { Redacted: true, Value: null or "" })
            {
                variables.Add(variable);
                continue;
            }
            var (old, now) = (held[variable.Name].ToList(), came[variable.Name].ToList());
            if (old.Count != now.Count || (old.Count > 1 && !old.Select(v => v.Enabled).SequenceEqual(now.Select(v => v.Enabled))))
            {
                unmatched = variable.Name;
                return null;
            }
            variables.Add(variable with { Value = old[at].Value ?? "", Redacted = old[at].Redacted });
        }
        return safe with { Variables = variables };
    }

    public HttpStoreOutcome DeleteCollection(string name) => Delete<HttpCollection>(CollectionsFile, c => c.Name == name);

    public HttpStoreOutcome DeleteEnvironment(string name) => Delete<HttpEnvironment>(EnvironmentsFile, e => e.Name == name);

    /// <summary>Every string in the tree, unescaped — a check on serialized text would miss an escaped value.</summary>
    private static bool AnyString(JsonElement e, Func<string, bool> test) => e.ValueKind switch
    {
        JsonValueKind.String => test(e.GetString()!),
        JsonValueKind.Object => e.EnumerateObject().Any(p => AnyString(p.Value, test)),
        JsonValueKind.Array => e.EnumerateArray().Any(v => AnyString(v, test)),
        _ => false,
    };

    private static string? ValidateName(string name) =>
        string.IsNullOrWhiteSpace(name) || name.Length > MaxNameChars ? "A name is required (at most 200 characters)" : null;

    private HttpStoreOutcome Upsert<T>(string file, T item, Func<T, string> nameOf, int max)
    {
        lock (_gate)
        {
            var current = Read<T>(file);
            if (current.Unavailable) return new(NotRead);
            var preserved = current.Problem is null ? null : MoveAside(file);
            if (current.Problem is not null && preserved is null)
                return new($"{file} cannot be read and could not be moved aside; nothing was saved");
            var items = current.Problem is null ? current.Items.ToList() : [];
            var index = items.FindIndex(i => nameOf(i) == nameOf(item));
            if (index >= 0) items[index] = item;
            else if (items.Count >= max) return new($"At most {max} can be saved");
            else items.Add(item);
            return Write(file, items) is { } error ? new(error, preserved) : new(null, preserved);
        }
    }

    private HttpStoreOutcome Delete<T>(string file, Predicate<T> match)
    {
        lock (_gate)
        {
            var current = Read<T>(file);
            if (current.Problem is not null) return new("The saved file could not be read; nothing was deleted");
            var items = current.Items.ToList();
            if (items.RemoveAll(match) == 0) return new("Not found");
            return Write(file, items) is { } error ? new(error) : HttpStoreOutcome.Ok;
        }
    }

    private HttpStoreList<T> Read<T>(string file)
    {
        var path = Path.Combine(_directory, file);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return new([], null);
            if (info.Length > MaxFileBytes) return new([], $"{file} is larger than {MaxFileBytes / (1024 * 1024)} MB and was not read");
            var shape = JsonSerializer.Deserialize<FileShape<T>>(File.ReadAllBytes(path), Json);
            if (shape?.Items is null || shape.Version != 1) return new([], $"{file} is not a file this version can read");
            return new(shape.Items, null);
        }
        catch (JsonException)
        {
            return new([], $"{file} is not valid JSON");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[http] could not read {file}: {ex.GetType().Name}");
            return new([], $"{file} could not be read", Unavailable: true);
        }
    }

    /// <summary>Keeps an unreadable file under another name; returns that name, or null when it could not.</summary>
    private string? MoveAside(string file)
    {
        var path = Path.Combine(_directory, file);
        var aside = $"{file}.bad-{_time.GetUtcNow():yyyyMMddHHmmss}";
        try
        {
            if (!File.Exists(path)) return null;
            File.Move(path, Path.Combine(_directory, aside), overwrite: false);
            ServerLog.Log($"[http] moved unreadable {file} aside as {aside}");
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[http] could not move {file} aside: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Temp + flush + rename. Returns an allowlisted error, or null.</summary>
    private string? Write<T>(string file, List<T> items)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new FileShape<T>(1, items), Json);
        if (bytes.Length > MaxFileBytes) return $"Saving this would make {file} larger than {MaxFileBytes / (1024 * 1024)} MB";

        var path = Path.Combine(_directory, file);
        var temp = Path.Combine(_directory, $"{file}.tmp-{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}");
        try
        {
            BeagleTerm.Utilities.PrivateDirectory.Ensure(_directory);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            SharedFile.Replace(temp, path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"[http] could not write {file}: {ex.GetType().Name}: {ex.Message}");
            try { File.Delete(temp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
            return $"{file} could not be written (is the disk full?)";
        }
    }
}

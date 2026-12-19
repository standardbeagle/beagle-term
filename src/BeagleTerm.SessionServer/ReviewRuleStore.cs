using System.Text.Json;
using BeagleTerm.Review;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer;

/// <summary>
/// The user's standing answers for BeagleTerm's reviews — "always allow this in this project", "always ask" — on the
/// host whose agents they are about: <c>&lt;data dir&gt;/review-rules.json</c>. Each covers one exact request in one
/// project (<see cref="ReviewVerdict.Fingerprint"/>), is made from the request the daemon holds and never from text a
/// client sends, and only a window may add or remove one (<see cref="AcpRpcHandler"/>). Settings lists them all.
/// Bounded; a full store refuses a new rule rather than quietly forgetting an "always ask".
/// </summary>
internal sealed class ReviewRuleStore
{
    internal const int MaxRules = 1000;
    private const long MaxBytes = 2 * 1024 * 1024;
    private const int Version = 1;

    internal sealed record Rule(string Id, string Project, string Key, string Subject, string Answer, DateTime At);
    private sealed record Doc(int Version, List<Rule>? Rules);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string? _path;
    private List<Rule> _rules = [];

    public ReviewRuleStore(string? path)
    {
        _path = path;
        if (path is not null) _rules = Load(path);
    }

    public IReadOnlyList<Rule> All { get { lock (_lock) return [.. _rules]; } }

    public ReviewRuleAnswer? For(string chatCwd, string key)
    {
        lock (_lock) if (_rules.Count == 0) return null;
        if (ActionReviewer.ProjectOf(chatCwd) is not { } project) return null;
        lock (_lock)
            return _rules.Find(r => r.Key == key && r.Project == project)?.Answer switch
            {
                "allow" => ReviewRuleAnswer.Allow, "ask" => ReviewRuleAnswer.Ask, _ => null,
            };
    }

    /// <summary>Keeps the answer; null with the reason when it could not be kept (a rule that is not on disk is not a rule).</summary>
    public (Rule? Kept, string? Problem) Add(string chatCwd, ReviewVerdict verdict, ReviewRuleAnswer answer)
    {
        if (verdict.Fingerprint is not { } key || ActionReviewer.ProjectOf(chatCwd) is not { } project)
            return (null, "BeagleTerm could not read this request fully, so it can't be remembered");
        lock (_lock)
        {
            var next = _rules.Where(r => !(r.Key == key && r.Project == project)).ToList();
            if (next.Count >= MaxRules) return (null, "There are too many remembered answers. Remove some in Settings");
            var subject = verdict.Subject ?? key;
            var rule = new Rule(Guid.NewGuid().ToString("N")[..12], project, key, subject.Length > 500 ? subject[..500] + "…" : subject,
                answer == ReviewRuleAnswer.Allow ? "allow" : "ask", DateTime.UtcNow);
            next.Add(rule);
            if (!Save(next)) return (null, "The answer could not be saved");
            _rules = next;
            return (rule, null);
        }
    }

    public bool Remove(string id)
    {
        lock (_lock)
        {
            var next = _rules.Where(r => r.Id != id).ToList();
            if (next.Count == _rules.Count || !Save(next)) return false;
            _rules = next;
            return true;
        }
    }

    private static List<Rule> Load(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return [];
            if (info.Length > MaxBytes) { ServerLog.Log($"review rules: {path} is over {MaxBytes} bytes; ignored, so everything it covered is reviewed afresh"); return []; }
            var doc = JsonSerializer.Deserialize<Doc>(SharedFile.ReadAllText(path), Json);
            if (doc is null || doc.Version != Version) { ServerLog.Log($"review rules: {path} is version {doc?.Version}; ignored"); return []; }
            return (doc.Rules ?? []).Where(r => r is { Id.Length: > 0, Project.Length: > 0, Key.Length: > 0, Answer: "allow" or "ask" }).Take(MaxRules).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            ServerLog.Log($"review rules: {path} could not be read: {ex.GetType().Name}; nothing is remembered");
            return [];
        }
    }

    private bool Save(List<Rule> rules)
    {
        if (_path is null) return true;
        var tmp = _path + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(JsonSerializer.SerializeToUtf8Bytes(new Doc(Version, rules), Json));
                fs.Flush(flushToDisk: true);
            }
            SharedFile.Replace(tmp, _path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ServerLog.Log($"review rules: {_path} could not be written: {ex.GetType().Name}");
            try { File.Delete(tmp); } catch (Exception) { /* nothing more to do */ }
            return false;
        }
    }
}

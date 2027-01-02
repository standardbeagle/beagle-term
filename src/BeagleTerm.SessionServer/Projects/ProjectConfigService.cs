using BeagleTerm.SessionServer.Posts;
using System.Text;
using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Projects;

/// <summary>
/// A repository's BeagleTerm config as this host's daemon sees it now: the files, what they say, and
/// whether the user trusts these exact bytes (<see cref="Trust"/>). Only a <c>trusted</c> config is
/// applied; every other state is shown (<c>bctl project config</c>, the trust notice) and ignored.
/// </summary>
internal sealed record ProjectConfigView(string Root, ProjectConfigFiles Files, ParsedConfig Parsed, string Trust)
{
    /// <summary>The user's own config (<c>~/.beagleterm/config</c>): trusted because it is theirs, never asked about.</summary>
    public bool IsUser => Trust == ProjectConfigService.TrustUser;

    public bool Applies => Trust is ProjectConfigService.TrustTrusted or ProjectConfigService.TrustUser;

    /// <summary>The recognizers this config contributes, with where a relative adapter path is taken from.</summary>
    public IEnumerable<Checks.ConfiguredRecognizer> Configured() =>
        Parsed.Recognizers.Select(r => new Checks.ConfiguredRecognizer(r, IsUser ? "user" : "project", IsUser ? Files.Directory : Root));

    public IEnumerable<ProjectConfigError> Errors => Files.Errors.Concat(Parsed.Errors);

    public object Wire() => new
    {
        repoRoot = IsUser ? null : Root,
        configDir = Files.Directory,
        exists = Files.Exists,
        files = Files.Files.Select(f => new { name = f.Name, bytes = f.Bytes }).ToArray(),
        hash = Files.Hash,
        trust = Trust,
        applies = Applies,
        errors = Errors.Select(e => new { file = e.File, line = e.Line, message = e.Message, text = e.ToString() }).ToArray(),
        recognizers = Parsed.Recognizers.Select(r => r.Wire(IsUser ? "user" : "project")).ToArray(),
        dock = Parsed.Dock.Select(d => d.Wire(IsUser ? "user" : "project")).ToArray(),
        layouts = Parsed.Layouts.Select(l => l.Wire()).ToArray(),
        reserved = Parsed.Reserved.Select(s => s.Wire()).ToArray(),
    };
}

/// <summary>
/// Project-scoped tool config (docs/features/project-config.md): <c>&lt;repo&gt;/.beagleterm/*.kdl</c>, found
/// by the repository root the daemon already identifies, read and decided HERE — on the host that owns the
/// repository — and trusted on first use.
///
/// <para>
/// Trust. A config is applied only when the user trusted its exact bytes (<see cref="ProjectTrustStore"/>,
/// keyed by root and SHA-256 of the files). The first time this daemon sees a config it has no answer for
/// — a terminal opened in the repository, a check ran there, or a client asked (<c>project.config</c>) — it
/// posts ONE notice to that project's queue (<see cref="NoticeCategory"/>, key <see cref="NoticeKey"/>):
/// what the files are, what they would run, Trust / Ignore. Pressing is <c>notice.action</c>, a window's
/// act only, so no agent can trust a config for the user. Until it is pressed the config is ignored and
/// the notice sits in the project's queue under Needs you; that is the visible side of "ignored", never a
/// silent pass. A changed file is a new hash: untrusted, asked again.
/// </para>
/// <para>
/// Reading is cached per root and re-checked at most every <see cref="RecheckInterval"/> (a directory
/// listing; the files are read again only when a name, size or time changed). Never throws.
/// </para>
/// </summary>
internal sealed partial class ProjectConfigService
{
    internal const string TrustNone = "none";
    internal const string TrustTrusted = ProjectTrustStore.Trusted;
    internal const string TrustDeclined = ProjectTrustStore.Declined;
    internal const string TrustUntrusted = "untrusted";
    /// <summary>The user's own config: applied without asking.</summary>
    internal const string TrustUser = "user";

    internal const string NoticeCategory = "beagleterm.config";
    internal const string NoticeKey = "beagleterm.project-config";
    internal const string TrustAction = "trust";
    internal const string IgnoreAction = "ignore";
    internal const int MaxCached = 256;
    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromSeconds(2);

    [GeneratedRegex("^- config hash `([0-9a-f]{16})`$", RegexOptions.Multiline)]
    private static partial Regex HashMarker();

    private sealed class Entry
    {
        public required string? Fingerprint;
        public required ProjectConfigFiles Files;
        public required ParsedConfig Parsed;
        /// <summary>An answer to the question as it was before does not trust this config (<see cref="EarlierQuestionLeftOut"/>).</summary>
        public required bool AskOnceMore;
        public required long CheckedAt;
        public string? ProjectKey;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.Ordinal);
    private readonly HashSet<(string Root, string Hash)> _asked = [];
    private readonly ProjectTrustStore _trust;
    private readonly PostStore? _notices;
    private readonly ProjectRegistry? _registry;
    private readonly TimeProvider _time;
    private readonly string? _userDirectory;

    /// <param name="userDirectory">The user's own config directory (<c>BeagleTermPaths.UserToolConfigDirectory</c>); null reads none.</param>
    public ProjectConfigService(ProjectTrustStore trust, PostStore? notices = null, ProjectRegistry? registry = null, TimeProvider? time = null,
        string? userDirectory = null)
    {
        _trust = trust;
        _notices = notices;
        _registry = registry;
        _time = time ?? TimeProvider.System;
        _userDirectory = userDirectory;
    }

    /// <summary>The repository a directory is in (the daemon's shared cache when wired). Never throws.</summary>
    internal Func<string?, RepoIdentity> ResolveRepo { get; set; } = _ => RepoIdentity.NoRepo;

    internal ProjectTrustStore TrustStore => _trust;

    /// <summary>
    /// The config of the repository <paramref name="path"/> is in, or null when it is in none. With
    /// <paramref name="ask"/>, an unanswered config raises its trust notice (once per root and hash).
    /// </summary>
    public ProjectConfigView? ForPath(string? path, bool ask = true)
    {
        if (string.IsNullOrEmpty(path)) return null;
        RepoIdentity id;
        try { id = ResolveRepo(path); }
        catch (Exception) { return null; }
        return ForIdentity(path, id, ask);
    }

    /// <summary><see cref="ForPath"/> for an identity already read.</summary>
    public ProjectConfigView? ForIdentity(string? path, RepoIdentity id, bool ask = true)
    {
        if (id.State != RepoIdentityStates.Repo || string.IsNullOrEmpty(id.Root)) return null;
        var view = ForRoot(id.Root, ProjectRegistry.KeyOf(id, path));
        if (ask && view.Trust == TrustUntrusted)
        {
            try { Ask(view, id, path); }
            catch (Exception ex) { ServerLog.Log($"project config: trust notice for {view.Root} not posted ({ex.GetType().Name})"); }
        }
        return view;
    }

    /// <summary>The config at <paramref name="root"/> (a repository's working-tree root), read through the cache.</summary>
    public ProjectConfigView ForRoot(string root, string? projectKey = null)
    {
        var entry = Cached(root, Path.Combine(root, ProjectConfigFiles.DirectoryName), projectKey);
        return new ProjectConfigView(root, entry.Files, entry.Parsed, TrustOf(root, entry));
    }

    /// <summary>The user's own config, or null when this daemon reads none. Never asked about: it is the user's.</summary>
    public ProjectConfigView? UserConfig()
    {
        if (_userDirectory is null) return null;
        var entry = Cached("user:" + _userDirectory, _userDirectory, null);
        return new ProjectConfigView(_userDirectory, entry.Files, entry.Parsed, entry.Files is { Hash: null, Incomplete: false } ? TrustNone : TrustUser);
    }

    /// <summary>
    /// The config recognizers that apply to a command run in <paramref name="cwd"/>, in precedence order: the
    /// repository's when the user trusted it, then the user's. The built-in table comes after all of them
    /// (<see cref="Checks.CheckRecognizer"/>). A config with no answer raises its question here too — a check
    /// ran in its repository — and contributes nothing until it is trusted.
    /// </summary>
    public IReadOnlyList<Checks.ConfiguredRecognizer> RecognizersFor(string? cwd) => RecognizersFor(cwd, ask: true);

    /// <summary>The same list; with <paramref name="ask"/> false an unanswered config is left out without a question.</summary>
    public IReadOnlyList<Checks.ConfiguredRecognizer> RecognizersFor(string? cwd, bool ask)
    {
        var list = new List<Checks.ConfiguredRecognizer>();
        if (ForPath(cwd, ask) is { Applies: true } project) list.AddRange(project.Configured());
        if (UserConfig() is { Applies: true } user) list.AddRange(user.Configured());
        return list;
    }

    /// <summary>
    /// The <c>dock</c> lines that apply in <paramref name="cwd"/>: the user's first, since how their own dock looks is
    /// theirs to say, then a trusted project's. Never raises the trust question: a dock redraws all the time.
    /// </summary>
    public IReadOnlyList<DockLine> DockLinesFor(string? cwd)
    {
        var list = new List<DockLine>();
        if (UserConfig() is { Applies: true } user) list.AddRange(user.Parsed.Dock);
        if (ForPath(cwd, ask: false) is { Applies: true } project) list.AddRange(project.Parsed.Dock);
        return list;
    }

    /// <summary>The config at <paramref name="root"/> was just written here: the next look reads it, however recent the last one was.</summary>
    public void Written(string root)
    {
        lock (_lock)
            if (_cache.TryGetValue(root, out var cached)) { cached.CheckedAt = _time.GetTimestamp() - (long)(RecheckInterval.TotalSeconds * 2 * _time.TimestampFrequency); cached.Fingerprint = null; }
    }

    private Entry Cached(string key, string dir, string? projectKey)
    {
        lock (_lock)
        {
            var now = _time.GetTimestamp();
            if (!_cache.TryGetValue(key, out var cached) || _time.GetElapsedTime(cached.CheckedAt, now) >= RecheckInterval)
            {
                var fingerprint = ProjectConfigFiles.Fingerprint(dir);
                if (cached is { Files.Incomplete: false } && cached.Fingerprint == fingerprint) cached.CheckedAt = now;
                else
                {
                    var files = fingerprint is null ? ProjectConfigFiles.None(dir) : ProjectConfigFiles.Read(dir);
                    var wasIncomplete = cached is { Files.Incomplete: true };
                    var parsed = files.Files.Count == 0 ? ParsedConfig.Empty : ProjectConfigParser.Parse(files.Files);
                    cached = new Entry
                    {
                        Fingerprint = fingerprint,
                        Files = files,
                        Parsed = parsed,
                        AskOnceMore = EarlierQuestionLeftOut(files, parsed),
                        CheckedAt = now,
                        ProjectKey = cached?.ProjectKey,
                    };
                    _cache[key] = cached;
                    if (files.Incomplete && !wasIncomplete) ServerLog.Log($"project config: {dir} could not be read whole, so it is not applied; reading it again at the next look");
                    if (files.Hash is not null) ServerLog.Log($"project config: {dir}: {files.Files.Count} file(s), hash {files.Hash[..16]}");
                    while (_cache.Count > MaxCached)
                        _cache.Remove(_cache.MinBy(kv => kv.Value.CheckedAt).Key);
                }
            }
            if (projectKey is not null) cached.ProjectKey = projectKey;
            return cached;
        }
    }

    private string TrustOf(string root, Entry entry) =>
        entry.Files.Incomplete ? TrustUntrusted // bytes nobody has seen: not trusted, and not asked about until they are read
        : entry.Files.Hash is not { } hash ? TrustNone
        : _trust.AnswerFor(root, hash) switch
        {
            { Decision: ProjectTrustStore.Trusted, Question: < ProjectTrustStore.CompleteQuestion } when entry.AskOnceMore => TrustUntrusted,
            { Decision: ProjectTrustStore.Trusted } => TrustTrusted,
            { Decision: ProjectTrustStore.Declined } => TrustDeclined,
            _ => TrustUntrusted,
        };

    /// <summary>
    /// A terminal opened in <paramref name="path"/>: a config there with no answer raises its question now,
    /// not when it first matters. Off the caller's thread; never throws.
    /// </summary>
    public void Observe(string? path, RepoIdentity identity)
    {
        if (identity.State != RepoIdentityStates.Repo || string.IsNullOrEmpty(identity.Root)) return;
        _ = Task.Run(() =>
        {
            try { ForIdentity(path, identity, ask: true); }
            catch (Exception ex) { ServerLog.Log($"project config: {identity.Root} not read ({ex.GetType().Name})"); }
        });
    }

    /// <summary>
    /// Forgets this host's answer for <paramref name="root"/> and that it was asked, so the next look posts
    /// the question again. Never trusts anything: a forgotten answer is untrusted.
    /// </summary>
    public void ForgetAnswer(string root)
    {
        _trust.Forget(root);
        lock (_lock) _asked.RemoveWhere(a => a.Root == root);
        ServerLog.Log($"project config: answer for {root} forgotten; it will be asked again");
    }

    // ---- the question --------------------------------------------------------------------------------

    private void Ask(ProjectConfigView view, RepoIdentity id, string? path)
    {
        if (_notices is null || view.Files.Hash is not { } hash) return;
        var key = ProjectRegistry.KeyOf(id, path);
        if (key is null) return;
        var short16 = hash[..16];
        lock (_lock)
        {
            if (!_asked.Add((view.Root, hash))) return;
            if (_asked.Count > MaxCached * 4) _asked.Clear();
        }
        var question = QuestionFor(view, short16);
        // Asked by an earlier daemon and still waiting in the queue: not asked again (re-posting would mark it
        // unread), unless that daemon asked it in other words. One already pressed is no longer a question, and these bytes have no answer.
        if (_notices.List(key).Any(n => IsOurs(n) && n.Pressed is null && Asked(n, question)))
            return;
        var name = _registry?.Get(key)?.Name ?? ProjectRegistry.NameOf(id, null);
        _notices.Add(new Post("", key, name, "action", "warning", NoticeCategory, NoticeKey,
            question.Title, question.Body,
            null,
            [.. question.CanTrust ? [new PostAction(TrustAction, "Trust", "event")] : Array.Empty<PostAction>(), new PostAction(IgnoreAction, "Ignore", "event")],
            new PostFrom(null, "BeagleTerm", null), default, default, null, null));
        ServerLog.Log($"project config: asked to trust {view.Root} (hash {short16})");
    }

    /// <summary>The daemon's own notice: no terminal posted it, so no agent can have replaced it.</summary>
    private static bool IsOurs(Post n) => n.From.ProcessId is null && n.Category == NoticeCategory && n.Key == NoticeKey;

    /// <summary>The question about one config. Without <see cref="CanTrust"/> it could not be shown whole, and offers no Trust.</summary>
    private sealed record Question(string Title, string Body, bool CanTrust);

    private static Question QuestionFor(ProjectConfigView view, string short16)
    {
        var body = QuestionBody(view, short16);
        return Encoding.UTF8.GetByteCount(body) <= PostRpcHandler.MaxBodyBytes
            ? new("Trust this project's BeagleTerm config?", body, true)
            : new("This project's BeagleTerm config is too large to trust", TooLargeBody(view, short16), false);
    }

    /// <summary>
    /// Whether a notice asked exactly <paramref name="question"/>. The repository's folder is left out: the checkouts of one project
    /// share the question's place, and an answer is for each that has the same files.
    /// </summary>
    private static bool Asked(Post n, Question question) =>
        n.Body is { } body && RepositoryLine().Replace(body, "", 1) == RepositoryLine().Replace(question.Body, "", 1);

    // What a repository wrote never begins a line: Visible leaves it no line break.
    [GeneratedRegex("^- Repository: .*\n", RegexOptions.Multiline)]
    private static partial Regex RepositoryLine();

    private static StringBuilder QuestionHead(ProjectConfigView view, string short16)
    {
        var sb = new StringBuilder();
        sb.Append("This repository ships BeagleTerm config in `").Append(ProjectConfigFiles.DirectoryName).Append("/`. ")
          .Append("It is **ignored until you trust it**.\n\n");
        sb.Append("- Repository: ").Append(Whole(view.Root)).Append('\n');
        sb.Append("- Files: ").Append(string.Join(", ", view.Files.Files.Select(f => Whole(f.Name)))).Append('\n');
        return sb.Append("- config hash `").Append(short16).Append("`\n\n");
    }

    private static string TooLargeBody(ProjectConfigView view, string short16) =>
        QuestionHead(view, short16)
            .Append("**It cannot be trusted from here**: what it asks for is too long to show you whole. It has ")
            .Append(view.Parsed.Recognizers.Count).Append(" recognizers, ").Append(view.Parsed.Layouts.Count).Append(" desktop layouts, ")
            .Append(view.Parsed.Dock.Count).Append(" dock lines and ").Append(view.Parsed.Reserved.Count).Append(" sections for a later version.\n\n")
            .Append("To use it, make it shorter: move long commands into a script in the repository, or keep fewer recognizers. ")
            .Append("You are asked again when the files change. `bctl project config` shows all of it.")
            .ToString();

    /// <summary>
    /// What the user decides on: everything that trusting allows, whole (<see cref="Whole"/>). What is left out or cut here would be
    /// trusted unseen; errors allow nothing, so only they are shortened.
    /// </summary>
    internal static string QuestionBody(ProjectConfigView view, string short16)
    {
        const int MaxErrors = 20;
        var sb = QuestionHead(view, short16);
        var execs = view.Parsed.Recognizers.Where(r => r.Parser.Type == RecognizerParser.Exec).ToList();
        if (execs.Count > 0)
        {
            sb.Append("**Commands it would run (").Append(execs.Count).Append(")** after a matching check ends — as you, on this host, never through a shell:\n\n");
            foreach (var r in execs)
                sb.Append("- ").Append(Whole(r.Parser.CommandLine)).Append(" (recognizer ").Append(Whole(r.Name))
                  .Append(", for ").Append(ChecksOf(r)).Append(")\n");
            sb.Append('\n');
        }
        // Text from the repository that is no plain name (ProjectConfigParser.IsName) stands only in list items: in a paragraph,
        // a "$$" in it would begin a formula that swallows what follows.
        foreach (var l in view.Parsed.Layouts)
        {
            sb.Append("**Desktop layout ").Append(Whole(l.Name)).Append("**, when someone opens it:\n\n- from the file ").Append(Whole(l.File)).Append('\n');
            foreach (var t in l.Tiles)
            {
                sb.Append("- ");
                if (t.Kind == LayoutTile.Terminal)
                    sb.Append(t.Waits ? "waits for Start: " : "**starts at once**: ").Append(Whole(t.CommandLine));
                else if (t.Shows is { } shows) sb.Append(t.Kind == LayoutTile.Browser ? "shows the page " : "shows the file ").Append(Whole(shows));
                else sb.Append("a console");
                if (t.Host is { } host) sb.Append(" on **another host**, ").Append(Whole(host));
                else if (t.Folder is { } folder) sb.Append(" in ").Append(Whole(folder));
                sb.Append('\n');
            }
            sb.Append('\n');
        }
        if (view.Parsed.Dock.Count > 0)
        {
            sb.Append("**How the dock shows commands** (this runs nothing):\n\n");
            foreach (var d in view.Parsed.Dock)
                sb.Append("- ").Append(Whole(d.Pattern)).Append(" as ").Append(string.Join(", ", new[] { d.Kind, d.View }.OfType<string>())).Append('\n');
            sb.Append('\n');
        }
        var others = view.Parsed.Recognizers.Where(r => r.Parser.Type != RecognizerParser.Exec).ToList();
        if (others.Count > 0)
        {
            sb.Append("**Checks it would read its own way (").Append(others.Count).Append(")**, before your own recognizers and BeagleTerm's (this runs nothing):\n\n");
            foreach (var r in others)
                sb.Append("- ").Append(ChecksOf(r)).Append(", read as ").Append(r.Parser.Type == RecognizerParser.Builtin
                        ? string.Join(", ", r.Parser.Families)
                        : "json-lines with " + string.Join(", ", r.Parser.Fields.Select(f => f.Key + " from " + Whole(f.Value))))
                  .Append(" (recognizer ").Append(Whole(r.Name)).Append(")\n");
            sb.Append('\n');
        }
        if (view.Parsed.Reserved.Count > 0)
            sb.Append("Stored for a later version, not used yet: ")
              .Append(string.Join(", ", view.Parsed.Reserved.Select(s => s.Section + (s.Name is null ? "" : " " + Whole(s.Name))))).Append(".\n\n");
        var errors = view.Errors.ToList();
        if (errors.Count > 0)
        {
            sb.Append("**Errors** (a file with errors is not used):\n\n");
            foreach (var e in errors.Take(MaxErrors)) sb.Append("- ").Append(Start(e.ToString())).Append('\n');
            if (errors.Count > MaxErrors) sb.Append("- and ").Append(errors.Count - MaxErrors).Append(" more\n");
            sb.Append('\n');
        }
        sb.Append("Trust it only if you trust this repository's code. Any change to these files asks again. ")
          .Append("`bctl project config` shows the details.");
        return sb.ToString();
    }

    /// <summary>The runs a recognizer takes, each with the kind it files them under, and the tool it names them when that is not its own name.</summary>
    private static string ChecksOf(RecognizerSpec r) =>
        string.Join(" or ", r.Matches.Select(m => $"{Whole(m.Pattern)} as {m.Kind}")) + (r.Tool == r.Name ? "" : $" of {Whole(r.Tool)}");

    /// <summary>
    /// Text from a repository that the user must see all of, as it is, in a code span of its own: never cut, what is invisible or turns
    /// the text around as its code (<see cref="DesktopLayoutParser.Visible"/>), and a backtick stays one, since in a command it runs
    /// something. The span's fence is longer than any run of them inside.
    /// </summary>
    private static string Whole(string s) => Span(DesktopLayoutParser.Visible(s));

    /// <summary>The start of a text that allows nothing (an error), in a code span.</summary>
    private static string Start(string s)
    {
        const int Max = 200;
        var text = DesktopLayoutParser.Visible(s);
        if (text.Length <= Max) return Span(text);
        return Span(text[..(char.IsHighSurrogate(text[Max - 2]) ? Max - 2 : Max - 1)] + "…");
    }

    private static string Span(string text)
    {
        var fence = new string('`', Backticks().Matches(text).Select(m => m.Length).DefaultIfEmpty(0).Max() + 1);
        // Markdown takes one space off both ends when both have one.
        var pad = text is ['`' or ' ', ..] or [.., '`' or ' '] ? " " : "";
        return fence + pad + text + pad + fence;
    }

    [GeneratedRegex("`+")]
    private static partial Regex Backticks();

    /// <summary>
    /// Whether the question as it was before <see cref="ProjectTrustStore.CompleteQuestion"/> left out or changed something this config
    /// asks for. It listed 20 of each thing, cut a text at 200 characters, joined arguments with a space, showed no dock lines, only the
    /// name of a recognizer that runs nothing, and before layouts were known it called them an error. A "trusted" given to it then does not stand.
    /// </summary>
    private static bool EarlierQuestionLeftOut(ProjectConfigFiles files, ParsedConfig parsed)
    {
        const int Listed = 20, Shown = 200;
        static bool Changed(string s) => s.Contains('`') || !DesktopLayoutParser.IsShown(s, Shown);
        static bool Unclear(IEnumerable<string> words) => words.Any(w => w.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"'));
        var execs = parsed.Recognizers.Where(r => r.Parser.Type == RecognizerParser.Exec).ToList();
        return files.Files.Count > Listed || execs.Count > Listed || parsed.Recognizers.Count > execs.Count || parsed.Reserved.Count > Listed
            || parsed.Dock.Count > 0 || parsed.Layouts.Count > 0
            || files.Files.Any(f => Changed(f.Name))
            || execs.Any(r => Unclear(r.Parser.Argv) || Changed(string.Join(' ', r.Parser.Argv))
                || r.Matches.Any(m => Unclear(m.Words)) || Changed(string.Join(" or ", r.Matches.Select(m => string.Join(' ', m.Words)))));
    }

    /// <summary>
    /// The user pressed a button on a notice (<c>notice.action</c>, a window's act). Null when it is not this service's question.
    /// Otherwise the answer is saved for the hash the question named, and only if the files still hash to it — a config that
    /// changed after it was asked about is asked about again — and the outcome says which, for the user. Trust is saved only when the
    /// notice showed everything these files ask for: one an earlier daemon asked in other words is asked again.
    /// </summary>
    public PressOutcome? Answer(Post n, string actionId)
    {
        if (!IsOurs(n) || n.Body is null || HashMarker().Match(n.Body) is not { Success: true } m) return null;
        var short16 = m.Groups[1].Value;
        var decision = actionId switch
        {
            TrustAction => ProjectTrustStore.Trusted,
            IgnoreAction => ProjectTrustStore.Declined,
            _ => null,
        };
        if (decision is null) return null;

        // The roots this project's question can be about: the ones seen under its key, and its checkouts.
        List<string> roots;
        lock (_lock) roots = _cache.Where(kv => kv.Value.ProjectKey == n.ProjectKey).Select(kv => kv.Key).ToList();
        if (_registry?.Get(n.ProjectKey) is { } project) roots.AddRange(project.Checkouts.Select(c => c.Root));
        roots = roots.Distinct(StringComparer.Ordinal).ToList();
        var answered = false;
        var saved = true;
        var recognizes = false;
        var opens = false;
        var tooLarge = false;
        var otherWords = false;
        foreach (var root in roots)
        {
            var view = ForRoot(root);
            if (view.Files.Hash is not { } hash || !hash.StartsWith(short16, StringComparison.Ordinal)) continue;
            if (decision == ProjectTrustStore.Trusted)
            {
                var question = QuestionFor(view, short16);
                if (!question.CanTrust) { tooLarge = true; continue; }
                if (!Asked(n, question)) { otherWords = true; continue; }
            }
            saved &= _trust.Record(root, hash, decision);
            ServerLog.Log($"project config: {root} {decision} by the user (hash {short16})");
            answered = true;
            recognizes |= view.Parsed.Recognizers.Count > 0;
            opens |= view.Parsed.Layouts.Count > 0;
        }
        var trusted = decision == ProjectTrustStore.Trusted;
        if (!answered)
        {
            // Also when the files could not be read just now: they may turn out to be the bytes asked about.
            List<string> askedAbout;
            lock (_lock)
            {
                askedAbout = _asked.Where(a => roots.Contains(a.Root) && a.Hash.StartsWith(short16, StringComparison.Ordinal)).Select(a => a.Root).ToList();
                _asked.RemoveWhere(a => roots.Contains(a.Root));
            }
            ServerLog.Log($"project config: answer for hash {short16} matched no current question in {n.ProjectKey}; it will be asked again");
            // Asked about the files as they are now, in the place of this question. Only the checkout it named: the others share its place.
            // After a restart nothing here remembers asking, and the question itself says which.
            var named = askedAbout.FirstOrDefault()
                ?? roots.FirstOrDefault(r => n.Body.Contains("- Repository: " + Whole(r) + "\n", StringComparison.Ordinal));
            if (named is not null) ForPath(named);
            if (tooLarge)
                return PressOutcome.Refuse($"Nothing was saved: the config of {n.ProjectName} is too large to be shown whole, so it cannot be trusted from here. "
                    + "Move long commands into a script in the repository, or keep fewer recognizers.");
            if (otherWords)
                return PressOutcome.Refuse($"Nothing was saved: this question did not show everything the config of {n.ProjectName} asks for. "
                    + "Read the question again, then press again.");
            return PressOutcome.Refuse($"Nothing was saved: the config files of {n.ProjectName} changed since this was asked, or could not be read just now. "
                + "Read the question again, then press again.");
        }
        if (!saved)
            return PressOutcome.Refuse($"{(trusted ? "Trusted" : "Not trusted")} for now: the answer for {n.ProjectName} could not be saved to disk yet. "
                + "If the session server restarts before it is, you are asked again.");
        return PressOutcome.Done(!trusted ? $"Not trusted: {n.ProjectName}. This is saved, and its config stays ignored until its files change."
            : recognizes ? $"Trusted: {n.ProjectName}. This is saved, and its results now show in Checks."
            : opens ? $"Trusted: {n.ProjectName}. This is saved, and its desktop layouts can be opened."
            : $"Trusted: {n.ProjectName}. This is saved.");
    }
}

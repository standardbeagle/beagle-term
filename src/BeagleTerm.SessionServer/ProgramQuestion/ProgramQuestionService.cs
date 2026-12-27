using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using BeagleTerm.Terminal;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.ProgramQuestion;

/// <summary>One connection to the Program Question endpoint: what it asked while bound to it.</summary>
internal sealed class PqConnection
{
    private static long s_next;
    internal long Id { get; } = Interlocked.Increment(ref s_next);
    /// <summary>Posts of the connection-bound rounds it asked: they close <c>owner-gone</c> when it ends.</summary>
    internal ConcurrentDictionary<string, byte> Bound { get; } = new(StringComparer.Ordinal);
}

/// <summary>
/// The Program Question and Program Open/Edit protocols (docs/protocols/program-question.md, program-edit.md) over
/// the daemon's posts. Transport-free: the listener (<see cref="ProgramQuestionListener"/>) hands it one line and
/// writes back what it returns, and the conformance tests drive it the same way.
///
/// <para>
/// A round IS a post (<see cref="PostRound"/>): filed under its terminal's project, marked on the terminal, shown in
/// the window's column, dismissed and resolved by the post store's own rules — the window answers it with
/// <c>post.answer</c> like any question. This class owns only what the protocol adds: the token, the strict wire, the
/// round id, key-replace per owner, binding, expiry, waiting, and the per-token limits. There is no answer or dismiss
/// METHOD here: only the window answers.
/// </para>
/// </summary>
internal sealed class ProgramQuestionService : IDisposable
{
    internal const string Revision = "0.1";
    internal const int MaxMessageBytes = 1024 * 1024;
    internal const int MaxOpenRounds = 4;
    /// <summary>Open <c>edit.request</c> rounds per token (the spec's minimum: a tool may open one per changed file).</summary>
    internal const int MaxOpenEdits = 8;
    internal const int MaxOpenOffers = 16;
    internal const int MaxClosedListed = 16;
    internal const int MaxAsksPerMinute = 30;
    internal const int MaxExpiresSeconds = 7 * 24 * 3600;

    private static readonly JsonSerializerOptions WireJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly PostRpcHandler _posts;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, List<TaskCompletionSource<Post>>> _waiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Queue<DateTime>> _asks = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly ITimer _sweep;

    /// <summary>An OS process's start time by pid, or null when there is no such process (test seam).</summary>
    internal Func<int, ulong?> ProcessStart { get; set; } = OsProcessStart;

    /// <summary>The token's process: the daemon's process id it was issued to (test seam over <see cref="ProcessTokens"/>).</summary>
    internal Func<string?, string?> OwnerOf { get; set; } = ProcessTokens.ProcessOfQuestion;

    /// <param name="settled">Which terminals run is known: none may still be on its way from another daemon
    /// (<see cref="ConversationFollow.Settled"/>). Before that, a round whose terminal is not here is left alone.</param>
    public ProgramQuestionService(PostRpcHandler posts, TimeProvider? time = null, Func<bool>? settled = null)
    {
        _posts = posts;
        _time = time ?? TimeProvider.System;
        var previous = posts.RoundChanged;
        posts.RoundChanged = p => { previous?.Invoke(p); if (RoundState.IsClosed(p)) Wake(p); };
        // A round deleted with its project was open: whoever waits on it hears that it is over.
        var removed = posts.Store.Removed;
        posts.Store.Removed = (gone, reason) =>
        {
            removed?.Invoke(gone, reason);
            foreach (var p in gone) if (p.Round is not null) Wake(Over(p));
        };
        posts.AnswerRound = AnswerFromWindow;
        posts.RoundWaited = IsWaitedOn;
        posts.RoundDiff = DiffForWindow;
        _settled = settled ?? (static () => true);
        CloseUnconnected();
        _sweep = _time.CreateTimer(_ => Sweep(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    public void Dispose() => _sweep.Dispose();

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private readonly Func<bool> _settled;

    /// <summary>
    /// The pid of a terminal's own agent when the process <c>pid</c> that asks is it, or a shell it ran the command in; null
    /// when a program of its own asks. (terminal's process id, asking pid).
    /// </summary>
    internal Func<string, int, int?> AgentAsking { get; set; } = (_, _) => null;

    // ---- the wire ---------------------------------------------------------------------------------------

    /// <summary>
    /// Handles one request line; returns the reply line, or null when there is none (a notification). Never throws
    /// for anything a client sends.
    /// </summary>
    internal async Task<string?> HandleLineAsync(PqConnection conn, string line, CancellationToken ct)
    {
        if (Encoding.UTF8.GetByteCount(line) > MaxMessageBytes)
            return Error(null, new PqError(PqError.TooLarge, $"A message is at most {MaxMessageBytes} bytes"));
        JsonDocument doc;
        try { doc = JsonDocument.Parse(line); }
        catch (JsonException) { return Raw(null, -32700, "Parse error", null); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String
                || (root.TryGetProperty("jsonrpc", out var v) && v.GetString() != "2.0"))
                return Raw(null, -32600, "Invalid request", null);
            JsonElement? id = root.TryGetProperty("id", out var idEl) && idEl.ValueKind is JsonValueKind.String or JsonValueKind.Number
                ? idEl.Clone() : null;
            var p = root.TryGetProperty("params", out var pe) && pe.ValueKind == JsonValueKind.Object ? pe.Clone() : default;
            if (p.ValueKind != JsonValueKind.Object) p = JsonDocument.Parse("{}").RootElement.Clone();
            var method = m.GetString()!;
            object? result;
            try
            {
                var owner = OwnerOf(QuestionRound.Str(p, "token"));
                await ProcessTokens.WhenStartedAsync(owner, ct);
                if (owner is null || _posts.DescribeProcess(owner) is null)
                    throw new PqException(new PqError(PqError.BadToken, "Unknown token"));
                result = method switch
                {
                    "hello" => Hello(),
                    "question.ask" => await AskAsync(conn, owner, p, ct),
                    "question.wait" or "edit.wait" => await WaitMethodAsync(owner, p, Protocols(method), ct),
                    "question.withdraw" or "edit.withdraw" => Withdraw(owner, p, Protocols(method)),
                    "question.list" or "edit.list" => List(owner, Protocols(method)),
                    "edit.open" => Offer(conn, owner, p),
                    "edit.request" => await EditAsync(conn, owner, p, ct),
                    _ => throw new PqException(null),
                };
            }
            catch (PqException ex) when (ex.Error is null)
            {
                return id is null ? null : Raw(id, -32601, "Method not found", null);
            }
            catch (PqException ex)
            {
                return id is null ? null : Error(id, ex.Error!);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return null;
            }
            catch (Exception ex)
            {
                ServerLog.Log($"program question: {method} failed ({ex.GetType().Name})");
                return id is null ? null : Raw(id, -32603, "Internal error", null);
            }
            return id is null ? null : FitReply(id, JsonSerializer.Serialize(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }, WireJson));
        }
    }

    private static string[] Protocols(string method) =>
        method.StartsWith("edit.", StringComparison.Ordinal) ? [PostRound.EditKind, PostRound.OfferKind] : [PostRound.QuestionKind];

    private sealed class PqException(PqError? error) : Exception(error?.Message)
    {
        internal PqError? Error { get; } = error;
    }

    /// <summary>
    /// The largest reply line sent, newline included: what bctl's reader takes (<c>pqMaxLine</c>). Nothing this
    /// terminal answers comes near it today (an inline edit is at most <see cref="EditFiles.MaxInlineBytes"/>,
    /// six times that if every character were escaped), so this is the line that says so if that changes.
    /// </summary>
    internal const int MaxReplyBytes = 4 * 1024 * 1024;

    /// <summary>
    /// The reply for <paramref name="id"/>, or a <c>too-large</c> error for the same id when the reply would not fit
    /// <paramref name="maxBytes"/>: a client stops reading at its limit, and the connection would end with nothing
    /// naming why.
    /// </summary>
    internal static string FitReply(JsonElement? id, string reply, int maxBytes = MaxReplyBytes)
    {
        var bytes = Encoding.UTF8.GetByteCount(reply) + 1;
        if (bytes <= maxBytes) return reply;
        ServerLog.Log($"program question: a {bytes}-byte reply is over the {maxBytes}-byte limit; answered too-large");
        return Error(id, new PqError(PqError.TooLarge, $"The reply is {bytes} bytes, over the {maxBytes}-byte reply limit"));
    }

    private static string Error(JsonElement? id, PqError e)
    {
        var data = new Dictionary<string, object?> { ["reason"] = e.Reason };
        if (e.RetryAfter is { } r) data["retryAfter"] = r;
        if (e.Hash is { } h) data["hash"] = h;
        return Raw(id, e.Code, e.Message, data);
    }

    private static string Raw(JsonElement? id, int code, string message, object? data)
    {
        var err = new Dictionary<string, object?> { ["code"] = code, ["message"] = message };
        if (data is not null) err["data"] = data;
        return JsonSerializer.Serialize(new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = err }, WireJson);
    }

    private static object Hello() => new Dictionary<string, object?>
    {
        ["terminal"] = "BeagleTerm " + (typeof(ProgramQuestionService).Assembly.GetName().Version?.ToString(3) ?? "dev"),
        ["protocols"] = new Dictionary<string, object?>
        {
            ["question"] = new Dictionary<string, object?>
            {
                ["revision"] = Revision,
                ["kinds"] = QuestionRound.Kinds,
                ["limits"] = new Dictionary<string, object?>
                {
                    ["message"] = MaxMessageBytes,
                    ["questions"] = QuestionRound.MaxQuestions,
                    ["options"] = QuestionRound.MaxOptions,
                    ["body"] = QuestionRound.MaxBodyBytes,
                    ["open"] = MaxOpenRounds,
                    ["closedKept"] = MaxClosedListed,
                    ["expires"] = MaxExpiresSeconds,
                    ["answerText"] = QuestionRound.MaxAnswerTextChars,
                },
            },
            ["edit"] = new Dictionary<string, object?>
            {
                ["revision"] = Revision,
                ["views"] = new[] { "file", "diff" },
                ["diffAgainst"] = EditDiff.GitAvailable ? new[] { "path", "git" } : new[] { "path" },
                ["limits"] = new Dictionary<string, object?>
                {
                    ["editBytes"] = EditFiles.MaxEditBytes,
                    ["inlineBytes"] = EditFiles.MaxInlineBytes,
                    ["open"] = MaxOpenEdits,
                    ["openOffers"] = MaxOpenOffers,
                },
            },
        },
    };

    // ---- question.ask -----------------------------------------------------------------------------------

    private async Task<object> AskAsync(PqConnection conn, string owner, JsonElement p, CancellationToken ct)
    {
        var req = QuestionRound.ParseAsk(p, out var error) ?? throw new PqException(error!);
        var post = Create(conn, owner, PostRound.QuestionKind, req.Title, req.Body, req.Key, req.Thread, req.App, req.Expires,
            req.BindProcess, req.Pid, r => r with { Questions = req.Questions });
        return req.Wait is { } w ? await WaitAsync(post, w.Seconds, ct) : Wire(post);
    }

    /// <summary>
    /// Makes a round, or (same owner, same protocol, same <c>key</c>, still open) updates it in place keeping its id,
    /// <c>createdAt</c> and waiters. Limits are checked first, so a refused request changes nothing.
    /// </summary>
    private Post Create(PqConnection conn, string owner, string protocol, string title, string? body, string? key, string? thread,
        string? app, int? expires, bool bindProcess, int? pid, Func<PostRound, PostRound> fill)
    {
        ulong? pidStart = null;
        // Who asks decides how long it lives. An agent's command runs in a shell that ends with it; the agent is who waits.
        var agent = bindProcess && protocol == PostRound.QuestionKind && pid is { } asker ? AgentAsking(owner, asker) : null;
        pid = agent ?? pid;
        if (bindProcess && pid is { } watched)
            pidStart = ProcessStart(watched);
        var expiresAt = expires is { } secs ? Now.AddSeconds(Math.Min(secs, MaxExpiresSeconds)) : (DateTime?)null;
        lock (_gate)
        {
            var mine = Owned(owner, protocol == PostRound.QuestionKind ? [PostRound.QuestionKind] : [PostRound.EditKind, PostRound.OfferKind]);
            var replacing = key is null ? null
                : mine.LastOrDefault(x => x.Round!.Protocol == protocol && x.Round.Key == key && !RoundState.IsClosed(x));
            if (replacing is null)
            {
                // What an agent asked stays open when it has quit; the next one in its terminal has all its places.
                var open = mine.Count(x => x.Round!.Protocol == protocol && !RoundState.IsClosed(x) && !(x.OfAgent && ProcessGone(x.Round)));
                var most = protocol switch
                {
                    PostRound.OfferKind => MaxOpenOffers,
                    PostRound.EditKind => MaxOpenEdits,
                    _ => MaxOpenRounds,
                };
                if (open >= most)
                    throw new PqException(new PqError(PqError.RateLimited,
                        "Too many open rounds: wait for one to close, or withdraw one", RetryAfter: 30));
                Throttle(owner);
            }
            var bind = bindProcess ? PostRound.BindProcess : PostRound.BindConnection;
            var who = _posts.DescribeProcess(owner);
            Post stored;
            if (replacing is not null)
            {
                stored = _posts.Store.Update(replacing.Id, old =>
                {
                    if (RoundState.IsClosed(old)) return null;
                    var round = fill(old.Round! with
                    {
                        App = app, ExpiresAt = expiresAt, Bind = bind, Pid = bindProcess ? pid : null, PidStart = pidStart, OfAgent = agent is not null,
                    });
                    // Other questions than the user saw or put away: they are new to them, unless the user put it off: it stays off until then.
                    var same = old.Title == title && old.Body == body
                        && JsonSerializer.Serialize(round.Questions) == JsonSerializer.Serialize(old.Round!.Questions);
                    return old with
                    {
                        Title = title, Body = body, Thread = thread, Round = round,
                        // Another version, so a clear of the one before leaves it (PostStore.IsVersion).
                        PostedAt = same ? old.PostedAt : _posts.Store.UtcNow,
                        ReadAt = same || _posts.Store.Snoozed(old) ? old.ReadAt : null, ClearedAt = same ? old.ClearedAt : null,
                    };
                }) ?? throw new PqException(new PqError(PqError.Unavailable, "The round closed while it was being updated"));
            }
            else
            {
                var (projectKey, projectName) = _posts.ProjectFor(null, who?.LaunchCwd);
                var round = fill(new PostRound(protocol, NewRoundId(protocol), bind, key, App: app, ExpiresAt: expiresAt,
                    Pid: bindProcess ? pid : null, PidStart: pidStart, OfAgent: agent is not null));
                try
                {
                    (stored, _) = _posts.Store.Add(new Post("", projectKey, projectName, "action", "info", null, null, title, body, null, [],
                        new PostFrom(owner, who?.Name, who?.Agent), default, default, null, null, Thread: thread, Cwd: who?.LaunchCwd,
                        Round: round));
                }
                catch (PostStore.PostStoreFull ex) { throw new PqException(new PqError(PqError.Unavailable, ex.Message)); }
            }
            if (bind == PostRound.BindConnection) conn.Bound[stored.Id] = 0;
            else conn.Bound.TryRemove(stored.Id, out _);
            return stored;
        }
    }

    private void Throttle(string owner)
    {
        var q = _asks.GetOrAdd(owner, _ => new Queue<DateTime>());
        lock (q)
        {
            var now = Now;
            while (q.Count > 0 && now - q.Peek() > TimeSpan.FromMinutes(1)) q.Dequeue();
            if (q.Count >= MaxAsksPerMinute)
                throw new PqException(new PqError(PqError.RateLimited, "Asking too often",
                    RetryAfter: (int)Math.Ceiling((TimeSpan.FromMinutes(1) - (now - q.Peek())).TotalSeconds)));
            q.Enqueue(now);
        }
    }

    /// <summary>A round id: the protocol's prefix and 128 random bits, base64url (≥96 required).</summary>
    internal static string NewRoundId(string protocol) =>
        (protocol == PostRound.QuestionKind ? "q_" : "e_")
        + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>This owner's rounds of the given protocols, oldest first.</summary>
    private List<Post> Owned(string owner, string[] protocols) =>
        _posts.Store.List(filter: x => x.Round is { } r && x.From.ProcessId == owner && protocols.Contains(r.Protocol))
            .OrderBy(x => x.CreatedAt).ToList();

    private Post Find(string owner, JsonElement p, string[] protocols)
    {
        var id = QuestionRound.Str(p, "id");
        // Another owner's id answers exactly as one that never existed.
        return (id is null ? null : Owned(owner, protocols).LastOrDefault(x => x.Round!.RoundId == id))
            ?? throw new PqException(new PqError(PqError.NotFound, "No such round"));
    }

    // ---- wait / withdraw / list -------------------------------------------------------------------------

    private async Task<object> WaitMethodAsync(string owner, JsonElement p, string[] protocols, CancellationToken ct)
    {
        var post = Find(owner, p, protocols);
        var spec = QuestionRound.ParseWait(p, "timeout", out var err);
        if (err is not null) throw new PqException(err);
        return await WaitAsync(post, spec?.Seconds, ct);
    }

    /// <summary>The round's state when it closes, or when <paramref name="seconds"/> run out (null: until it closes).</summary>
    /// <summary>Whether a <c>question.wait</c> (or an asking call that waits) is open on round post <paramref name="id"/>.</summary>
    private bool IsWaitedOn(string id)
    {
        if (!_waiters.TryGetValue(id, out var list)) return false;
        lock (list) return list.Count > 0;
    }

    private async Task<object> WaitAsync(Post post, int? seconds, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<Post>(TaskCreationOptions.RunContinuationsAsynchronously);
        var list = _waiters.GetOrAdd(post.Id, _ => []);
        lock (list) list.Add(tcs);
        try
        {
            // Re-read after registering: a close between the caller's read and here is not missed.
            var now = _posts.Store.Get(post.Id) ?? Over(post);
            if (RoundState.IsClosed(now) || seconds == 0) return Told(now);
            var wait = seconds is { } s ? tcs.Task.WaitAsync(TimeSpan.FromSeconds(s), _time, ct) : tcs.Task.WaitAsync(ct);
            try { return Told(await wait); }
            catch (TimeoutException) { return Wire(_posts.Store.Get(post.Id) ?? Over(post)); }
        }
        finally
        {
            lock (list) list.Remove(tcs);
        }
    }

    private Dictionary<string, object?> Wire(Post p) => RoundState.Wire(p, _posts.Store.SnoozedUntil(p));

    /// <summary>A round that is no longer kept, as it is told: closed as it was, else dismissed (the user forgot its project).</summary>
    private Post Over(Post p) => RoundState.IsClosed(p) ? p
        : p with { State = Post.Dismissed, Resolved = new PostResolved("dismissed", Now), DismissedAt = Now };

    /// <summary>The round as its asker hears it: an outcome told here is not kept for it as unheard any more.</summary>
    private Dictionary<string, object?> Told(Post p)
    {
        if (p.OfAgent && RoundState.IsClosed(p) && p.From.ProcessId is { } owner) _posts.Delivery.Surfaces.Drain(owner, p.AnswerThread);
        return Wire(p);
    }

    private void Wake(Post p)
    {
        if (!_waiters.TryGetValue(p.Id, out var list)) return;
        lock (list) foreach (var w in list.ToArray()) w.TrySetResult(p);
    }

    private object Withdraw(string owner, JsonElement p, string[] protocols)
    {
        var post = Find(owner, p, protocols);
        var reason = QuestionRound.Str(p, "reason");
        if (reason is not null && !QuestionRound.IsLine(reason, QuestionRound.MaxTitleChars))
            throw new PqException(PqError.Bad("reason is one line of at most 200 characters"));
        if (RoundState.IsClosed(post)) return Wire(post);
        _posts.Store.Update(post.Id, old => RoundState.IsClosed(old) ? null : old with { Round = old.Round! with { WithdrawReason = reason } });
        _posts.Store.Dismiss([post.Id], null, allow: x => !RoundState.IsClosed(x), reason: "withdrawn");
        return Wire(_posts.Store.Get(post.Id) ?? post);
    }

    private object List(string owner, string[] protocols)
    {
        var mine = Owned(owner, protocols);
        var open = mine.Where(x => !RoundState.IsClosed(x));
        var closed = mine.Where(RoundState.IsClosed).TakeLast(MaxClosedListed);
        return new Dictionary<string, object?> { ["rounds"] = open.Concat(closed).Select(Wire).ToArray() };
    }

    // ---- edit.open / edit.request -----------------------------------------------------------------------

    private object? Offer(PqConnection conn, string owner, JsonElement p)
    {
        var path = QuestionRound.Str(p, "path") ?? throw new PqException(PqError.Bad("path is required"));
        var view = QuestionRound.Str(p, "view") ?? "file";
        if (view is not ("file" or "diff")) throw new PqException(PqError.Bad("view is file or diff (hello lists views)"));
        var (line, column) = Position(p);
        var common = Common(p, titleRequired: false);
        var opened = EditFiles.Open(path, read: false, out var err) ?? throw new PqException(err!);
        var (againstPath, againstGit) = view == "diff" ? Against(p) : (null, null);
        if (view == "file" && QuestionRound.Has(p, "against"))
            throw new PqException(PqError.Bad("against goes with view: diff"));
        var post = Create(conn, owner, PostRound.OfferKind, common.Title ?? Path.GetFileName(opened.ResolvedPath), null, common.Key, null,
            common.App, null, common.BindProcess, common.Pid,
            r => r with { Path = opened.ResolvedPath, Line = line, Column = column, View = view, AgainstPath = againstPath, AgainstGit = againstGit });
        return new Dictionary<string, object?> { ["id"] = post.Round!.RoundId };
    }

    private async Task<object> EditAsync(PqConnection conn, string owner, JsonElement p, CancellationToken ct)
    {
        var path = QuestionRound.Str(p, "path") ?? throw new PqException(PqError.Bad("path is required"));
        var (line, column) = Position(p);
        var common = Common(p, titleRequired: true);
        var body = QuestionRound.Str(p, "body");
        if (body is not null && Encoding.UTF8.GetByteCount(body) > QuestionRound.MaxBodyBytes)
            throw new PqException(PqError.Large($"body is at most {QuestionRound.MaxBodyBytes} bytes"));
        var baseHash = QuestionRound.Str(p, "baseHash");
        if (baseHash is not null && (baseHash.Length != 64 || !baseHash.All(Uri.IsHexDigit) || baseHash.Any(char.IsUpper)))
            throw new PqException(PqError.Bad("baseHash is 64 lowercase hex digits (SHA-256)"));
        var inline = p.TryGetProperty("inline", out var il) && il.ValueKind == JsonValueKind.True;
        var wait = QuestionRound.ParseWait(p, "wait", out var werr);
        if (werr is not null) throw new PqException(werr);
        var opened = EditFiles.Open(path, read: true, out var err) ?? throw new PqException(err!);
        if (baseHash is not null && baseHash != opened.Hash)
            throw new PqException(new PqError(PqError.Conflict, "The file is not the one you expected") { Hash = opened.Hash });
        var post = Create(conn, owner, PostRound.EditKind, common.Title!, body, common.Key, common.Thread, common.App, common.Expires,
            common.BindProcess, common.Pid,
            r => r with { Path = opened.ResolvedPath, Line = line, Column = column, Inline = inline, BaseHash = opened.Hash });
        return wait is { } w ? await WaitAsync(post, w.Seconds, ct) : Wire(post);
    }

    /// <summary>
    /// A diff's other side: <c>{"path": …}</c> (checked as the file is: it must exist and be the user's) or
    /// <c>{"git": "&lt;revision&gt;"}</c> (one revision name, where <c>hello</c> lists <c>git</c>). Exactly one.
    /// </summary>
    private static (string? Path, string? Git) Against(JsonElement p)
    {
        if (!p.TryGetProperty("against", out var a) || a.ValueKind != JsonValueKind.Object)
            throw new PqException(PqError.Bad("against is required with view: diff ({\"path\": …} or {\"git\": \"<revision>\"})"));
        var path = QuestionRound.Str(a, "path");
        var git = QuestionRound.Str(a, "git");
        var names = a.EnumerateObject().Select(x => x.Name).ToArray();
        if ((path is null) == (git is null) || names.Length != 1)
            throw new PqException(PqError.Bad("against is {\"path\": …} or {\"git\": \"<revision>\"}, one of them"));
        if (path is not null)
        {
            var other = EditFiles.Open(path, read: false, out var err) ?? throw new PqException(err!);
            return (other.ResolvedPath, null);
        }
        if (!EditDiff.GitAvailable) throw new PqException(PqError.Bad("against.git: this terminal cannot read Git revisions here (hello lists diffAgainst)"));
        if (!EditDiff.IsRevision(git)) throw new PqException(PqError.Bad("against.git is one revision name (not an option, a range or a path)"));
        return (null, git);
    }

    private static (int? Line, int? Column) Position(JsonElement p)
    {
        int? Get(string name)
        {
            if (!QuestionRound.Has(p, name)) return null;
            if (!QuestionRound.TryInt(p, name, out var n) || n < 1) throw new PqException(PqError.Bad($"{name} is an integer ≥ 1"));
            return n;
        }
        return (Get("line"), Get("column"));
    }

    private sealed record CommonKeys(string? Title, string? App, string? Key, string? Thread, int? Expires, bool BindProcess, int? Pid);

    /// <summary>The keys edit requests share with questions, by the question rules (<see cref="QuestionRound.ParseAsk"/>'s).</summary>
    private static CommonKeys Common(JsonElement p, bool titleRequired)
    {
        // Validate through the question parser with a stand-in question, so the rules live once.
        var probe = new Dictionary<string, object?>();
        foreach (var name in new[] { "title", "app", "key", "thread", "expires", "bind", "pid" })
            if (p.TryGetProperty(name, out var v)) probe[name] = v;
        if (!probe.ContainsKey("title"))
        {
            if (titleRequired) throw new PqException(PqError.Bad("title is required: say what the user is being asked to write"));
            probe["title"] = "x";
        }
        probe["questions"] = new[] { new Dictionary<string, object?> { ["id"] = "x", ["kind"] = "text" } };
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(probe));
        var req = QuestionRound.ParseAsk(doc.RootElement, out var err) ?? throw new PqException(err!);
        return new CommonKeys(p.TryGetProperty("title", out _) ? req.Title : null, req.App, req.Key, req.Thread, req.Expires, req.BindProcess, req.Pid);
    }

    // ---- the window's answer ----------------------------------------------------------------------------

    /// <summary>
    /// <c>post.answer</c> on a round's post: <c>answers</c> (<c>{questionId: {choices, text}}</c>) for a question,
    /// <c>edit: {outcome}</c> for an edit round or an offer. Validated whole, recorded once, then reported.
    /// </summary>
    private (Post?, string?, string?) AnswerFromWindow(Post post, JsonRpcRequest request, IReadOnlyList<AnswerFile> files)
    {
        var round = post.Round!;
        if (RoundState.IsClosed(post)) return (null, "This round has closed", "answered");
        if (round.Protocol == PostRound.QuestionKind)
        {
            if (request.GetParam("answers") is not { ValueKind: JsonValueKind.Object } raw)
                return (null, "answers is {questionId: {choices, text}}", null);
            var given = new Dictionary<string, QuestionAnswer>(StringComparer.Ordinal);
            foreach (var q in raw.EnumerateObject())
            {
                if (q.Value.ValueKind != JsonValueKind.Object) return (null, "Each answer is {choices, text}", null);
                var choices = new List<string>();
                if (q.Value.TryGetProperty("choices", out var c) && c.ValueKind != JsonValueKind.Null)
                {
                    if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() > QuestionRound.MaxOptions) return (null, "choices is a list of option ids", null);
                    foreach (var el in c.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.String) return (null, "choices is a list of option ids", null);
                        choices.Add(el.GetString()!);
                    }
                }
                string? text = null;
                if (q.Value.TryGetProperty("text", out var t) && t.ValueKind != JsonValueKind.Null)
                {
                    if (t.ValueKind != JsonValueKind.String) return (null, "text is a string", null);
                    text = t.GetString();
                }
                given[q.Name] = new QuestionAnswer(choices, text);
            }
            // The protocol knows choices and text only, so the files are lines of the text of the question they are on.
            foreach (var on in files.GroupBy(f => f.Question ?? round.Questions?.FirstOrDefault()?.Id ?? ""))
            {
                var before = given.GetValueOrDefault(on.Key) ?? new QuestionAnswer([], null);
                var lines = AnswerFiles.Lines([.. on.Select(f => f with { Question = null })]);
                given[on.Key] = before with { Text = string.IsNullOrWhiteSpace(before.Text) ? lines : $"{before.Text.TrimEnd()}\n\n{lines}" };
            }
            if (files.Count > 0 && given.Values.Any(g => g.Text?.Length > QuestionRound.MaxAnswerTextChars))
                return (null, $"Your words and the paths of the files are at most {QuestionRound.MaxAnswerTextChars} characters together. Shorten the words or take a file off", null);
            var clean = QuestionRound.CheckAnswer(round.Questions ?? [], given, out var error);
            if (clean is null) return (null, error, null);
            var wire = clean.ToDictionary(kv => kv.Key, kv => new Dictionary<string, object?> { ["choices"] = kv.Value.Choices, ["text"] = kv.Value.Text });
            var values = JsonSerializer.SerializeToElement(wire);
            var answer = new PostAnswer("answer", [], null, values, "protocol", Now);
            if (post.OfAgent && post.From.ProcessId is { } owner)
            {
                // As an answer to a notice: on disk with its post before anyone is told, and kept until the agent has heard it.
                var (delivered, saved) = _posts.Delivery.Deliver(owner, post.AnswerThread, "answer", values, answer, postId: post.Id, asked: post);
                return delivered switch
                {
                    AnswerDelivery.Result.Delivered when saved is not null => (saved, null, null),
                    AnswerDelivery.Result.Delivered or AnswerDelivery.Result.Answered => (null, "This has already been answered", "answered"),
                    AnswerDelivery.Result.Changed => Unrecorded(post),
                    AnswerDelivery.Result.OwnerGone => (null, "The terminal that asked has ended, so nobody can hear the answer", "poster-gone"),
                    AnswerDelivery.Result.QueueFull => (null, "The terminal that asked is not taking answers right now", "queue-full"),
                    _ => (null, Surfaces.SurfaceRpcHandler.NotSavedMessage, "not-saved"),
                };
            }
            var recorded = _posts.Store.RecordAnswer(post.Id, answer, post);
            return recorded is null ? Unrecorded(post) : (recorded, null, null);
        }

        if (request.GetParam("edit") is not { ValueKind: JsonValueKind.Object } edit
            || !edit.TryGetProperty("outcome", out var o) || o.ValueKind != JsonValueKind.String)
            return (null, "edit is {outcome}", null);
        var outcome = o.GetString();
        var result = new Dictionary<string, object?> { ["outcome"] = outcome };
        if (round.Protocol == PostRound.OfferKind)
        {
            if (outcome != RoundState.Opened) return (null, "An offer is opened or dismissed", null);
        }
        else if (outcome == RoundState.Saved || outcome == RoundState.Conflict)
        {
            // What the program hears is what is on disk now, read through the same checked open — never the
            // window's word for it.
            var now = EditFiles.Open(round.Path!, read: true, out var err);
            if (now is null) return (null, err?.Message ?? "The file cannot be read", "unreadable");
            result["hash"] = now.Hash;
            if (outcome == RoundState.Saved)
            {
                result["bytes"] = now.Bytes!.Length;
                if (round.Inline)
                {
                    if (now.Bytes.Length <= EditFiles.MaxInlineBytes) result["content"] = Encoding.UTF8.GetString(now.Bytes);
                    else result["inlineOmitted"] = true;
                }
            }
        }
        else if (outcome != RoundState.Cancelled)
            return (null, "outcome is saved, cancelled or conflict", null);
        var recordedEdit = _posts.Store.RecordAnswer(post.Id, new PostAnswer(outcome, [], null, JsonSerializer.SerializeToElement(result), "protocol", Now), post);
        return recordedEdit is null ? Unrecorded(post) : (recordedEdit, null, null);
    }

    /// <summary>Why an answer to <paramref name="post"/> was not recorded: the round is closed, or the program changed it since.</summary>
    private (Post?, string?, string?) Unrecorded(Post post) =>
        _posts.Store.Get(post.Id) is { } now && PostRpcHandler.Closed(now, post.UpdatedAt) is { } why ? (null, why.Message, why.Reason)
        : (null, PostRpcHandler.SupersededMessage, PostRpcHandler.Superseded);

    /// <summary>
    /// <c>post.roundDiff</c>: both sides of a diff offer, read now that the user opened it — the other side
    /// (<c>left</c>: the <c>against</c> path, or the file at the revision; <c>missing: true</c> and no content when the
    /// file is not at that revision) and the file (<c>right</c>), each through the checked open, each bounded and text-only.
    /// </summary>
    private async Task<(object? Result, string? Error, string? Reason)> DiffForWindow(Post post, CancellationToken ct)
    {
        var round = post.Round!;
        if (round.Protocol != PostRound.OfferKind || round.View != "diff" || round.Path is null)
            return (null, "This is not a diff", "not-a-diff");
        var right = EditDiff.File(round.Path, out var rerr);
        if (right is null) return (null, rerr!.Message, rerr.Reason);
        EditDiff.Side? left;
        if (round.AgainstPath is { } ap)
        {
            left = EditDiff.File(ap, out var lerr);
            if (left is null) return (null, lerr!.Message, lerr.Reason);
        }
        else
        {
            var (side, gerr) = await EditDiff.AtRevisionAsync(round.Path, round.AgainstGit!, ct);
            if (side is null) return (null, gerr!.Message, gerr.Reason);
            left = side;
        }
        return (new Dictionary<string, object?>
        {
            ["path"] = round.Path,
            ["against"] = round.AgainstPath is { } p ? new { path = p } : new { git = round.AgainstGit },
            // missing: the file is not at that revision (replies drop nulls, so absence is said, not implied).
            ["left"] = new { label = left.Label, content = left.Content, missing = left.Content is null },
            ["right"] = new { label = right.Label, content = right.Content },
            ["line"] = round.Line,
        }, null, null);
    }

    // ---- lifetime ---------------------------------------------------------------------------------------

    /// <summary>The connection ended: its connection-bound rounds that are still open close <c>owner-gone</c>.</summary>
    internal void ConnectionClosed(PqConnection conn)
    {
        var ids = conn.Bound.Keys.ToArray();
        conn.Bound.Clear();
        var open = ids.Where(id => _posts.Store.Get(id) is { } x && !RoundState.IsClosed(x) && x.Round!.Bind == PostRound.BindConnection).ToArray();
        if (open.Length > 0) _posts.Store.Resolve(open, InboxRule.PosterGoneReason);
    }

    /// <summary>
    /// At start: a round whose connection did not survive the daemon is closed <c>owner-gone</c> — nothing could still
    /// hear its answer. One bound to a process is judged by <see cref="Sweep"/>, once it is known which terminals run.
    /// </summary>
    private void CloseUnconnected()
    {
        var gone = _posts.Store.List(filter: x => x.Round is not null && !RoundState.IsClosed(x)
                && (x.Round.Bind == PostRound.BindConnection || x.From.ProcessId is null))
            .Select(x => x.Id).ToArray();
        if (gone.Length > 0) _posts.Store.Resolve(gone, InboxRule.PosterGoneReason);
    }

    /// <summary>
    /// Once a second: expiry, and process-bound rounds whose process ended (or whose pid was reused) or whose terminal is
    /// gone. One the terminal's agent asked is the agent's, not the process's: it stays while the terminal runs, and then for as
    /// long as an ended agent's questions are kept (<see cref="ConversationFollow.KeepAsked"/>).
    /// </summary>
    internal void Sweep()
    {
        try
        {
            var now = Now;
            var open = _posts.Store.List(filter: x => x.Round is not null && !RoundState.IsClosed(x));
            var expired = open.Where(x => x.Round!.ExpiresAt is { } e && e <= now).Select(x => x.Id).ToArray();
            if (expired.Length > 0) _posts.Store.Resolve(expired, PostRound.ExpiredReason);
            var settled = _settled();
            // This may see the terminal gone before its end was told: what its agent asked is kept first.
            if (settled)
                foreach (var o in open.Where(x => x.OfAgent).Select(x => x.From.ProcessId).OfType<string>().Distinct())
                    if (_posts.DescribeProcess(o) is null && !_posts.Store.AwaitsResume(o)) _posts.Delivery.Ended?.Invoke(o);
            var gone = open.Where(x => !expired.Contains(x.Id) && x.Round!.Bind == PostRound.BindProcess && (AskerGone(x) || TerminalGone(x)))
                .Select(x => x.Id).ToArray();
            bool AskerGone(Post x) => !x.OfAgent && ProcessGone(x.Round!);
            bool TerminalGone(Post x) => settled && (x.From.ProcessId is not { } o
                || _posts.DescribeProcess(o) is null && !(x.OfAgent && _posts.Store.AwaitsResume(o)));
            if (gone.Length > 0) _posts.Store.Resolve(gone, InboxRule.PosterGoneReason);
        }
        catch (Exception ex)
        {
            ServerLog.Log($"program question: sweep failed ({ex.GetType().Name})");
        }
    }

    /// <summary>Whether the process a round is bound to has ended; its number may be another one's by now.</summary>
    private bool ProcessGone(PostRound round) => round.Pid is { } pid && ProcessStart(pid) is var start
        && (start is null || (round.PidStart is { } was && start != was));

    /// <summary>
    /// A process's start time: Linux <c>/proc/&lt;pid&gt;/stat</c> field 22 (what OSC 7577's owner check reads), elsewhere
    /// the runtime's. Null when there is no such process. A host that cannot tell keeps the round (spec, Binding).
    /// </summary>
    internal static ulong? OsProcessStart(int pid)
    {
        if (pid <= 0) return null;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                return ulong.Parse(fields[19], CultureInfo.InvariantCulture);
            }
            using var proc = Process.GetProcessById(pid);
            return (ulong)proc.StartTime.ToUniversalTime().Ticks;
        }
        catch (Exception)
        {
            return null;
        }
    }
}

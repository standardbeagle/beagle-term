namespace BeagleTerm.App.Handlers;

/// <summary>
/// How one request is answered: where its result and its failures go, and which ids ride on
/// every reply. Built once per request from its <see cref="RequestIds"/>, so a handler cannot
/// forget to echo them — it has nothing to echo them with but this.
///
/// <para>
/// <c>SmHandler</c> and <c>ProcessHandler</c> each had half a dozen hand-rolled error senders
/// (<c>SendSmError</c>, <c>SendExecError</c>, <c>SendMethodError</c>, <c>SendProcessError</c>, and
/// inline <c>process:error</c> dictionaries) that differed in which ids they carried, by
/// accident as often as by design. What genuinely differs per request is captured here and
/// nowhere else: the error channel (<see cref="ErrorType"/>), the request's own ids (narrowed by
/// the caller where a field would mislead its consumer — a <c>process:error</c> naming a process
/// is read by a chat as "the reattach failed"), and fixed context fields such as the session
/// manager the request addressed.
/// </para>
/// </summary>
internal sealed class ReplyScope
{
    private readonly MessageSender _sender;
    private readonly IReadOnlyDictionary<string, object?> _context;

    private ReplyScope(MessageSender sender, RequestIds ids, string? resultType, string errorType,
        IReadOnlyDictionary<string, object?> context)
    {
        _sender = sender;
        Ids = ids;
        ResultType = resultType;
        ErrorType = errorType;
        _context = context;
    }

    /// <summary>The ids echoed on every reply from this scope.</summary>
    public RequestIds Ids { get; }

    /// <summary>The default success type, when the request has one.</summary>
    public string? ResultType { get; }

    /// <summary>The type every failure from this scope is sent as.</summary>
    public string ErrorType { get; }

    /// <summary>A <c>{method}:result</c> / <c>{method}:error</c> request (the <c>rpc.ts</c> contract).</summary>
    public static ReplyScope ForMethod(MessageSender sender, string method, RequestIds ids)
        => new(sender, ids, MessageSenderReplyExtensions.ResultType(method),
            MessageSenderReplyExtensions.ErrorType(method), Empty);

    /// <summary>A request whose failures go to a named channel (<c>sm:error</c>, <c>process:error</c>, …).</summary>
    public static ReplyScope On(MessageSender sender, string errorType, RequestIds ids, string? resultType = null)
        => new(sender, ids, resultType, errorType, Empty);

    /// <summary>
    /// The same scope with a fixed field on every FAILURE — the session manager the request
    /// addressed, say. Null is not added: absent, never null (the correlation-ids rule).
    /// </summary>
    public ReplyScope WithErrorContext(string name, object? value)
    {
        if (value is null) return this;
        var context = new Dictionary<string, object?>(_context, StringComparer.Ordinal) { [name] = value };
        return new ReplyScope(_sender, Ids, ResultType, ErrorType, context);
    }

    /// <summary>The same scope without a context field (a failure that cannot speak for it).</summary>
    public ReplyScope WithoutErrorContext(string name)
    {
        if (!_context.ContainsKey(name)) return this;
        var context = new Dictionary<string, object?>(_context, StringComparer.Ordinal);
        context.Remove(name);
        return new ReplyScope(_sender, Ids, ResultType, ErrorType, context);
    }

    /// <summary>The same scope failing on another channel.</summary>
    public ReplyScope WithErrorType(string errorType) => new(_sender, Ids, ResultType, errorType, _context);

    /// <summary>Sends <see cref="ResultType"/> with <paramref name="fields"/> plus the ids.</summary>
    public void Result(IDictionary<string, object?>? fields = null)
        => ResultAs(ResultType ?? throw new InvalidOperationException("This request has no default result type"), fields);

    /// <summary>Sends a success under a legacy name (<c>sm:history</c>, <c>process:spawned</c>) plus the ids.</summary>
    public void ResultAs(string type, IDictionary<string, object?>? fields = null)
        => _sender.ReplyAs(type, Ids, fields);

    /// <summary>
    /// Sends <see cref="ErrorType"/>: <c>error</c>, the optional machine-readable <c>code</c>, the
    /// scope's context, any <paramref name="data"/>, then the ids. Fields set earlier win, so a
    /// caller's explicit value is never overwritten by a context default.
    /// </summary>
    public void Error(string message, string? code = null, IReadOnlyDictionary<string, object?>? data = null)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal) { ["error"] = message };
        if (code is not null) fields["code"] = code;
        if (data is not null)
            foreach (var (k, v) in data)
                if (v is not null) fields.TryAdd(k, v);
        foreach (var (k, v) in _context) fields.TryAdd(k, v);
        Ids.MergeInto(fields);
        _sender.Send(ErrorType, fields);
    }

    /// <summary>A progress frame for this request (a connect's stage), carrying the ids.</summary>
    public void Progress(string type, IDictionary<string, object?> fields) => _sender.ReplyAs(type, Ids, fields);

    private static readonly IReadOnlyDictionary<string, object?> Empty =
        new Dictionary<string, object?>(StringComparer.Ordinal);
}

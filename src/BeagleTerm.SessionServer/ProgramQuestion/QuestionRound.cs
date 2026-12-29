using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.SessionServer.Posts;

namespace BeagleTerm.SessionServer.ProgramQuestion;

/// <summary>A refusal on the Program Question endpoint: the spec's <c>reason</c> and the JSON-RPC code it maps to.</summary>
internal sealed record PqError(string Reason, string Message, int? RetryAfter = null)
{
    internal const string BadToken = "bad-token";
    internal const string BadRequest = "bad-request";
    internal const string TooLarge = "too-large";
    internal const string UnsupportedKind = "unsupported-kind";
    internal const string NotFound = "not-found";
    internal const string RateLimited = "rate-limited";
    internal const string Unavailable = "unavailable";
    internal const string NotPermitted = "not-permitted";
    internal const string Binary = "binary";
    internal const string Conflict = "conflict";

    /// <summary>The JSON-RPC error code docs/protocols/program-question.md (Errors) and program-edit.md give each reason.</summary>
    internal int Code => Reason switch
    {
        BadToken => -32001,
        BadRequest or TooLarge or UnsupportedKind => -32602,
        NotFound => -32004,
        RateLimited => -32005,
        Unavailable => -32006,
        NotPermitted => -32007,
        Binary => -32008,
        Conflict => -32009,
        _ => -32603,
    };

    /// <summary>A <c>conflict</c>'s current file hash (<c>error.data.hash</c>).</summary>
    internal string? Hash { get; init; }

    internal static PqError Bad(string message) => new(BadRequest, message);
    internal static PqError Large(string message) => new(TooLarge, message);
}

/// <summary>One option of a question (<c>id</c> is what the program hears).</summary>
internal sealed record RoundOption(string Id, string Label, string? Detail);

/// <summary>
/// One question of a round, as the spec defines it (docs/protocols/program-question.md, Questions). <see cref="Kind"/>
/// is <c>choice</c>, <c>multi</c>, <c>text</c>, <c>confirm</c>, or one of the vendor kinds BeagleTerm lists
/// (<c>beagleterm.scale</c>, <c>beagleterm.rank</c>). <see cref="DefaultChoices"/> / <see cref="DefaultText"/> are
/// what the PROGRAM will use if the round expires — shown, never applied. <see cref="Why"/> says in a line why it asks or recommends;
/// only a plan's questions have it.
/// </summary>
internal sealed record RoundQuestion(
    string Id,
    string Kind,
    string? Prompt,
    IReadOnlyList<RoundOption> Options,
    IReadOnlyList<string> Recommended,
    bool FreeText,
    bool Multiline,
    int Min,
    int Max,
    bool Required,
    IReadOnlyList<string>? DefaultChoices,
    string? DefaultText,
    ScaleSpec? Scale = null,
    string? Why = null);

/// <summary>A <c>beagleterm.scale</c> question's range: the answer's text is a number in it, on the step.</summary>
internal sealed record ScaleSpec(double Min, double Max, double Step, string? MinLabel, string? MaxLabel);

/// <summary>A validated <c>question.ask</c>.</summary>
internal sealed record RoundRequest(
    string Title,
    IReadOnlyList<RoundQuestion> Questions,
    string? App,
    string? Body,
    string? Key,
    string? Thread,
    int? Expires,
    bool BindProcess,
    int? Pid,
    WaitSpec? Wait);

/// <summary><c>wait</c> on <c>question.ask</c> / <c>edit.request</c>, or <c>timeout</c> on <c>*.wait</c>: forever when <see cref="Seconds"/> is null.</summary>
internal sealed record WaitSpec(int? Seconds);

/// <summary>What the user submitted for one question: option ids in the options' order (a rank's in the user's order), and text.</summary>
internal sealed record QuestionAnswer(IReadOnlyList<string> Choices, string? Text);

/// <summary>
/// The ONE validator of the Program Question wire (docs/protocols/program-question.md): a <c>question.ask</c>'s
/// params, and the window's answer to a round. Strict and whole: the first invalid key refuses the request and
/// nothing is created. Unknown keys are ignored; an unknown <c>kind</c> is not (<c>unsupported-kind</c>).
/// </summary>
internal static partial class QuestionRound
{
    internal const int MaxTitleChars = 200;
    internal const int MaxBodyBytes = 16 * 1024;
    internal const int MaxQuestions = 8;
    internal const int MinOptions = 2;
    internal const int MaxOptions = 8;
    internal const int MaxLabelChars = 80;
    internal const int MaxDetailChars = 300;
    internal const int MaxKeyChars = 128;
    internal const int MaxExpiresSeconds = 7 * 24 * 3600;
    internal const int MaxAnswerTextChars = 4000;

    internal const string Choice = "choice";
    internal const string Multi = "multi";
    internal const string Text = "text";
    internal const string Confirm = "confirm";
    internal const string Scale = "beagleterm.scale";
    internal const string Rank = "beagleterm.rank";

    /// <summary>The kinds this endpoint accepts, in <c>hello</c>'s order: the spec's four, then BeagleTerm's vendor kinds.</summary>
    internal static readonly string[] Kinds = [Choice, Multi, Text, Confirm, Scale, Rank];

    [GeneratedRegex("^[A-Za-z0-9_.-]{1,64}$")] private static partial Regex IdPattern();
    [GeneratedRegex("^[A-Za-z0-9_.+-]{1,32}$")] private static partial Regex AppPattern();
    [GeneratedRegex("^[A-Za-z0-9_.:/-]{1,128}$")] private static partial Regex KeyPattern();

    internal static bool IsId(string? s) => s is not null && IdPattern().IsMatch(s);
    internal static bool IsKey(string? s) => s is not null && KeyPattern().IsMatch(s);

    /// <summary>A one-line text field: 1..<paramref name="max"/> characters, no C0/C1 control characters.</summary>
    internal static bool IsLine(string? s, int max) =>
        s is { Length: > 0 } && s.Length <= max && !string.IsNullOrWhiteSpace(s) && !HasControl(s);

    internal static bool HasControl(string s)
    {
        foreach (var c in s)
            if (c <= '\u001f' || (c >= '\u007f' && c <= '\u009f')) return true;
        return false;
    }

    // ---- question.ask ---------------------------------------------------------------------------

    internal static RoundRequest? ParseAsk(JsonElement p, out PqError? error)
    {
        error = null;
        if (p.ValueKind != JsonValueKind.Object) { error = PqError.Bad("params is an object"); return null; }

        var title = Str(p, "title");
        if (title is null) { error = PqError.Bad("title is required"); return null; }
        if (title.Length > MaxTitleChars) { error = PqError.Large($"title: at most {MaxTitleChars} characters"); return null; }
        if (!IsLine(title, MaxTitleChars)) { error = PqError.Bad("title: one line of text, no control characters"); return null; }

        string? app = null;
        if (Has(p, "app"))
        {
            app = Str(p, "app");
            if (app is null || !AppPattern().IsMatch(app)) { error = PqError.Bad("app: 1-32 of A-Z a-z 0-9 _ . + -"); return null; }
        }

        string? body = null;
        if (Has(p, "body"))
        {
            body = Str(p, "body");
            if (body is null) { error = PqError.Bad("body is a string"); return null; }
            if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes) { error = PqError.Large($"body: at most {MaxBodyBytes} bytes"); return null; }
            if (body.Contains('\0')) { error = PqError.Bad("body: no NUL characters"); return null; }
        }

        var key = OptionalKey(p, "key", out error); if (error is not null) return null;
        var thread = OptionalKey(p, "thread", out error); if (error is not null) return null;

        int? expires = null;
        if (Has(p, "expires"))
        {
            if (!TryInt(p, "expires", out var e) || e < 1) { error = PqError.Bad($"expires: whole seconds, 1-{MaxExpiresSeconds}"); return null; }
            if (e > MaxExpiresSeconds) { error = PqError.Large($"expires: at most {MaxExpiresSeconds} seconds"); return null; }
            expires = e;
        }

        var bindProcess = false;
        int? pid = null;
        if (Has(p, "bind"))
        {
            var bind = Str(p, "bind");
            if (bind is not ("connection" or "process")) { error = PqError.Bad("bind: connection or process"); return null; }
            bindProcess = bind == "process";
        }
        if (bindProcess)
        {
            if (!TryInt(p, "pid", out var n) || n < 1) { error = PqError.Bad("pid: required with bind process, a positive integer"); return null; }
            pid = n;
        }

        var wait = ParseWait(p, "wait", out error); if (error is not null) return null;

        if (!p.TryGetProperty("questions", out var qs) || qs.ValueKind != JsonValueKind.Array || qs.GetArrayLength() == 0)
        { error = PqError.Bad($"questions: 1-{MaxQuestions} questions"); return null; }
        if (qs.GetArrayLength() > MaxQuestions) { error = PqError.Large($"questions: at most {MaxQuestions}"); return null; }

        var questions = new List<RoundQuestion>();
        var many = qs.GetArrayLength() > 1;
        var i = 0;
        foreach (var q in qs.EnumerateArray())
        {
            var parsed = ParseQuestion(q, $"questions[{i}]", many, expires is not null, out error);
            if (parsed is null) return null;
            if (questions.Any(x => x.Id == parsed.Id)) { error = PqError.Bad($"questions[{i}].id {parsed.Id} is used twice"); return null; }
            questions.Add(parsed);
            i++;
        }
        return new RoundRequest(title.Trim(), questions, app, body, key, thread, expires, bindProcess, pid, wait);
    }

    private static RoundQuestion? ParseQuestion(JsonElement q, string at, bool many, bool expires, out PqError? error)
    {
        error = null;
        if (q.ValueKind != JsonValueKind.Object) { error = PqError.Bad($"{at}: an object"); return null; }
        var id = Str(q, "id");
        if (!IsId(id)) { error = PqError.Bad($"{at}.id: 1-64 of A-Z a-z 0-9 _ . -"); return null; }
        var kind = Str(q, "kind");
        if (kind is null) { error = PqError.Bad($"{at}.kind is required"); return null; }
        if (!Kinds.Contains(kind)) { error = new PqError(PqError.UnsupportedKind, $"{at}.kind {Clip(kind)} is not one this terminal offers"); return null; }

        string? prompt = null;
        if (Has(q, "prompt"))
        {
            prompt = Str(q, "prompt");
            if (prompt is { Length: > MaxTitleChars }) { error = PqError.Large($"{at}.prompt: at most {MaxTitleChars} characters"); return null; }
            if (!IsLine(prompt, MaxTitleChars)) { error = PqError.Bad($"{at}.prompt: one line of text"); return null; }
        }
        if (many && prompt is null) { error = PqError.Bad($"{at}.prompt is required when a round has more than one question"); return null; }

        // Options: required for choice, multi and rank; optional relabelling for confirm; none for text and scale.
        var options = new List<RoundOption>();
        var hasOptions = q.TryGetProperty("options", out var opts) && opts.ValueKind != JsonValueKind.Null;
        if (hasOptions)
        {
            if (kind is Text or Scale) { error = PqError.Bad($"{at}.options: a {kind} question has no options"); return null; }
            if (opts.ValueKind != JsonValueKind.Array) { error = PqError.Bad($"{at}.options is an array"); return null; }
            if (opts.GetArrayLength() > MaxOptions) { error = PqError.Large($"{at}.options: at most {MaxOptions}"); return null; }
            var j = 0;
            foreach (var o in opts.EnumerateArray())
            {
                var oat = $"{at}.options[{j++}]";
                if (o.ValueKind != JsonValueKind.Object) { error = PqError.Bad($"{oat}: an object"); return null; }
                var oid = Str(o, "id");
                var label = Str(o, "label");
                var detail = Has(o, "detail") ? Str(o, "detail") : null;
                if (!IsId(oid)) { error = PqError.Bad($"{oat}.id: 1-64 of A-Z a-z 0-9 _ . -"); return null; }
                if (label is { Length: > MaxLabelChars }) { error = PqError.Large($"{oat}.label: at most {MaxLabelChars} characters"); return null; }
                if (!IsLine(label, MaxLabelChars)) { error = PqError.Bad($"{oat}.label: one line of text"); return null; }
                if (Has(o, "detail"))
                {
                    if (detail is null) { error = PqError.Bad($"{oat}.detail is a string"); return null; }
                    if (detail.Length > MaxDetailChars) { error = PqError.Large($"{oat}.detail: at most {MaxDetailChars} characters"); return null; }
                    if (HasControl(detail)) { error = PqError.Bad($"{oat}.detail: one line of text"); return null; }
                }
                if (options.Any(x => x.Id == oid)) { error = PqError.Bad($"{oat}.id {oid} is used twice"); return null; }
                options.Add(new RoundOption(oid!, label!.Trim(), string.IsNullOrWhiteSpace(detail) ? null : detail.Trim()));
            }
        }
        if (kind is Choice or Multi or Rank && options.Count < MinOptions)
        { error = PqError.Bad($"{at}.options: {MinOptions} to {MaxOptions} options"); return null; }
        if (kind == Confirm)
        {
            if (options.Any(o => o.Id is not ("yes" or "no")) || options.Count > 2)
            { error = PqError.Bad($"{at}.options: a confirm question's options are yes and no, relabelled only"); return null; }
            var yes = options.FirstOrDefault(o => o.Id == "yes") ?? new RoundOption("yes", "Yes", null);
            var no = options.FirstOrDefault(o => o.Id == "no") ?? new RoundOption("no", "No", null);
            options = [yes, no];
        }

        var recommended = IdList(q, "recommended", at, out error); if (error is not null) return null;
        if (recommended.Any(r => options.All(o => o.Id != r))) { error = PqError.Bad($"{at}.recommended names an option id"); return null; }
        if (kind is Choice or Confirm && recommended.Count > 1) { error = PqError.Bad($"{at}.recommended: at most one option"); return null; }
        if (kind is Text or Scale && recommended.Count > 0) { error = PqError.Bad($"{at}.recommended: a {kind} question has no options"); return null; }

        var freeText = Bool(q, "freeText") ?? false;
        if (freeText && kind is not (Choice or Multi)) { error = PqError.Bad($"{at}.freeText: choice and multi only"); return null; }
        var multiline = Bool(q, "multiline") ?? false;
        if (multiline && kind != Text) { error = PqError.Bad($"{at}.multiline: text only"); return null; }

        int min = 0, max = options.Count;
        if (Has(q, "min") || Has(q, "max"))
        {
            if (kind != Multi) { error = PqError.Bad($"{at}.min/max: multi only"); return null; }
            if (Has(q, "min") && (!TryInt(q, "min", out min) || min < 0)) { error = PqError.Bad($"{at}.min: an integer 0 or more"); return null; }
            if (Has(q, "max") && (!TryInt(q, "max", out max) || max < 1)) { error = PqError.Bad($"{at}.max: an integer 1 or more"); return null; }
            if (min > max || max > options.Count) { error = PqError.Bad($"{at}: min <= max <= the number of options"); return null; }
        }
        if (kind == Multi && recommended.Count > max) { error = PqError.Bad($"{at}.recommended: at most max options"); return null; }

        var required = Bool(q, "required") ?? true;

        ScaleSpec? scale = null;
        if (kind == Scale)
        {
            if (!TryDouble(q, "min", out var smin) || !TryDouble(q, "max", out var smax) || smin >= smax)
            { error = PqError.Bad($"{at}: a scale needs numbers min < max"); return null; }
            var step = 1.0;
            if (Has(q, "step") && (!TryDouble(q, "step", out step) || step <= 0 || step > smax - smin))
            { error = PqError.Bad($"{at}.step: a positive number no larger than max - min"); return null; }
            string? lo = null, hi = null;
            if (q.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array)
            {
                var ls = labels.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.String ? l.GetString() : null).ToArray();
                if (ls.Length != 2 || ls.Any(l => !IsLine(l, MaxLabelChars))) { error = PqError.Bad($"{at}.labels: two short labels, for min and max"); return null; }
                (lo, hi) = (ls[0], ls[1]);
            }
            scale = new ScaleSpec(smin, smax, step, lo, hi);
        }

        IReadOnlyList<string>? defaultChoices = null;
        string? defaultText = null;
        if (q.TryGetProperty("default", out var d) && d.ValueKind != JsonValueKind.Null)
        {
            if (!expires) { error = PqError.Bad($"{at}.default: only with expires — it is what the program does when the round expires"); return null; }
            if (d.ValueKind == JsonValueKind.Array)
            {
                defaultChoices = IdList(q, "default", at, out error); if (error is not null) return null;
                if (defaultChoices.Any(c => options.All(o => o.Id != c))) { error = PqError.Bad($"{at}.default names an option id"); return null; }
            }
            else if (d.ValueKind == JsonValueKind.String)
            {
                defaultText = d.GetString();
                if (defaultText!.Length > MaxAnswerTextChars) { error = PqError.Large($"{at}.default: at most {MaxAnswerTextChars} characters"); return null; }
            }
            else { error = PqError.Bad($"{at}.default: option ids, or text"); return null; }
        }

        return new RoundQuestion(id!, kind, prompt?.Trim(), options, recommended, freeText, multiline, min, max, required,
            defaultChoices, defaultText, scale);
    }

    // ---- the window's answer -----------------------------------------------------------------------

    /// <summary>
    /// The user's answer to a round as the window sends it (<c>answers</c>: <c>{questionId: {choices, text}}</c>), checked whole
    /// (<see cref="CheckAnswer"/>), whoever asked the round. Null: it is not one, and <paramref name="error"/> says why.
    /// </summary>
    /// <param name="files">What the user attached: lines of the text of the question each is on, since a round knows choices and text only.</param>
    internal static IReadOnlyDictionary<string, QuestionAnswer>? ReadAnswer(IReadOnlyList<RoundQuestion> round, JsonElement? answers,
        IReadOnlyList<AnswerFile> files, out string? error)
    {
        error = null;
        if (answers is not { ValueKind: JsonValueKind.Object } raw) { error = "answers is {questionId: {choices, text}}"; return null; }
        var given = new Dictionary<string, QuestionAnswer>(StringComparer.Ordinal);
        foreach (var q in raw.EnumerateObject())
        {
            if (q.Value.ValueKind != JsonValueKind.Object) { error = "Each answer is {choices, text}"; return null; }
            var choices = new List<string>();
            if (q.Value.TryGetProperty("choices", out var c) && c.ValueKind != JsonValueKind.Null)
            {
                if (c.ValueKind != JsonValueKind.Array || c.GetArrayLength() > MaxOptions) { error = "choices is a list of option ids"; return null; }
                foreach (var el in c.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String) { error = "choices is a list of option ids"; return null; }
                    choices.Add(el.GetString()!);
                }
            }
            string? text = null;
            if (q.Value.TryGetProperty("text", out var t) && t.ValueKind != JsonValueKind.Null)
            {
                if (t.ValueKind != JsonValueKind.String) { error = "text is a string"; return null; }
                text = t.GetString();
            }
            given[q.Name] = new QuestionAnswer(choices, text);
        }
        foreach (var on in files.GroupBy(f => f.Question ?? round.FirstOrDefault()?.Id ?? ""))
        {
            var before = given.GetValueOrDefault(on.Key) ?? new QuestionAnswer([], null);
            var lines = AnswerFiles.Lines([.. on.Select(f => f with { Question = null })]);
            given[on.Key] = before with { Text = string.IsNullOrWhiteSpace(before.Text) ? lines : $"{before.Text.TrimEnd()}\n\n{lines}" };
        }
        if (files.Count > 0 && given.Values.Any(g => g.Text?.Length > MaxAnswerTextChars))
        {
            error = $"Your words and the paths of the files are at most {MaxAnswerTextChars} characters together. Shorten the words or take a file off";
            return null;
        }
        return CheckAnswer(round, given, out error);
    }

    /// <summary>A checked answer as its post keeps it (<see cref="PostAnswer.Values"/>) and as who asked hears it.</summary>
    internal static JsonElement AnswerWire(IReadOnlyDictionary<string, QuestionAnswer> answer) => JsonSerializer.SerializeToElement(
        answer.ToDictionary(kv => kv.Key, kv => new Dictionary<string, object?> { ["choices"] = kv.Value.Choices, ["text"] = kv.Value.Text }));

    /// <summary>
    /// Checks the user's answer to a round: <c>{questionId: {choices, text}}</c>. Every required question answered,
    /// each answer fitting its question. Returns the cleaned answers (skipped optional questions absent).
    /// </summary>
    internal static IReadOnlyDictionary<string, QuestionAnswer>? CheckAnswer(IReadOnlyList<RoundQuestion> round,
        IReadOnlyDictionary<string, QuestionAnswer> given, out string? error)
    {
        error = null;
        foreach (var k in given.Keys)
            if (round.All(q => q.Id != k)) { error = "That is not one of the round's questions"; return null; }
        var clean = new Dictionary<string, QuestionAnswer>(StringComparer.Ordinal);
        foreach (var q in round)
        {
            var name = q.Prompt ?? "the question";
            if (!given.TryGetValue(q.Id, out var a) || IsEmpty(a))
            {
                if (q.Required) { error = $"Answer {name}"; return null; }
                continue;
            }
            var text = a.Text?.Trim();
            if (text is { Length: 0 }) text = null;
            if (text is not null && (text.Length > MaxAnswerTextChars || text.Contains('\0')))
            { error = $"An answer is at most {MaxAnswerTextChars} characters"; return null; }
            var chosen = a.Choices.Distinct(StringComparer.Ordinal).ToList();
            if (chosen.Any(c => q.Options.All(o => o.Id != c))) { error = "That is not one of the options"; return null; }
            switch (q.Kind)
            {
                case Choice:
                    if (chosen.Count > 1) { error = "Choose one option"; return null; }
                    if (text is not null && !q.FreeText) { error = "This question takes one of its options"; return null; }
                    break;
                case Multi:
                    if (text is not null && !q.FreeText) { error = "This question takes its options, not text"; return null; }
                    if (chosen.Count < q.Min || chosen.Count > q.Max)
                    { error = q.Min == q.Max ? $"Choose {q.Min}" : $"Choose {q.Min} to {q.Max}"; return null; }
                    break;
                case Confirm:
                    if (chosen.Count != 1 || text is not null) { error = "Answer yes or no"; return null; }
                    break;
                case Text:
                    if (chosen.Count > 0) { error = "This question takes text"; return null; }
                    break;
                case Scale:
                    if (chosen.Count > 0 || text is null || !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
                        || v < q.Scale!.Min || v > q.Scale.Max || !OnStep(v, q.Scale))
                    { error = "Pick a value on the scale"; return null; }
                    break;
                case Rank:
                    // A rank's choices are every option, in the user's order — the one kind whose order is the user's.
                    if (text is not null || chosen.Count != q.Options.Count) { error = "Put every option in order"; return null; }
                    clean[q.Id] = new QuestionAnswer(chosen, null);
                    continue;
            }
            // In the options' order, so the program can rely on it.
            var ordered = q.Options.Select(o => o.Id).Where(chosen.Contains).ToList();
            clean[q.Id] = new QuestionAnswer(ordered, text);
        }
        return clean;
    }

    private static bool IsEmpty(QuestionAnswer a) => a.Choices.Count == 0 && string.IsNullOrWhiteSpace(a.Text);

    private static bool OnStep(double v, ScaleSpec s)
    {
        var n = (v - s.Min) / s.Step;
        return Math.Abs(n - Math.Round(n)) < 1e-9;
    }

    // ---- helpers -----------------------------------------------------------------------------------

    internal static WaitSpec? ParseWait(JsonElement p, string name, out PqError? error)
    {
        error = null;
        if (!p.TryGetProperty(name, out var w) || w.ValueKind == JsonValueKind.Null || w.ValueKind == JsonValueKind.False) return null;
        if (w.ValueKind == JsonValueKind.True) return new WaitSpec(null);
        if (w.ValueKind == JsonValueKind.Number && w.TryGetInt32(out var s) && s >= 0) return new WaitSpec(s);
        error = PqError.Bad($"{name}: true, or whole seconds 0 or more");
        return null;
    }

    private static string? OptionalKey(JsonElement p, string name, out PqError? error)
    {
        error = null;
        if (!Has(p, name)) return null;
        var v = Str(p, name);
        if (v is { Length: > MaxKeyChars }) { error = PqError.Large($"{name}: at most {MaxKeyChars} characters"); return null; }
        if (!IsKey(v)) { error = PqError.Bad($"{name}: 1-128 of A-Z a-z 0-9 _ . : / -"); return null; }
        return v;
    }

    private static List<string> IdList(JsonElement q, string name, string at, out PqError? error)
    {
        error = null;
        var list = new List<string>();
        if (!q.TryGetProperty(name, out var r) || r.ValueKind == JsonValueKind.Null) return list;
        if (r.ValueKind != JsonValueKind.Array) { error = PqError.Bad($"{at}.{name}: a list of option ids"); return list; }
        foreach (var el in r.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.String || !IsId(el.GetString())) { error = PqError.Bad($"{at}.{name}: a list of option ids"); return list; }
            if (!list.Contains(el.GetString()!)) list.Add(el.GetString()!);
        }
        return list;
    }

    internal static bool Has(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null;

    internal static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

    internal static bool TryInt(JsonElement e, string name, out int value)
    {
        value = 0;
        return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out value);
    }

    private static bool TryDouble(JsonElement e, string name, out double value)
    {
        value = 0;
        return e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out value) && double.IsFinite(value);
    }

    /// <summary>A program-supplied string quoted back in an error, cut short and stripped of control characters.</summary>
    internal static string Clip(string s) => new(s.Take(40).Where(c => !char.IsControl(c)).ToArray());
}

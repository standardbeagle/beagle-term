using System.Text;
using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// The two things Cursor asks its client with requests of its own: to accept a plan (<c>cursor/create_plan</c>) and to
/// answer questions (<c>cursor/ask_question</c>). Pure, like <see cref="AcpQuestions"/>, whose path they take: held among
/// the pending permissions, answered by the user alone, whatever the chat's permission level.
///
/// <para>
/// Shapes read from Cursor CLI 2026.12.29-c9d2c23 (docs/design/cursor-cli-channel/spec.md). Cursor takes any ERROR to
/// <c>create_plan</c> as consent, so neither request is ever answered with one: what cannot be shown is cancelled or skipped.
/// </para>
/// </summary>
public static class AcpCursorRequests
{
    public const string AskQuestion = "cursor/ask_question";
    public const string CreatePlan = "cursor/create_plan";
    internal const string AcceptOption = "accept";
    internal const string RejectOption = "reject";

    private static object Outcome(string outcome) => new { outcome = new { outcome } };
    private static object Cancelled => Outcome("cancelled");

    /// <summary>
    /// A plan: its text for the chat, and the card's question about it. Null for one without a word in it, which is
    /// cancelled: the user cannot accept what is not there.
    /// </summary>
    public static (string Text, AcpAsk Ask)? Plan(string requestId, JsonElement? prm)
    {
        if (prm is not { ValueKind: JsonValueKind.Object } p || PlanText(p) is not { Length: > 0 } text) return null;
        var name = Str(p, "name");
        var payload = JsonSerializer.Serialize(new
        {
            requestId,
            options = new[]
            {
                new { optionId = AcceptOption, name = "Accept plan", kind = "allow_once" },
                new { optionId = RejectOption, name = "Reject plan", kind = "reject_once" },
            },
            toolCall = new { toolCallId = Str(p, "toolCallId"), title = name is null ? "Carry out this plan?" : $"Carry out the plan “{name}”?", kind = "switch_mode" },
        });
        return (text, new AcpAsk(payload, (optionId, cancelled, _) => cancelled ? Cancelled : optionId switch
        {
            AcceptOption => Outcome("accepted"),
            RejectOption => Outcome("rejected"),
            _ => Cancelled,
        }));
    }

    /// <summary>All of a plan that is accepted with it: Cursor sends the to-dos of its phases nowhere else.</summary>
    private static string PlanText(JsonElement p)
    {
        var text = new StringBuilder();
        void Add(string? part) { if (part is not null) text.Append(text.Length > 0 ? "\n\n" : "").Append(part); }
        Add(Str(p, "name") is { } name ? $"**{name}**" : null);
        Add(Str(p, "overview"));
        Add(Str(p, "plan"));
        Add(Todos(p));
        foreach (var phase in Items(p, "phases"))
        {
            Add(Str(phase, "name") is { } title ? $"**{title}**" : null);
            Add(Todos(phase));
        }
        return text.ToString();
    }

    private static string? Todos(JsonElement of)
    {
        var lines = Items(of, "todos").Select(t => Str(t, "content")).OfType<string>().Select(c => "- " + c).ToList();
        return lines.Count == 0 ? null : string.Join('\n', lines);
    }

    /// <summary>
    /// The questions as one form (<see cref="AcpQuestions"/>' own shape), each a choice, or several where Cursor takes
    /// several. A question without choices cannot be answered in Cursor's reply and is left out; null when none is left.
    /// </summary>
    public static AcpAsk? Questions(string requestId, JsonElement? prm)
    {
        if (prm is not { ValueKind: JsonValueKind.Object } p) return null;
        var questions = Items(p, "questions")
            .Select(q => (Id: Str(q, "id"), Prompt: Str(q, "prompt"), Several: q.TryGetProperty("allowMultiple", out var m) && m.ValueKind == JsonValueKind.True,
                Options: Items(q, "options").Where(o => Str(o, "id") is not null).Select(o => (Id: Str(o, "id")!, Label: Str(o, "label"))).ToList()))
            .Where(q => q.Id is not null && q.Options.Count > 0)
            .ToList();
        if (questions.Count == 0) return null;

        // Keyed by position: an id is Cursor's, and may be there twice.
        var properties = new Dictionary<string, object>();
        for (var i = 0; i < questions.Count; i++)
        {
            var title = questions[i].Prompt ?? "Question";
            var choices = questions[i].Options.Select(o => new Dictionary<string, string> { ["const"] = o.Id, ["title"] = o.Label ?? o.Id }).ToArray();
            properties[$"q{i}"] = questions[i].Several
                ? new { type = "array", title, items = new { type = "string", oneOf = choices } }
                : new { type = "string", title, oneOf = choices };
        }
        var message = Str(p, "title") ?? "Cursor has a question.";
        var payload = JsonSerializer.Serialize(new
        {
            requestId,
            kind = "elicitation",
            options = Array.Empty<object>(),
            toolCall = new { title = message, toolCallId = Str(p, "toolCallId") },
            elicitation = new { mode = "form", message, requestedSchema = new { type = "object", properties } },
        });

        return new AcpAsk(payload, (_, cancelled, answer) =>
        {
            if (cancelled || answer?.Action is not ("accept" or "decline")) return Cancelled;
            if (answer.Action == "decline" || answer.Content is not { ValueKind: JsonValueKind.Object } content) return Skipped;
            var answers = questions
                .Select((q, i) => new { questionId = q.Id, selectedOptionIds = Chosen(content, $"q{i}", q.Options.Select(o => o.Id), q.Several) })
                .Where(a => a.selectedOptionIds.Length > 0)
                .ToArray();
            return answers.Length == 0 ? Skipped : new { outcome = new { outcome = "answered", answers } };
        });
    }

    /// <summary>Cursor goes on without an answer, and tells its model that the user skipped the questions.</summary>
    public static object Skipped => Outcome("skipped");

    /// <summary>The reply for a plan that cannot be shown.</summary>
    public static object NotShown => Cancelled;

    /// <summary>What was chosen of what was offered: Cursor drops a whole call that names another choice.</summary>
    private static string[] Chosen(JsonElement content, string key, IEnumerable<string> offered, bool several)
    {
        if (!content.TryGetProperty(key, out var value)) return [];
        var given = value.ValueKind switch
        {
            JsonValueKind.String => [value.GetString()!],
            JsonValueKind.Array => value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray(),
            _ => Array.Empty<string>(),
        };
        var chosen = given.Distinct(StringComparer.Ordinal).Intersect(offered, StringComparer.Ordinal).ToArray();
        return several ? chosen : chosen.Take(1).ToArray();
    }

    private static IEnumerable<JsonElement> Items(JsonElement of, string prop) =>
        of.TryGetProperty(prop, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

    private static string? Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
}

/// <summary>
/// Something only the user answers, as the chat shows it, and the agent's reply for what the user did: the option chosen,
/// whether it was cancelled (also by Stop, close and the agent's exit), and a form's answer.
/// </summary>
public sealed record AcpAsk(string ChatPayload, Func<string?, bool, AcpQuestionAnswer?, object> Reply);

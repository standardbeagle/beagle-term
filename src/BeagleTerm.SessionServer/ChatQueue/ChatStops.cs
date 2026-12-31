using System.Text.Json.Serialization;
using BeagleTerm.SessionServer.Capabilities.ClaudeAccounts;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Claude did not take a message: it is signed out, or its usage limit is reached (docs/features/ai-integration.md). The message goes back to
/// the front of the chat's queue, which waits for this one thing.
/// </summary>
/// <param name="Reason"><see cref="ChatQueuePauses.SignedOut"/> or <see cref="ChatQueuePauses.LimitReached"/>.</param>
/// <param name="Text">What is sent once Claude takes messages again.</param>
/// <param name="Until">When the limit ends, as Claude said; null when it did not.</param>
internal sealed record ChatRefusal(string Reason, string Text, DateTimeOffset? Until = null);

/// <summary>What a queue that waits because of a <see cref="ChatRefusal"/> keeps with its reason, also on disk.</summary>
/// <param name="GoesOn">The user chose that it goes on by itself when the limit ends. Never so by itself.</param>
/// <param name="Before">Why the queue already waited for the user before the refusal, and does again after it.</param>
internal sealed record ChatRefusalWait(
    [property: JsonPropertyName("until")] DateTimeOffset? Until = null,
    [property: JsonPropertyName("goesOn")] bool GoesOn = false,
    [property: JsonPropertyName("before")] string? Before = null);

/// <summary>What one <c>/claude</c> turn did, from its stream: enough to tell a refusal, and what to send again after it.</summary>
internal sealed class ClaudeTurnSoFar
{
    /// <summary>Said to go on with a turn that had already worked, or whose message was more than text. The conversation has the message.</summary>
    internal const string GoOn = "continue";

    /// <summary>The user's message, word for word; null when it cannot be given again as text.</summary>
    public string? Message { get; init; }
    /// <summary>Claude answered or used a tool.</summary>
    public bool Worked { get; private set; }
    /// <summary>The error and the words of the CLI's own message in place of an answer.</summary>
    public (string Error, string Words)? Refused { get; set; }
    /// <summary>The turn of a message that went in while this one ran.</summary>
    public ClaudeTurnSoFar? Next { get; private set; }

    /// <summary>Claude answers or uses a tool. An error before it was one the CLI got over by itself.</summary>
    public void Works() => (Worked, Refused) = (true, null);

    public void Then(ClaudeTurnSoFar turn)
    {
        var last = this;
        while (last.Next is { } next) last = next;
        last.Next = turn;
    }

    /// <summary>
    /// Why this turn was refused, or null for any other end. <paramref name="limitUntil"/>: the end of a used-up limit as the stream reported it.
    /// A busy service answers <c>rate_limit</c> too, so that word alone is no used-up limit.
    /// </summary>
    public ChatRefusal? Refusal(DateTimeOffset? limitUntil, DateTimeOffset now)
    {
        if (Refused is not { } refused) return null;
        var again = Worked || Message is not { Length: > 0 and <= ChatQueueService.MaxTextChars } ? GoOn : Message;
        // A wrong key given to the CLI from outside is no sign-in of its own, and signing in would not help.
        if (refused.Words.Contains("external API key", StringComparison.OrdinalIgnoreCase)) return null;
        if (refused.Error == "authentication_failed" || refused.Words.Contains("run /login", StringComparison.OrdinalIgnoreCase))
            return new(ChatQueuePauses.SignedOut, again);
        var until = limitUntil > now ? limitUntil : null;
        return ClaudeAccountRules.SaysLimit(refused.Words) || (refused.Error == "rate_limit" && until is not null)
            ? new(ChatQueuePauses.LimitReached, again, until) : null;
    }
}

using System.Text;
using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>
/// Reads back what a GitHub Copilot SDK chat left on this host, after BeagleTerm stopped running the SDK.
///
/// <para>
/// <c>/pilot</c> used to drive the Copilot SDK in this daemon, journaling each chat's notifications
/// (<c>copilot.delta</c>, <c>copilot.toolStart</c>, ...) under transcript kind <c>copilot</c>, keyed by the chat's
/// session id. The SDK is gone — Copilot CLI is an ACP agent now (<c>/acp copilot</c>) — but those files are the
/// user's conversations and a desktop may still record the chats (<c>kind: 'copilot'</c>). A transcript is core data,
/// so nothing here deletes one; this is the one read that brings a recorded chat back, read-only.
/// </para>
/// <para>
/// <c>copilot.transcript {sessionId}</c> answers <c>{ sessionId, found, messages, lastActivityUtc? }</c>. The reader
/// is deliberately small: it folds the recorded stream into the messages a chat shows (the agent's text per turn,
/// the tools it ran, its errors) and drops everything that only meant something while the agent ran — reasoning,
/// usage, permission prompts. The user's own prompts were never recorded by the daemon, so they are not in it.
/// </para>
/// </summary>
internal sealed class LegacyCopilotTranscripts : RpcHandlerBase
{
    /// <summary>The transcript kind the Copilot SDK chats were journaled under.</summary>
    public const string TranscriptKind = "copilot";

    private readonly TranscriptStore? _transcripts;

    public LegacyCopilotTranscripts(TranscriptStore? transcripts)
    {
        _transcripts = transcripts;
        Register("copilot.transcript", RpcWork.Plumbing, HandleTranscript);
    }

    /// <summary>One message of a recovered chat.</summary>
    internal sealed record Message(string Role, string Content);

    private async Task HandleTranscript(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (request.IsNotification) return;

        var sessionId = request.GetStringParam("sessionId");
        if (string.IsNullOrEmpty(sessionId))
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing required 'sessionId' parameter", ct);
            return;
        }

        RecoveredTranscript? transcript = null;
        if (_transcripts is { } store)
        {
            // A failed read is not evidence that no transcript exists: an error, never found:false.
            try { transcript = await store.LoadAsync(TranscriptKind, sessionId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, "copilot.transcript", ex, ct);
                return;
            }
        }

        if (transcript is null)
        {
            await client.WriteResponseAsync(request.Id,
                new { sessionId, found = false, messages = Array.Empty<Message>() }, ct);
            return;
        }

        await client.WriteResponseAsync(request.Id, new
        {
            sessionId,
            found = true,
            messages = Fold(transcript.Lines),
            lastActivityUtc = transcript.LastWriteUtc.ToString("O"),
        }, ct);
    }

    /// <summary>
    /// Folds recorded <c>copilot.*</c> notifications into chat messages. A line that is not a notification, or names
    /// a method this does not show, is skipped: a damaged line costs that line, never the conversation.
    /// </summary>
    internal static IReadOnlyList<Message> Fold(IEnumerable<string> lines)
    {
        var messages = new List<Message>();
        var answer = new StringBuilder();

        void EndAnswer()
        {
            if (answer.Length == 0) return;
            messages.Add(new Message("assistant", answer.ToString()));
            answer.Clear();
        }

        foreach (var line in lines)
        {
            string? method;
            JsonElement p;
            try
            {
                using var doc = JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String) continue;
                method = m.GetString();
                p = doc.RootElement.TryGetProperty("params", out var prm) ? prm.Clone() : default;
            }
            catch (JsonException) { continue; }

            switch (method)
            {
                case "copilot.delta":
                    answer.Append(Text(p, "content"));
                    break;
                case "copilot.turnBegan":
                case "copilot.idle":
                    EndAnswer();
                    break;
                case "copilot.toolStart":
                    EndAnswer();
                    var tool = Text(p, "toolName");
                    messages.Add(new Message("tool", $"Ran {(tool.Length > 0 ? tool : "a tool")}"));
                    break;
                case "copilot.error":
                    EndAnswer();
                    messages.Add(new Message("system", $"Error: {Text(p, "error")}"));
                    break;
                case "copilot.exited":
                    EndAnswer();
                    messages.Add(new Message("system", "The Copilot session ended."));
                    break;
            }
        }
        EndAnswer();
        return messages;
    }

    private static string Text(JsonElement p, string name)
        => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? string.Empty
            : string.Empty;
}

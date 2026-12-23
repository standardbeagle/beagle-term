using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer;

/// <summary>What a window typed and the program never read, handed back to that window once (<see cref="UnreadTyping"/>).</summary>
internal sealed partial class ProcessRpcHandler
{
    private const int MaxTypistLength = 64;

    private readonly HeldTyping _heldTyping = new();

    /// <summary>
    /// The terminal block that typed these keys: an id its window made up, and only a window's. Agents and tools name
    /// none, so nothing they type ever lands in the user's command box.
    /// </summary>
    private static string? TypistOf(ServerClient client, JsonRpcRequest request) =>
        client.IsWindow && request.GetStringParam("typist") is { Length: > 0 and <= MaxTypistLength } typist ? typist : null;

    /// <summary>Keys for a process that is already gone from the index.</summary>
    private void HoldRefusedTyping(string processId, string? typist, string base64Data)
    {
        if (typist is null || _heldTyping.Find(processId) is not { } typing) return;
        var keys = new byte[base64Data.Length];
        if (Convert.TryFromBase64String(base64Data, keys, out var length)) typing.Refused(typist, keys[..length]);
    }

    /// <summary>
    /// <c>process.takeUnread {processId, typist}</c>: <c>{text, withheld}</c>, once (<see cref="UnreadText"/>). On the
    /// process's own chain, so it comes after every key the same window sent. The answer goes to the caller only and is
    /// written nowhere else.
    /// </summary>
    private async Task HandleTakeUnread(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        var processId = request.GetStringParam("processId");
        if (string.IsNullOrEmpty(processId))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Missing required 'processId' parameter", cancellationToken);
            return;
        }
        var unread = TypistOf(client, request) is { } typist && _heldTyping.Find(processId) is { } typing
            ? typing.Take(typist)
            : UnreadText.Nothing;
        await client.WriteResponseAsync(request.Id,
            new { processId, text = unread.Text, withheld = unread.Withheld }, cancellationToken);
    }
}

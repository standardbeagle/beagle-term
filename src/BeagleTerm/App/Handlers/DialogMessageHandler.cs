using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>dialog:pick</c> — the window's native file or folder picker, for the places a drop is not the
/// natural gesture (an Upload button on a listing, <c>/upload</c> with no path). A browser file input
/// cannot do this job: it hides the real path, and the host-side transfer needs the real path to read
/// the file by the transport's own means. The picker is injected so the handler never names a window:
/// with none (the dev server, a headless run) it answers an error rather than hanging.
/// </summary>
internal sealed class DialogMessageHandler : IMessageHandler
{
    internal const string NoWindowMessage = "No window is available to show a file picker";
    internal const string FailedMessage = "The file picker could not be opened";

    private readonly MessageSender _sender;
    private readonly Func<bool, Task<string[]>>? _pick;

    /// <param name="pick">Shows the picker (<c>true</c> = folders) and returns the chosen paths, empty on cancel.</param>
    public DialogMessageHandler(MessageSender sender, Func<bool, Task<string[]>>? pick)
    {
        _sender = sender;
        _pick = pick;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register("dialog:pick", HandlePickAsync);

    private async Task HandlePickAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        if (_pick is null)
        {
            _sender.ReplyError("dialog:pick", ids, NoWindowMessage);
            return;
        }

        var folders = payload.TryGetProperty("kind", out var kind) && kind.GetString() == "folders";
        try
        {
            var paths = await _pick(folders);
            _sender.Reply("dialog:pick", ids, new Dictionary<string, object?> { ["paths"] = paths });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[DialogMessageHandler] picker failed: {ex}");
            _sender.ReplyError("dialog:pick", ids, FailedMessage);
        }
    }
}

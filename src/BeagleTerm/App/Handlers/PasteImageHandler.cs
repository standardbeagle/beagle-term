using System.Text.Json;
using BeagleTerm.App.Capabilities;
using BeagleTerm.PowerShell;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>terminal:pasteImage</c>: an image pasted into a terminal, sent on to the host the terminal's
/// session runs on (<c>paste.saveImage</c>) and answered with the path it was stored under. The
/// frontend then pastes that path into the program, which is how an image reaches Claude Code in a
/// WSL or SSH terminal at all — the program cannot see this machine's clipboard.
///
/// <para>
/// The request names the session manager of the terminal it was pasted into, so the image lands on
/// that terminal's host and nowhere else. Transport-blind: the bridge is resolved from the session,
/// and the host decides where the file goes.
/// </para>
/// </summary>
internal sealed class PasteImageHandler : IMessageHandler
{
    internal const string Method = "terminal:pasteImage";

    private readonly MessageSender _sender;
    private readonly Func<string?, Task<ISessionBridge?>> _resolveBridge;

    public PasteImageHandler(MessageSender sender, SessionContextManager sessionContextManager)
        : this(sender, id => SessionContextResolution.ResolveBridgeAsync(sessionContextManager, id)) { }

    internal PasteImageHandler(MessageSender sender, Func<string?, Task<ISessionBridge?>> resolveBridge)
    {
        _sender = sender;
        _resolveBridge = resolveBridge;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register(Method, HandleAsync);

    internal async Task HandleAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var data = JsonPayload.String(payload, "data");
        var mimeType = JsonPayload.String(payload, "mimeType");
        if (string.IsNullOrEmpty(data) || string.IsNullOrEmpty(mimeType))
        {
            _sender.ReplyError(Method, ids, "No image to paste");
            return;
        }
        // The terminal's own host, or nothing: an unnamed request would store the image on the local
        // default session's host, and the program in a WSL/SSH terminal could not open that path.
        if (string.IsNullOrEmpty(ids.RoutingSessionId))
        {
            _sender.ReplyError(Method, ids, "The terminal's session is not known yet");
            return;
        }

        try
        {
            if (await _resolveBridge(ids.RoutingSessionId).ConfigureAwait(false) is not { } bridge)
            {
                _sender.ReplyError(Method, ids, "The terminal's host is not connected");
                return;
            }

            var outcome = await new PasteProxy(bridge)
                .SaveImageAsync(data, mimeType, GuiRequestCancellation.Token).ConfigureAwait(false);
            if (outcome.Result is not { } saved)
            {
                _sender.ReplyError(Method, ids, outcome.Error ?? "The terminal's host could not store the image");
                return;
            }

            _sender.Reply(Method, ids, new Dictionary<string, object?>
            {
                ["path"] = saved.Path,
                ["bytes"] = saved.Bytes,
            });
        }
        catch (OperationCanceledException)
        {
            _sender.ReplyError(Method, ids, "Paste cancelled");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PasteImageHandler] paste failed: {ex}");
            _sender.ReplyError(Method, ids, ErrorSanitizer.ForClient(ex));
        }
    }
}

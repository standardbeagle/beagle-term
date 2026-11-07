using System.Text.Json;
using BeagleTerm.App.Handlers;

namespace BeagleTerm.App.Browser;

/// <summary>
/// Window-side messages for browser panels. <c>browser:proxy</c> asks for the loopback proxy URL of an
/// address; <c>browser:result</c> is the window's answer to a <c>browser:command</c> the hub sent.
/// </summary>
internal sealed class BrowserMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly BrowserHub _hub;

    public BrowserMessageHandler(MessageSender sender, BrowserHub hub)
    {
        _sender = sender;
        _hub = hub;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("browser:proxy", p => { HandleProxy(p); return Task.CompletedTask; });
        register("browser:result", p => { _hub.Complete(p); return Task.CompletedTask; });
    }

    private void HandleProxy(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var url = payload.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(url))
        {
            _sender.ReplyError("browser:proxy", ids, "browser:proxy requires 'url'");
            return;
        }

        try
        {
            var (proxyUrl, targetUrl, origin) = _hub.Resolve(url);
            _sender.Reply("browser:proxy", ids, new Dictionary<string, object?>
            {
                ["proxyUrl"] = proxyUrl,
                ["targetUrl"] = targetUrl,
                ["origin"] = origin,
            });
        }
        catch (BeagleTerm.Terminal.ControlCommandException ex)
        {
            _sender.ReplyError("browser:proxy", ids, ex.Message);
        }
        catch (Exception)
        {
            _sender.ReplyError("browser:proxy", ids, "The address could not be opened in a browser panel");
        }
    }
}

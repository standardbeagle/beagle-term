using System.Text.Json;
using BeagleTerm.Services.Diagnostics;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Emits backend diagnostic configuration on frontend request.
///
/// Frontend sends <c>config:trace:subscribe</c> once on WebSocket connect; backend
/// replies with <c>config:trace</c> payload <c>{ categories: string[] }</c> reflecting
/// the currently enabled BEAGLE_TRACE categories. The frontend console shim uses this
/// to mirror gating for <c>console.debug('[beagle-trace]', ...)</c> emission.
///
/// When BEAGLE_TRACE is unset, <c>categories</c> is an empty array — the shim then
/// emits nothing (zero-cost path preserved on the frontend).
/// </summary>
internal sealed class ConfigHandler : IMessageHandler
{
    private readonly MessageSender _sender;

    public ConfigHandler(MessageSender sender)
    {
        _sender = sender;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("config:trace:subscribe", _ => { SendTraceConfig(); return Task.CompletedTask; });
    }

    internal void SendTraceConfig()
    {
        var categories = BeagleTrace.EnabledCategoryNames();
        _sender.Send("config:trace", new { categories });
    }
}

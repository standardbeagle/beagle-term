using System.Collections.Concurrent;
using System.Text.Json;
using BeagleTerm.Plugins;
using BeagleTerm.PowerShell;

namespace BeagleTerm.App.Handlers;

internal sealed class PluginsHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly PluginService _pluginService;
    private readonly SessionManager _sessionManager;

    // Track which sessions have had plugin functions injected
    private readonly ConcurrentDictionary<string, byte> _pluginInjectedSessions = new();

    public PluginsHandler(
        MessageSender sender,
        PluginService pluginService,
        SessionManager sessionManager)
    {
        _sender = sender;
        _pluginService = pluginService;
        _sessionManager = sessionManager;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("plugins:list", _ => { HandlePluginsList(); return Task.CompletedTask; });
        register("plugins:enable", p => { HandlePluginsSwitch(p, enable: true); return Task.CompletedTask; });
        register("plugins:disable", p => { HandlePluginsSwitch(p, enable: false); return Task.CompletedTask; });
        register("plugins:refresh", p => { HandlePluginsRefresh(p); return Task.CompletedTask; });
    }

    /// <summary>
    /// Handles dynamic plugin:name:type messages routed from MessageRouter.
    /// </summary>
    internal void HandlePluginMessage(string type, JsonElement payload)
    {
        var parts = type.Split(':', 3);
        if (parts.Length < 3 || string.IsNullOrEmpty(parts[1]) || string.IsNullOrEmpty(parts[2]))
        {
            _sender.SendError($"Invalid plugin message format: {type} (expected plugin:name:type)", RequestIds.From(payload));
            return;
        }

        var pluginName = parts[1];
        var messageType = parts[2];

        var plugin = _pluginService.GetPlugin(pluginName);
        if (plugin == null)
        {
            _sender.Send($"plugin:{pluginName}:error", new
            {
                error = $"Plugin not found: {pluginName}",
                originalType = messageType
            });
            return;
        }

        if (!plugin.Enabled)
        {
            _sender.Send($"plugin:{pluginName}:error", new
            {
                error = $"Plugin is disabled: {pluginName}",
                originalType = messageType
            });
            return;
        }

        // Plugin variable injection and event firing need direct runspace access: SetVariable
        // injects a live .NET object (PluginMessageSender, which calls back into this process's
        // MessageSender), and that cannot cross the bridge. So plugins keep ONE GUI-side runspace
        // of their own — the SessionManager's default session, built on the first plugin message
        // and never before. It is the only PowerShell host the GUI builds; tabs no longer get one.
        var session = _sessionManager.GetOrCreateDefaultSession();
        EnsurePluginFunctionsInjected(session);

        string payloadJson;
        try
        {
            payloadJson = payload.ValueKind != JsonValueKind.Undefined
                ? payload.GetRawText()
                : "{}";
        }
        catch
        {
            payloadJson = "{}";
        }

        session.SetVariable("__PluginName", pluginName);
        session.SetVariable("__PluginMessageType", messageType);
        session.SetVariable("__PluginPayload", payloadJson);
        session.SetVariable("__PluginMessage", new Dictionary<string, object?>
        {
            ["PluginName"] = pluginName,
            ["Type"] = messageType,
            ["Payload"] = payloadJson,
            ["FullType"] = type
        });

        try
        {
            var runspace = session.GetRunspace();
            using var ps = System.Management.Automation.PowerShell.Create();
            ps.Runspace = runspace;

            ps.AddScript(@$"
                $eventArgs = [PSCustomObject]@{{
                    PluginName = '{EscapePsString(pluginName)}'
                    Type = '{EscapePsString(messageType)}'
                    Payload = ($__PluginPayload | ConvertFrom-Json -ErrorAction SilentlyContinue)
                    RawPayload = $__PluginPayload
                }}
                $null = New-Event -SourceIdentifier 'BeaglePluginMessage' -MessageData $eventArgs -ErrorAction SilentlyContinue
                $null = New-Event -SourceIdentifier 'BeaglePluginMessage:{EscapePsString(pluginName)}' -MessageData $eventArgs -ErrorAction SilentlyContinue
            ");
            ps.Invoke();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"Failed to fire plugin event for {pluginName}: {ex.Message}");
        }
    }

    private void HandlePluginsList()
    {
        var plugins = _pluginService.GetPlugins().Select(p => new
        {
            p.Name,
            p.Version,
            p.Author,
            p.Description,
            p.Enabled,
            Widgets = p.Widgets.ToDictionary(
                kv => kv.Key,
                kv => new
                {
                    Component = $"/plugins/{p.Name}/{kv.Value.Component}",
                    kv.Value.Title,
                    kv.Value.Description
                })
        }).ToList();

        _sender.Send("plugins:list:result", new { plugins });
    }

    /// <summary>
    /// Turns a plugin on or off and answers with the request's ids. The answer goes to every listener of the result
    /// type: the registry follows it whoever asked.
    /// </summary>
    private void HandlePluginsSwitch(JsonElement payload, bool enable)
    {
        var type = enable ? "plugins:enable:result" : "plugins:disable:result";
        var ids = RequestIds.From(payload);
        var name = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
            ? n.GetString()!
            : "";

        void Refuse(string error) => _sender.ReplyAs(type, ids,
            new Dictionary<string, object?> { ["name"] = name, ["success"] = false, ["error"] = error });

        try
        {
            if (!(enable ? _pluginService.EnablePlugin(name) : _pluginService.DisablePlugin(name)))
            {
                Refuse("There is no plugin with that name. Rescan the plugins.");
                return;
            }
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PluginsHandler] {type} failed: {ex}");
            Refuse(ErrorSanitizer.ForClient(ex));
            return;
        }

        _sender.ReplyAs(type, ids, new Dictionary<string, object?> { ["name"] = name, ["success"] = true });
        HandlePluginsList();
    }

    /// <summary>Scans the plugin folder again. The list goes out before the answer, so whoever asked has it by then.</summary>
    private void HandlePluginsRefresh(JsonElement payload)
    {
        const string type = "plugins:refresh:result";
        var ids = RequestIds.From(payload);
        try
        {
            _pluginService.RefreshPlugins();
            HandlePluginsList();
            _sender.ReplyAs(type, ids, new Dictionary<string, object?> { ["success"] = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[PluginsHandler] HandlePluginsRefresh failed: {ex}");
            _sender.ReplyAs(type, ids,
                new Dictionary<string, object?> { ["success"] = false, ["error"] = ErrorSanitizer.ForClient(ex) });
        }
    }

    private void EnsurePluginFunctionsInjected(Session session)
    {
        if (!_pluginInjectedSessions.TryAdd(session.Id, 0))
            return;

        if (session.LanguageLimit is not null)
        {
            session.Refuse("Send-BeaglePluginMessage");
            return;
        }

        var pluginSender = new PluginMessageSender(_sender);
        session.SetVariable("__BeaglePluginSender", pluginSender);

        var runspace = session.GetRunspace();
        using var ps = System.Management.Automation.PowerShell.Create();
        ps.Runspace = runspace;
        ps.AddScript(@"
function Send-BeaglePluginMessage {
    <#
    .SYNOPSIS
        Sends a message from PowerShell back to a specific frontend plugin.

    .DESCRIPTION
        Routes a message through the BeagleTerm message transport to the
        specified plugin. The message arrives at the plugin's on() handler
        with the given type and payload.

    .PARAMETER PluginName
        The name of the target plugin (e.g. 'docker-container-widget').

    .PARAMETER Type
        The message type within the plugin namespace (e.g. 'containerLogs').

    .PARAMETER Payload
        A hashtable, PSCustomObject, or any object to send as the message payload.
        Will be serialized to JSON for transport.

    .EXAMPLE
        Send-BeaglePluginMessage -PluginName 'docker-container-widget' -Type 'containerLogs' -Payload @{
            name = 'web-app'
            logs = @(
                @{ timestamp = '2024-01-01T00:00:00'; message = 'Starting...' }
            )
        }

    .EXAMPLE
        # Using the current plugin context (from $__PluginName)
        Send-BeaglePluginMessage -PluginName $__PluginName -Type 'actionComplete' -Payload @{
            name = 'web-app'
            action = 'restart'
            success = $true
        }
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true, Position=0)]
        [string]$PluginName,

        [Parameter(Mandatory=$true, Position=1)]
        [string]$Type,

        [Parameter(Mandatory=$true, Position=2)]
        [object]$Payload
    )

    $sender = $global:__BeaglePluginSender
    if ($null -eq $sender) {
        throw 'Plugin message sender not available. This function must be called within a BeagleTerm session.'
    }

    # Convert to JSON string for transport
    $json = if ($Payload -is [string]) {
        $Payload
    } else {
        $Payload | ConvertTo-Json -Depth 10 -Compress
    }

    $sender.Send($PluginName, $Type, $json)
}
");
        ps.Invoke();
    }

    private static string EscapePsString(string value)
    {
        return value.Replace("'", "''");
    }
}

/// <summary>
/// Bridge object injected into PowerShell sessions to allow plugin scripts
/// to send messages back to frontend plugins via the message transport.
/// Called from the Send-BeaglePluginMessage PowerShell function.
/// </summary>
public sealed class PluginMessageSender
{
    private readonly MessageSender _sender;

    internal PluginMessageSender(MessageSender sender)
    {
        _sender = sender;
    }

    /// <summary>
    /// Send a namespaced message to a frontend plugin.
    /// Called from PowerShell: $__BeaglePluginSender.Send('pluginName', 'type', '{"json":"payload"}')
    /// </summary>
    public void Send(string pluginName, string type, string payloadJson)
    {
        if (string.IsNullOrEmpty(pluginName))
            throw new ArgumentException("Plugin name is required", nameof(pluginName));
        if (string.IsNullOrEmpty(type))
            throw new ArgumentException("Message type is required", nameof(type));

        var fullType = $"plugin:{pluginName}:{type}";

        try
        {
            using var doc = JsonDocument.Parse(payloadJson ?? "{}");
            _sender.Send(fullType, doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            _sender.Send(fullType, new { value = payloadJson });
        }
    }
}

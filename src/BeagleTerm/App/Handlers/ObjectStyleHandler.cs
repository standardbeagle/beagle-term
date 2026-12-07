using System.Text.Json;
using BeagleTerm.PowerShell.Styling;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// <c>objects:style-check { stylesheet }</c> → <c>{ diagnostics: [{ line, column, length, severity, message,
/// recovery }] }</c>: what Settings shows under the object stylesheet as the user types. A pure parse
/// (<see cref="ObjectStylesheet"/>, the same parser every render uses on the daemon), so it needs no session and
/// answers before any command has run.
/// </summary>
internal sealed class ObjectStyleHandler : IMessageHandler
{
    private readonly MessageSender _sender;

    public ObjectStyleHandler(MessageSender sender) => _sender = sender;

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("objects:style-check", p => { HandleCheck(p); return Task.CompletedTask; });
    }

    private void HandleCheck(JsonElement payload)
    {
        var scope = ReplyScope.ForMethod(_sender, "objects:style-check", RequestIds.From(payload));
        if (!payload.TryGetProperty("stylesheet", out var el) || el.ValueKind != JsonValueKind.String)
        {
            scope.Error("objects:style-check requires a string 'stylesheet'");
            return;
        }
        var sheet = ObjectStylesheet.Parse(el.GetString());
        scope.Result(new Dictionary<string, object?>
        {
            ["diagnostics"] = sheet.Diagnostics.Select(d => new Dictionary<string, object?>
            {
                ["line"] = d.Line,
                ["column"] = d.Column,
                ["length"] = d.Length,
                ["severity"] = d.Severity,
                ["message"] = d.Message,
                ["recovery"] = d.Recovery,
            }).ToList(),
        });
    }
}

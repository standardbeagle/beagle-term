using System.Text.Json;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Interface for domain-specific message handlers.
/// Each handler registers its supported message types with the router's dispatch table.
/// </summary>
internal interface IMessageHandler
{
    /// <summary>
    /// Register message type handlers with the dispatch table.
    /// </summary>
    void Register(Action<string, Func<JsonElement, Task>> register);
}

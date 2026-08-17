using System.Text.Json;
using BeagleTerm.Pty.Transport;

namespace BeagleTerm.PowerShell;

/// <summary>
/// Environment variable operations delegated from <see cref="BridgeSessionContext"/>.
/// Handles Get/Set/Delete environment variables via JSON-RPC calls through a shared bridge accessor.
/// </summary>
internal sealed class BridgeEnvContext
{
    private readonly Func<CancellationToken, Task<ISessionBridge>> _getBridge;
    /// <summary>
    /// Resolved lazily: the canonical session-manager id is assigned to the owning context AFTER
    /// construction, and capturing the value here would pin the pre-convergence id — which
    /// addresses a different runspace, so env vars set in the terminal would not be visible.
    /// </summary>
    private readonly Func<string> _sessionId;

    public BridgeEnvContext(
        Func<CancellationToken, Task<ISessionBridge>> getBridge,
        Func<string> sessionId)
    {
        _getBridge = getBridge;
        _sessionId = sessionId;
    }

    public Dictionary<string, string> GetEnvironmentVariables()
    {
        return GetEnvironmentVariablesInternalAsync().GetAwaiter().GetResult();
    }

    private async Task<Dictionary<string, string>> GetEnvironmentVariablesInternalAsync()
    {
        try
        {
            var bridge = await _getBridge(default);
            var response = await bridge.SendRequestAsync("ps.getEnvVars",
                new { sessionId = _sessionId() });

            if (!response.IsError && response.Result is { } resultEl
                && resultEl.TryGetProperty("variables", out var varsEl)
                && varsEl.ValueKind == JsonValueKind.Object)
            {
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in varsEl.EnumerateObject())
                {
                    dict[prop.Name] = prop.Value.GetString() ?? "";
                }
                return dict;
            }
        }
        catch
        {
            // Return empty on failure
        }

        return new Dictionary<string, string>();
    }

    public bool SetEnvironmentVariable(string name, string value)
    {
        return SetEnvironmentVariableInternalAsync(name, value).GetAwaiter().GetResult();
    }

    private async Task<bool> SetEnvironmentVariableInternalAsync(string name, string value)
    {
        try
        {
            var bridge = await _getBridge(default);
            var response = await bridge.SendRequestAsync("ps.setEnvVar",
                new { sessionId = _sessionId(), name, value });

            if (!response.IsError && response.Result is { } resultEl
                && resultEl.TryGetProperty("success", out var successEl))
            {
                return successEl.GetBoolean();
            }
        }
        catch
        {
            // Return false on failure
        }

        return false;
    }

    public bool DeleteEnvironmentVariable(string name)
    {
        return DeleteEnvironmentVariableInternalAsync(name).GetAwaiter().GetResult();
    }

    private async Task<bool> DeleteEnvironmentVariableInternalAsync(string name)
    {
        try
        {
            var bridge = await _getBridge(default);
            var response = await bridge.SendRequestAsync("ps.deleteEnvVar",
                new { sessionId = _sessionId(), name });

            if (!response.IsError && response.Result is { } resultEl
                && resultEl.TryGetProperty("success", out var successEl))
            {
                return successEl.GetBoolean();
            }
        }
        catch
        {
            // Return false on failure
        }

        return false;
    }
}

namespace BeagleTerm.SessionServer;

/// <summary>
/// What the user changed in a running <c>/claude</c> chat that its argv does not say: the permission mode, the model and
/// the effort. A CLI the daemon starts again gets them back ahead of the next message; without that a chat the user had
/// put in Plan would come back in the mode it was launched with. In memory, like the CLI's own copy.
/// </summary>
internal sealed class ClaudeChatSettings
{
    private readonly object _lock = new();
    private readonly Dictionary<string, string> _asked = new(StringComparer.Ordinal);
    private string? _model;
    private string? _flags;
    private string? _mode;

    /// <summary>The host asked for a setting (<see cref="ClaudeFactKind.SettingAsked"/>). It counts once the CLI agrees.</summary>
    public void Asked(string requestId, string request)
    {
        lock (_lock) _asked[requestId] = request;
    }

    /// <summary>The CLI answered request <paramref name="requestId"/>.</summary>
    public void Answered(string requestId, bool refused)
    {
        lock (_lock)
        {
            if (!_asked.Remove(requestId, out var request) || refused) return;
            if (request.Contains("\"set_model\"", StringComparison.Ordinal)) _model = request;
            else _flags = request;
        }
    }

    /// <summary>The mode the CLI said it is in: its own word, so a plan the user approved is not planned again.</summary>
    public void InMode(string mode)
    {
        lock (_lock) _mode = mode;
    }

    /// <summary>The requests that bring a new CLI to the same settings, in the order they are sent.</summary>
    public IReadOnlyList<string> Requests()
    {
        lock (_lock)
        {
            var requests = new List<string>();
            // The model first: the modes and effort levels on offer are the model's.
            if (_model is not null) requests.Add(_model);
            if (_flags is not null) requests.Add(_flags);
            if (_mode is not null)
                requests.Add($$"""{"subtype":"set_permission_mode","mode":{{System.Text.Json.JsonSerializer.Serialize(_mode)}}}""");
            return requests;
        }
    }
}

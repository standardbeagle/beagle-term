using System.Text.Json;

namespace BeagleTerm.Terminal;

/// <summary>
/// Event args for iframe request from a socket client.
/// </summary>
public sealed class IframeRequestEventArgs : EventArgs
{
    public string SessionId { get; }
    public string ConnectionId { get; }
    public string Mode { get; }
    public string? Content { get; }
    public string? Url { get; }
    public string? Title { get; }

    public IframeRequestEventArgs(string sessionId, string connectionId, string mode,
        string? content = null, string? url = null, string? title = null)
    {
        SessionId = sessionId;
        ConnectionId = connectionId;
        Mode = mode;
        Content = content;
        Url = url;
        Title = title;
    }
}

/// <summary>
/// Event args for iframe release from a socket client.
/// </summary>
public sealed class IframeReleaseEventArgs : EventArgs
{
    public string SessionId { get; }
    public string ConnectionId { get; }

    public IframeReleaseEventArgs(string sessionId, string connectionId)
    {
        SessionId = sessionId;
        ConnectionId = connectionId;
    }
}

/// <summary>
/// Event args for postMessage from a socket client to the iframe.
/// </summary>
public sealed class IframePostMessageEventArgs : EventArgs
{
    public string SessionId { get; }
    public string ConnectionId { get; }
    public JsonElement Data { get; }

    public IframePostMessageEventArgs(string sessionId, string connectionId, JsonElement data)
    {
        SessionId = sessionId;
        ConnectionId = connectionId;
        Data = data;
    }
}

/// <summary>
/// Event args for a background process start request from a socket client.
/// </summary>
public sealed class BackgroundStartRequestEventArgs : EventArgs
{
    public string SessionId { get; }
    public string RequestId { get; }
    public string Command { get; }
    public string[] Args { get; }
    public string? Cwd { get; }

    public BackgroundStartRequestEventArgs(string sessionId, string requestId,
        string command, string[] args, string? cwd = null)
    {
        SessionId = sessionId;
        RequestId = requestId;
        Command = command;
        Args = args;
        Cwd = cwd;
    }
}

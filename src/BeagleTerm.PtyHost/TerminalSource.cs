using System.Text.Json.Nodes;
using Porta.Pty;

namespace BeagleTerm.PtyHost;

/// <summary>
/// Where a <see cref="PtyHostServer"/> gets its terminals when they are not pseudoconsoles of this computer. The PTY host has
/// none; the session server's holder of terminals on another computer has one (RemoteTerminalSource). Everything else, from the
/// offsets to who may end a terminal, is the same server.
/// </summary>
internal interface ITerminalSource
{
    /// <summary>The most terminals it holds at once, those being opened included.</summary>
    int MaxTerminals { get; }

    /// <summary>It still has something to do without a terminal, such as telling the other computer of an end.</summary>
    bool Busy { get; }

    /// <summary>Opens a terminal. May take long: the server answers its session server meanwhile.</summary>
    Task<IPtyConnection> OpenAsync(PtyOptions options, CancellationToken ct);

    /// <summary>Answers a request the server itself does not know; null when the source does not know it either.</summary>
    Task<JsonObject?> AskAsync(string op, JsonObject message, CancellationToken ct);
}

/// <summary>An exception whose message is composed for the user, and may be shown: the session server is told so, with the reason.</summary>
internal interface IRefusalForUser
{
    string Reason { get; }
}

/// <summary>
/// A terminal that has more to say than its output: whether its computer answers, and what was lost. The last word is kept, so a
/// session server that attaches later hears it too. Such a terminal's program is no process of this computer.
/// </summary>
internal interface ITerminalWithState
{
    /// <summary>The state now, a new object at each call, or null when there is nothing to say.</summary>
    JsonObject? State { get; }

    /// <summary>Called after <see cref="State"/> has changed. One listener: the session that serves the terminal.</summary>
    Action? StateChanged { set; }
}

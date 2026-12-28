using System.Text.Json;
using BeagleTerm.SessionServer.Settings;
using BeagleTerm.Terminal;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.PromptCache;

/// <summary>
/// What answering a paused agent costs (docs/features/prompt-cache-warning.md), told to every window:
/// <list type="bullet">
/// <item><c>process.promptCaches</c> → <c>{daemonInstanceId, now, warnTokens, agents}</c>: the agents to warn about now, chats without a
/// terminal included. <c>now</c> is this host's clock, which every time in the list is by.</item>
/// <item><c>process.promptCache {daemonInstanceId, now, agents}</c>: the same list, pushed to windows when it changes. It replaces the one before.</item>
/// <item><c>process.setPromptCacheWarning {tokens}</c> → <c>{warnTokens}</c>: the user's threshold on this host.</item>
/// </list>
/// </summary>
internal sealed class PromptCacheRpcHandler : RpcHandlerBase, IDisposable
{
    internal const string ListMethod = "process.promptCaches";
    internal const string SetMethod = "process.setPromptCacheWarning";
    internal const string Push = "process.promptCache";
    internal const int LeastTokens = 1000, MostTokens = 10_000_000;

    private readonly PromptCacheBoard _board;
    private readonly Func<IEnumerable<ServerClient>> _windows;
    private readonly HashSet<string> _told = new(StringComparer.Ordinal);
    private string _last = "";
    private Timer? _timer;
    private int _looking;

    /// <summary>Writes the threshold into this host's settings: null, or why not.</summary>
    internal Func<string, string?>? WriteThreshold { get; set; }

    public PromptCacheRpcHandler(PromptCacheBoard board, Func<IEnumerable<ServerClient>> windows)
    {
        (_board, _windows) = (board, windows);
        Register(ListMethod, RpcWork.Plumbing, (client, request, ct) => client.ReplyAsync(request,
            new { daemonInstanceId = SessionServer.InstanceId, now = _board.NowMs, warnTokens = ServerSettings.Current.PromptCacheWarnTokens, agents = Wire(_board.Warnings()) }, ct));
        Register(SetMethod, RpcWork.Plumbing, HandleSetAsync);
    }

    public void Start() => _timer ??= new Timer(CallbackGuard.ForTimer("prompt cache", m => ServerLog.Log(m), Look), null,
        PromptCacheBoard.LookEvery, PromptCacheBoard.LookEvery);

    public void Dispose() => _timer?.Dispose();

    /// <summary>Looks at the agents and tells the windows what changed; one that connected since hears the list as it is.</summary>
    internal void Look()
    {
        if (Interlocked.Exchange(ref _looking, 1) != 0) return;
        try
        {
            _board.Look();
            var agents = Wire(_board.Warnings());
            var content = JsonSerializer.Serialize(agents);
            var changed = content != _last;
            _last = content;
            var frame = JsonRpcProtocol.SerializeNotification(Push, new { daemonInstanceId = SessionServer.InstanceId, now = _board.NowMs, agents });
            var windows = _windows().ToList();
            _told.IntersectWith(windows.Select(w => w.Id));
            foreach (var window in windows)
                if (_told.Add(window.Id) || changed) _ = window.WriteLineAsync(frame, CancellationToken.None);
        }
        finally { Volatile.Write(ref _looking, 0); }
    }

    private static object[] Wire(IEnumerable<PromptCacheBoard.Entry> entries) => [.. entries.Select(e => e.Wire())];

    private async Task HandleSetAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (!client.TryDeclareWindow(request))
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Only a BeagleTerm window changes this setting", new { reason = "not-window" }, ct);
            return;
        }
        if (GetIntParam(request, "tokens") is not { } tokens || tokens is < LeastTokens or > MostTokens)
        {
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, $"The number of tokens is from {LeastTokens} to {MostTokens}", new { reason = "invalid" }, ct);
            return;
        }
        if (WriteThreshold?.Invoke(tokens.ToString(System.Globalization.CultureInfo.InvariantCulture)) is { } problem)
        {
            // Why the settings file does not count, in words made for the user (SettingsFile.Problem).
            await client.ReplyErrorAsync(request, JsonRpcProtocol.InternalError, problem, new { reason = "not-saved" }, ct);
            return;
        }
        await client.ReplyAsync(request, new { warnTokens = ServerSettings.Current.PromptCacheWarnTokens }, ct);
    }
}

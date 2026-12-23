using BeagleTerm.PowerShell;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/powershell-load-race.kdl: two sessions and the load they need, on the real <see cref="LoadOnce"/> with a load of
/// the driver's own that writes the two halves as the SDK does. It parks between them, at the driver's <c>load.halfway</c>.
/// </summary>
sealed class LoadDriver : IScenarioDriver
{
    public const string Fixture = "no-session-yet";
    private const string Loader = "load";
    private const string Halfway = "load.halfway";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly LoadOnce _load;
    private readonly Dictionary<string, Task<bool>> _asked = new(StringComparer.Ordinal);
    private volatile bool _cmdlets, _providers, _fails;

    public LoadDriver()
    {
        _seams.Arm(Loader, Halfway);
        _load = new LoadOnce(() =>
        {
            SeamControl.Actor = Loader;
            _cmdlets = true;
            _seams.Reach(Halfway);
            if (_fails)
            {
                _cmdlets = false;
                throw new InvalidOperationException("the load failed");
            }
            _providers = true;
        }, "load");
    }

    public Task<Reply?> StartAsync() => Task.FromResult<Reply?>(null);

    public void Dispose() => _seams.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "askFirst":
                Ask(r.Instance!);
                return await _seams.UntilParkedAsync(Loader, Halfway) ? Reply.Done() : Reply.Fault("the load did not start");
            case "askMeanwhile":
                // It stays blocked behind the load, however long one looks (SeamControl.Settle).
                await Task.WhenAny(Ask(r.Instance!), Task.Delay(SeamControl.Settle));
                return Reply.Done();
            case "askLater":
                await Task.WhenAny(Ask(r.Instance!), Task.Delay(Bound));
                return Reply.Done();
            case "finish" or "fail":
                _fails = r.Action == "fail";
                if (!_seams.Go(Loader)) return Reply.Fault("the load was not halfway");
                await Task.WhenAny(Task.WhenAll(_asked.Values), Task.Delay(Bound));
                return Reply.Done();
        }
        return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
    }

    /// <summary>A session that asks, on a thread of its own as in the daemon; its result is whether it has a file system.</summary>
    private Task<bool> Ask(string session) => _asked[session] = Task.Factory.StartNew(() =>
    {
        _load.Ensure();
        return _providers;
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Load" => Reply.Ok(_load.Done ? "Loaded" : _cmdlets && !_providers ? "Halfway" : "NotLoaded"),
        "Session" => Reply.Ok(!_asked.TryGetValue(instance, out var asked) ? "NotAsked"
            : asked.IsFaulted ? "Refused"
            : !asked.IsCompleted ? "Waiting"
            : asked.Result ? "Open" : "OpenWithoutFiles"),
        _ => Reply.Fault($"no machine {machine}"),
    });
}

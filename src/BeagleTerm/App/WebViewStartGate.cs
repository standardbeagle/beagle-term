namespace BeagleTerm.App;

/// <summary>
/// Holds what the window sends its page until the page has spoken, and says so when it never does.
///
/// <para>
/// Photino creates WebView2 asynchronously and, when that fails (the runtime will not start, or the user data
/// folder is held by another process that created it with different options), it swallows the error and leaves
/// the web view null. The next <c>Photino_SendWebMessage</c> then dereferences it: an access violation, a native
/// crash with no dialog and nothing in the log. A second copy sharing a web view folder died exactly that way.
/// </para>
/// <para>
/// The page's first message (<c>config:trace:subscribe</c>, sent by messages.ts as soon as its listener is
/// registered) is the proof that the web view exists AND can hear a reply, so nothing is handed to
/// <c>SendWebMessage</c> before it: the outbound pump waits here, keeping its queue. A message posted before the
/// page could listen was lost anyway; held, it now arrives. If the page has not spoken within the watchdog's
/// silence, the web view did not start, and the caller reports that as a crash it can explain
/// (<see cref="WebViewDidNotStartException"/>) instead of waiting for the native one.
/// </para>
/// </summary>
internal sealed class WebViewStartGate : IDisposable
{
    /// <summary>How long a packaged window's page has to speak before the web view is declared not started.</summary>
    internal static readonly TimeSpan DefaultSilence = TimeSpan.FromSeconds(60);

    private readonly ManualResetEventSlim _spoke = new();
    private readonly CancellationTokenSource _stop = new();
    private ITimer? _watchdog;

    public bool PageHasSpoken => _spoke.IsSet;

    /// <summary>Called for every inbound message; opens the gate on the first.</summary>
    public void PageSpoke()
    {
        if (_spoke.IsSet) return;
        _spoke.Set();
        _watchdog?.Dispose();
    }

    /// <summary>Blocks until the page has spoken. False when the gate was disposed first: send nothing.</summary>
    public bool WaitForPage()
    {
        if (_spoke.IsSet) return true;
        try
        {
            _spoke.Wait(_stop.Token);
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    /// <summary>
    /// Calls <paramref name="onSilent"/> once if the page has not spoken within <paramref name="silence"/>.
    /// Never after the page spoke, never after dispose.
    /// </summary>
    public void StartWatchdog(TimeSpan silence, TimeProvider time, Action onSilent)
    {
        if (_spoke.IsSet) return;
        _watchdog = time.CreateTimer(_ =>
        {
            if (_spoke.IsSet || _stop.IsCancellationRequested) return;
            onSilent();
        }, null, silence, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        _watchdog?.Dispose();
        _stop.Cancel();
    }
}

/// <summary>The window's web view never started: its page did not send a single message.</summary>
internal sealed class WebViewDidNotStartException(string dataFolder, TimeSpan waited)
    : Exception($"The window's web view did not start: its page sent nothing in {waited.TotalSeconds:0}s (web view data folder {dataFolder}).")
{
    public string DataFolder { get; } = dataFolder;
}

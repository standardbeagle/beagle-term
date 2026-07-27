namespace BeagleTerm.Utilities;

/// <summary>
/// Tracks event subscriptions so they can all be unsubscribed deterministically. Subscribe
/// thunks run immediately at <see cref="Track(Action,Action)"/> time; unsubscribe thunks run
/// in reverse order at <see cref="Dispose"/> time (so later subscriptions that depend on
/// earlier ones unwind cleanly). Exceptions in any single unsubscribe are caught and reported
/// via the optional error sink so one bad subscription can't block the rest.
///
/// Thread-safe: registrations and disposal are serialized; unsubscribe callbacks run OUTSIDE
/// the lock so a callback that re-enters the tracker (or blocks) cannot deadlock it.
///
/// Lives in BeagleTerm.Core so both the GUI and the session server can own their event
/// subscriptions the same way (see <c>.claude/rules/event-subscriptions.md</c>).
/// </summary>
public sealed class EventSubscriptionTracker : IDisposable
{
    private readonly List<Action> _unsubscribes = new();
    private readonly Action<string>? _onUnsubscribeError;
    private readonly object _gate = new();
    private bool _disposed;

    /// <param name="onUnsubscribeError">
    /// Optional sink for a message when an unsubscribe thunk throws (e.g. a logger). The Core
    /// assembly has no logger of its own; callers in the GUI pass <c>DiagnosticLog.Log</c>.
    /// When null, unsubscribe exceptions are swallowed silently.
    /// </param>
    public EventSubscriptionTracker(Action<string>? onUnsubscribeError = null)
    {
        _onUnsubscribeError = onUnsubscribeError;
    }

    /// <summary>
    /// Runs <paramref name="subscribe"/> immediately and stores <paramref name="unsubscribe"/>
    /// for invocation at <see cref="Dispose"/>. Returns a handle whose <see cref="IDisposable.Dispose"/>
    /// removes and runs just this one subscription early (idempotent).
    /// </summary>
    public IDisposable Track(Action subscribe, Action unsubscribe)
    {
        ArgumentNullException.ThrowIfNull(subscribe);
        ArgumentNullException.ThrowIfNull(unsubscribe);

        // Don't even subscribe if already disposed (matches the original contract).
        ThrowIfDisposed();
        // subscribe() runs before registration so a throwing subscribe leaves no dangling entry.
        subscribe();
        return Register(unsubscribe);
    }

    /// <summary>
    /// Auto-tracking form: binds <paramref name="handler"/> ONCE and uses it for both the
    /// <paramref name="add"/> and <paramref name="remove"/> callbacks, so the unsubscribe can
    /// never reference a different delegate than the subscribe (the classic subscribe/unsubscribe
    /// mismatch leak). Pass the add as <c>h =&gt; pub.Event.add(h)</c> and the remove as the
    /// matching detach; the tracker supplies the same <paramref name="handler"/> to both.
    /// </summary>
    public IDisposable Track<TEventArgs>(
        Action<EventHandler<TEventArgs>> add,
        Action<EventHandler<TEventArgs>> remove,
        EventHandler<TEventArgs> handler)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(remove);
        ArgumentNullException.ThrowIfNull(handler);

        ThrowIfDisposed();
        add(handler);
        return Register(() => remove(handler));
    }

    /// <summary>Non-generic <see cref="EventHandler"/> overload of the auto-tracking form.</summary>
    public IDisposable Track(
        Action<EventHandler> add,
        Action<EventHandler> remove,
        EventHandler handler)
    {
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(remove);
        ArgumentNullException.ThrowIfNull(handler);

        ThrowIfDisposed();
        add(handler);
        return Register(() => remove(handler));
    }

    private void ThrowIfDisposed()
    {
        lock (_gate)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(EventSubscriptionTracker));
        }
    }

    private IDisposable Register(Action unsubscribe)
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                _unsubscribes.Add(unsubscribe);
                return new Subscription(this, unsubscribe);
            }
        }

        // Dispose won the race between the pre-check + subscribe and here: the subscribe
        // already ran, so compensate by running its unsubscribe now (no orphaned handler),
        // then signal disposal to the caller.
        SafeRun(unsubscribe);
        throw new ObjectDisposedException(nameof(EventSubscriptionTracker));
    }

    /// <summary>
    /// Runs all stored unsubscribe thunks in reverse order. Safe to call multiple times and
    /// concurrently with <see cref="Track(Action,Action)"/> (a Track racing Dispose either
    /// registers-then-gets-disposed or throws ObjectDisposedException — never leaks).
    /// </summary>
    public void Dispose()
    {
        Action[] toRun;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            toRun = _unsubscribes.ToArray();
            _unsubscribes.Clear();
        }

        // Run outside the lock: an unsubscribe callback may re-enter or block.
        for (var i = toRun.Length - 1; i >= 0; i--)
            SafeRun(toRun[i]);
    }

    // Early per-subscription removal: pulls the entry under the lock, runs it outside.
    private void RemoveOne(Action unsubscribe)
    {
        bool found;
        lock (_gate)
        {
            if (_disposed)
                return; // Dispose already ran (or is running) every entry.
            found = _unsubscribes.Remove(unsubscribe);
        }
        if (found)
            SafeRun(unsubscribe);
    }

    private void SafeRun(Action unsubscribe)
    {
        try
        {
            unsubscribe();
        }
        catch (Exception ex)
        {
            _onUnsubscribeError?.Invoke($"EventSubscriptionTracker: unsubscribe threw: {ex.Message}");
        }
    }

    private sealed class Subscription : IDisposable
    {
        private EventSubscriptionTracker? _owner;
        private readonly Action _unsubscribe;

        public Subscription(EventSubscriptionTracker owner, Action unsubscribe)
        {
            _owner = owner;
            _unsubscribe = unsubscribe;
        }

        public void Dispose()
        {
            // Interlocked so a double-Dispose of the handle removes/runs at most once.
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.RemoveOne(_unsubscribe);
        }
    }
}

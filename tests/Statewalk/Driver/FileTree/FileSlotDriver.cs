using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using Microsoft.Extensions.Time.Testing;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/filesystem-slot.kdl against a FileTreeRpcHandler with one slot, a line of one and one call that may hang without a slot,
/// on a test clock. An operation goes in where filetree.list and filetree.stat do once their path is read
/// (<see cref="FileTreeRpcHandler.OffloadAndRespond"/>), each from a connection of its own; its system call is a wait the scenario ends.
///
/// Bindings:
///   ask, join, askWhenTheLineIsFull   another operation
///   finish, finishForTheNext          the call in the slot returns
///   comesBack                         the call that hangs without a slot returns
///   mostOfTheDeadline, deadline…      the clock moves to 27 and to 30 seconds after the operation in the slot was asked for
///   waitEnds                          the clock moves by the wait for a slot
///   leaves                            the waiting connection's read loop ends, as the daemon says it (ServerClient.MarkReadLoopEnded)
/// Observed: the free slots, the handler's counts of who waits and which calls hang, and what each connection was answered.
/// </summary>
sealed class FileSlotDriver : IScenarioDriver
{
    public const string Fixture = "one-filesystem-slot";

    private const string TimedOut = "Filesystem operation timed out";
    private static readonly TimeSpan MostOfTheDeadline = FileTreeRpcHandler.ListStatTimeout - TimeSpan.FromSeconds(3);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);
    private readonly SemaphoreSlim _slots = new(1, 1);
    private readonly FileTreeRpcHandler _files;
    private readonly List<Operation> _all = [];
    /// <summary>The operation whose call is in the slot, the one that waits, and the one whose call hangs without a slot.</summary>
    private Operation? _holder, _waiter, _parked;

    public FileSlotDriver(string directory) =>
        _files = new FileTreeRpcHandler(_slots, FileTreeRpcHandler.ListStatTimeout, maxAbandoned: 1, maxWaiting: 1, time: _time);

    private sealed class Operation(DateTimeOffset asked)
    {
        private readonly ManualResetEventSlim _returns = new();
        private volatile bool _started;

        public DateTimeOffset Asked { get; } = asked;
        public Peer Peer { get; } = new();
        public Task Answered { get; set; } = Task.CompletedTask;
        public bool Started => _started;

        public object Call()
        {
            _started = true;
            _returns.Wait();
            return new { };
        }

        public void Return() => _returns.Set();

        /// <summary>The error it was answered with, "" for a result, null for no answer.</summary>
        public string? Error() => Peer.Reply(1) is not { } reply ? null
            : reply.TryGetProperty("error", out var error) ? error.GetProperty("message").GetString() : "";
    }

    private Operation Ask()
    {
        var operation = new Operation(_time.GetUtcNow());
        _all.Add(operation);
        operation.Answered = _files.OffloadAndRespond(operation.Peer.Client, 1, CancellationToken.None, _ => operation.Call());
        return operation;
    }

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "ask":
                var asked = _holder = Ask();
                return await Waits.UntilAsync(() => asked.Started) ? Reply.Done() : Reply.Fault("the operation did not start");
            case "join":
                _waiter = Ask();
                return Reply.Done();
            case "askWhenTheLineIsFull":
                return await RefusedAsync(Ask());
            case "finish" or "finishForTheNext":
                // One given up before has its answer already.
                var answer = _holder!.Error() ?? "";
                _holder.Return();
                return await GivesTheSlotUpAsync(answer);
            case "mostOfTheDeadline":
                MoveTo(_holder!.Asked + MostOfTheDeadline);
                return await WaiterRefusedAsync();
            case "deadline" or "deadlineForTheNext":
                MoveTo(_holder!.Asked + FileTreeRpcHandler.ListStatTimeout);
                _parked = _holder;
                return await GivesTheSlotUpAsync(TimedOut);
            case "deadlineKeepsTheSlot":
                MoveTo(_holder!.Asked + FileTreeRpcHandler.ListStatTimeout);
                return await AnsweredAsync(_holder, TimedOut);
            case "waitEnds":
                _time.Advance(FileTreeRpcHandler.SlotWait);
                return await WaiterRefusedAsync();
            case "leaves":
                var left = _waiter!;
                _waiter = null;
                left.Peer.Client.MarkReadLoopEnded();
                await left.Answered.WaitAsync(Waits.Bound);
                return left.Started || left.Error() is not null ? Reply.Fault("an operation ran, or was answered, for a caller that left") : Reply.Done();
            case "comesBack":
                _parked!.Return();
                _parked = null;
                return await Waits.UntilAsync(() => _files.AbandonedNativeOperations == 0) ? Reply.Done() : Reply.Fault("the call that came back still counts");
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
    }

    private void MoveTo(DateTimeOffset then) => _time.Advance(then - _time.GetUtcNow());

    /// <summary>The holder is answered, and its slot is free or has gone to who waited.</summary>
    private async Task<Reply> GivesTheSlotUpAsync(string answer)
    {
        var answered = await AnsweredAsync(_holder!, answer);
        var next = _waiter;
        // When neither comes, the observation says what there is instead.
        await Waits.UntilAsync(() => next?.Started ?? _slots.CurrentCount == 1);
        _holder = null;
        if (next is { Started: true }) (_holder, _waiter) = (next, null);
        return answered;
    }

    private async Task<Reply> WaiterRefusedAsync()
    {
        if (_waiter is not { } waiter) return Reply.Done();
        _waiter = null;
        return await RefusedAsync(waiter);
    }

    private static async Task<Reply> RefusedAsync(Operation operation)
    {
        var refused = await AnsweredAsync(operation, FileTreeRpcHandler.BusyMessage);
        return operation.Started ? Reply.Fault("a refused operation ran") : refused;
    }

    private static async Task<Reply> AnsweredAsync(Operation operation, string error)
    {
        await operation.Answered.WaitAsync(Waits.Bound);
        return operation.Error() == error ? Reply.Done() : Reply.Fault($"answered '{operation.Error() ?? "nothing"}', not '{error}'");
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Slot" => Reply.Ok(_slots.CurrentCount == 1 ? "Free"
            : _holder is not { Started: true } holder ? "TakenByNobody"
            : holder.Answered.IsCompleted ? "Kept"
            : _time.GetUtcNow() - holder.Asked >= MostOfTheDeadline ? "Late" : "Held"),
        "Line" => Reply.Ok(_files.WaitingOperations switch
        {
            0 => "Empty",
            1 when _waiter is { Started: false, Answered.IsCompleted: false } => "Waiting",
            var n => $"{n} waiting",
        }),
        "Parked" => Reply.Ok(_files.AbandonedNativeOperations switch { 0 => "None", 1 => "One", var n => $"{n} hanging" }),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    public void Dispose()
    {
        foreach (var operation in _all) operation.Return();
        _files.WaitForInFlightAsync().Wait(Waits.Bound);
        _files.Dispose();
    }
}

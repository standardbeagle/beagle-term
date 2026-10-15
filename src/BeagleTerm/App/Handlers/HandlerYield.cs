using System.Runtime.CompilerServices;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// For a message handler that must not run any of itself on the transport read thread.
///
/// <para>
/// <see cref="MessageDispatcher"/> invokes handlers from the read thread, and an async method runs
/// on its caller's thread until its first await that does not complete synchronously. A handler
/// whose first step can be slow — a bridge acquisition, an RPC with a synchronous prefix — would
/// hold every later message (keystrokes included) for that long. These handlers used to escape
/// with <c>Task.Run(() =&gt; syncHandler())</c>, which moved the wait onto a pool thread and then
/// parked that thread for it: during a reconnect, for the whole reconnect. Awaiting this first
/// gives the same "not on the read thread" guarantee and holds no thread while the bridge answers.
/// </para>
/// </summary>
internal static class HandlerYield
{
    /// <summary>
    /// Continues the caller on the thread pool. <c>ForceYielding</c> rather than
    /// <c>Task.Yield()</c>: it ignores any ambient synchronization context, so the continuation is
    /// always a pool work item and never posted back to the thread that dispatched the message.
    /// </summary>
    public static ConfiguredTaskAwaitable OffReadThread()
        => Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
}

namespace BeagleTerm.Utilities;

/// <summary>
/// Wraps <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/> so the
/// <em>await</em> observes the cancellation token even when the underlying stream ignores it.
/// </summary>
/// <remarks>
/// <para>
/// Porta.Pty's master-side reader is a <c>FileStream</c> built with <c>isAsync: false</c>.
/// On Linux that means <see cref="Stream.ReadAsync(Memory{byte}, CancellationToken)"/>
/// degrades to a blocking <c>read()</c> dispatched to a threadpool thread, and the
/// <see cref="CancellationToken"/> is only checked once at entry then dropped
/// (dotnet/runtime#85560). Once the kernel read blocks, <c>CancelAfter</c>/CTS safeguards
/// are no-ops, so every reader pump that awaits the bare call hangs session
/// close/detach/teardown.
/// </para>
/// <para>
/// This helper races the read against the token. When the token wins it throws
/// <see cref="OperationCanceledException"/> immediately, bounding the await. It does
/// <strong>not</strong> unblock the kernel read: the abandoned read task keeps a threadpool
/// thread and the destination buffer alive until the master fd is closed. The fd is only
/// released when the Porta.Pty connection is disposed (its Dispose kills the controller, the
/// child shell dies, the slave closes, and the blocked master <c>read()</c> returns EOF). So
/// the caller MUST dispose/kill the owning connection on the same cancellation path — this
/// wrapper only bounds the await; the connection teardown reclaims the thread.
/// </para>
/// <para>
/// With Porta.Pty's <c>UseAsyncIo</c> (<see cref="PtyAsyncIo"/>, what both local spawns ask for where the kernel
/// allows) the stream honours the token and dispose completes a parked read, so none of the above applies; the
/// race remains for the blocking fallback and for the remote transports.
/// </para>
/// <para>
/// The token is forwarded to the inner read so streams that DO honor it (remote SSH/WSL
/// transports) cancel their underlying read promptly and free the task. On the offending
/// local <c>FileStream(isAsync:false)</c> the inner read ignores it and stays blocked — that
/// is exactly the case the <see cref="Task.WhenAny(Task[])"/> race covers, so the await is
/// still bounded. Either way cancellation surfaces as <see cref="OperationCanceledException"/>.
/// </para>
/// </remarks>
public static class CancellablePtyRead
{
    /// <summary>
    /// Reads into <paramref name="buffer"/> while honoring <paramref name="ct"/> on the await.
    /// </summary>
    /// <returns>The number of bytes read (0 on EOF).</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read completed.</exception>
    public static async Task<int> ReadAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // Forward the token: streams that honor it (remote SSH/WSL) cancel their underlying
        // read promptly; the offending local FileStream(isAsync:false) ignores it and stays
        // blocked, which is exactly what the WhenAny race below bounds.
        var readTask = stream.ReadAsync(buffer, ct).AsTask();

        if (readTask.IsCompleted)
            return readTask.GetAwaiter().GetResult();

        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelTcs);

        var winner = await Task.WhenAny(readTask, cancelTcs.Task).ConfigureAwait(false);
        if (winner == readTask)
            return await readTask.ConfigureAwait(false);

        // Token won the race. The abandoned readTask stays blocked until the owning
        // connection is disposed/killed (see remarks) — that is the caller's responsibility.
        throw new OperationCanceledException(ct);
    }

    /// <summary>
    /// Offset/count overload of <see cref="ReadAsync(Stream, Memory{byte}, CancellationToken)"/>.
    /// </summary>
    public static Task<int> ReadAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
        => ReadAsync(stream, buffer.AsMemory(offset, count), ct);
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities;

/// <summary>
/// Handles <c>procinfo.sample</c>: reads CPU time, memory and thread/handle counts for a set of
/// process ids ON THIS HOST. A process row in a listing names a pid on the host that produced it,
/// so the reading has to be taken there — the GUI used to resolve the pid on its own machine, and
/// a WSL/SSH listing showed the metrics of whatever local process happened to share the number.
///
/// <para>
/// Stateless: one request, one reading. Who is watching what, and how often, is the caller's
/// business, so a client that goes away leaves nothing behind here.
/// </para>
/// </summary>
internal sealed class ProcessInfoRpcHandler : CapabilityHandler
{
    /// <summary>The most process ids one request may name.</summary>
    internal const int MaxPids = 512;

    public override string CapabilityId => CapabilityIds.ProcessInfo;

    public ProcessInfoRpcHandler()
    {
        Register(ProcessInfoCapabilityMethods.Sample, RpcWork.Plumbing, HandleSample);
        Register(ProcessInfoCapabilityMethods.ClaudeSessionCwd, RpcWork.Plumbing, HandleClaudeSessionCwd);
        Register(ProcessInfoCapabilityMethods.Host, RpcWork.Plumbing, HandleHost);
    }

    /// <summary>How this host is measured; a test seam.</summary>
    internal HostResourceMeter Meter { get; init; } = new();

    /// <summary>
    /// <c>procinfo.host {containers?}</c> → <see cref="HostResourcesResponse"/>: what this host is using, its busiest
    /// processes and its containers with their limits (<see cref="HostResourceMeter"/>).
    /// </summary>
    private async Task HandleHost(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var containers = request.GetParam("containers") is not { ValueKind: JsonValueKind.False };
        try
        {
            var reading = await Meter.MeasureAsync(containers, cancellationToken);
            await client.WriteResponseAsync(request.Id, reading, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProcessInfoCapabilityMethods.Host, ex, cancellationToken);
        }
    }

    /// <summary>Where the projects directory is read from; a test seam (never an env var in a test).</summary>
    internal Func<string> ClaudeProjectsRoot { get; init; } = ClaudeSessionDirectory.DefaultProjectsRoot;

    /// <summary>
    /// <c>procinfo.claudeSessionCwd {sessionId}</c> → <c>{cwd, reason}</c>: the directory a claude
    /// conversation was started in, from its own file on this host (<see cref="ClaudeSessionDirectory"/>).
    /// </summary>
    private async Task HandleClaudeSessionCwd(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;
        var sessionId = request.GetParam("sessionId") is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
        try
        {
            var root = ClaudeProjectsRoot();
            var answer = await Task.Run(() => ClaudeSessionDirectory.Locate(root, sessionId), cancellationToken);
            await client.WriteResponseAsync(request.Id, answer, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProcessInfoCapabilityMethods.ClaudeSessionCwd, ex,
                cancellationToken);
        }
    }

    private async Task HandleSample(ServerClient client, JsonRpcRequest request, CancellationToken cancellationToken)
    {
        if (request.IsNotification) return;

        if (request.GetParam("pids") is not { ValueKind: JsonValueKind.Array } pidsElement)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                "Missing 'pids' parameter", cancellationToken);
            return;
        }
        if (pidsElement.GetArrayLength() > MaxPids)
        {
            await client.WriteErrorAsync(request.Id, JsonRpcProtocol.InvalidParams,
                $"At most {MaxPids} processes can be sampled at once", cancellationToken);
            return;
        }

        var pids = new List<int>();
        foreach (var element in pidsElement.EnumerateArray())
        {
            if (element.ValueKind == JsonValueKind.Number && element.TryGetInt32(out var pid) && pid >= 0)
                pids.Add(pid);
        }

        try
        {
            await client.WriteResponseAsync(request.Id, Sample(pids), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, ProcessInfoCapabilityMethods.Sample, ex,
                cancellationToken);
        }
    }

    /// <summary>Reads each of <paramref name="pids"/> once. Never throws for a process's own state.</summary>
    internal static ProcessSampleResponse Sample(IReadOnlyCollection<int> pids)
    {
        var processes = new List<ProcessSample>(pids.Count);
        var exited = new List<int>();
        foreach (var pid in pids.Distinct())
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                processes.Add(new ProcessSample(
                    pid,
                    process.ProcessName,
                    Read<double?>(() => process.TotalProcessorTime.TotalMilliseconds, null),
                    Read(() => process.WorkingSet64, 0L),
                    Read(() => process.Threads.Count, 0),
                    Read(() => process.HandleCount, 0)));
            }
            catch (ArgumentException)
            {
                // No process with this id.
                exited.Add(pid);
            }
            catch (InvalidOperationException)
            {
                // It exited between being found and being named.
                exited.Add(pid);
            }
            catch (Exception ex) when (ex is Win32Exception or NotSupportedException or UnauthorizedAccessException)
            {
                // Running, but not ours to read: reported in neither list.
            }
        }
        return new ProcessSampleResponse(Environment.TickCount64, processes, exited);
    }

    /// <summary>One metric, or <paramref name="fallback"/> when the host withholds it.</summary>
    private static T Read<T>(Func<T> read, T fallback)
    {
        try { return read(); }
        catch (Exception ex) when (ex is Win32Exception or NotSupportedException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            return fallback;
        }
    }
}

using BeagleTerm.Capabilities;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Capabilities.MachineOutlook;

/// <summary>What a source knows of the machines work runs on.</summary>
/// <param name="Text">What a reader must know about the whole answer, or null.</param>
internal sealed record MachineOutlookReading(IReadOnlyList<OutlookMachine> Machines, string? Text = null);

/// <summary>Something that schedules work on machines and can say what is on them. Answers from memory, never by asking a machine.</summary>
internal interface IMachineOutlookSource
{
    /// <summary>What it knows now; null when it schedules nothing here.</summary>
    MachineOutlookReading? Read();
}

/// <summary>
/// <c>machines.outlook</c>: what the registered <see cref="Source"/> knows, else this computer as it measures itself.
/// </summary>
internal sealed class MachineOutlookRpcHandler : CapabilityHandler
{
    public override string CapabilityId => CapabilityIds.MachineOutlook;

    private readonly TimeProvider _time;

    /// <summary>What schedules work on machines here; none by default.</summary>
    internal IMachineOutlookSource? Source { get; set; }

    /// <summary>This computer's own use; wired by the daemon.</summary>
    internal Func<CancellationToken, Task<HostResourcesResponse>> Measure { get; set; } = ct => new HostResourceMeter().MeasureAsync(withContainers: false, ct);

    public MachineOutlookRpcHandler(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        Register(MachineOutlookCapabilityMethods.Outlook, RpcWork.Plumbing, HandleOutlook);
    }

    private async Task HandleOutlook(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            var reading = Source?.Read();
            var schedules = reading is not null;
            reading ??= new MachineOutlookReading([ThisComputer(await Measure(ct))]);
            await client.WriteResponseAsync(request.Id, new MachineOutlookResponse(_time.GetUtcNow().ToUnixTimeMilliseconds(),
                SessionServer.InstanceId, schedules, reading.Machines, reading.Text), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, MachineOutlookCapabilityMethods.Outlook, ex, ct);
        }
    }

    private static OutlookMachine ThisComputer(HostResourcesResponse r) => new(r.Hostname, OutlookMachineStates.Ok, null, r.MeasuredAtMs,
        r.LogicalCores, r.MemTotalMb,
        r.CpuCores is { } used ? Math.Round(Math.Max(0, r.LogicalCores - used), 1) : null,
        r.MemTotalMb is { } total && r.MemUsedMb is { } inUse ? Math.Max(0, total - inUse) : null,
        [], 0, []);
}

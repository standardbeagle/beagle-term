namespace BeagleTerm.SessionServer.Settings;

/// <summary>The fleet's settings in the server's file. They leave with it (docs/design/plugin-architecture.md).</summary>
internal sealed partial record ServerSettings
{
    /// <summary>Whether agents wait for a slot on their machine.</summary>
    public bool FleetGate { get; init; } = true;
    /// <summary>Whether commands a launcher starts run under <c>tman run</c>.</summary>
    public bool FleetWrap { get; init; } = true;
    /// <summary>Whether runs well over their booking, and leases that look stuck, are followed up. Off, what was begun is still ended.</summary>
    public bool FleetOveruse { get; init; } = true;

    private static partial Setting[] OfParts() =>
    [
        new("fleet-gate", "BEAGLE_FLEET_GATE", (s, v) => s with { FleetGate = OnOff(v) }),
        new("fleet-wrap", "BEAGLE_FLEET_WRAP", (s, v) => s with { FleetWrap = OnOff(v) }),
        new("fleet-overuse", "BEAGLE_FLEET_OVERUSE", (s, v) => s with { FleetOveruse = OnOff(v) }),
    ];
}

using System.Text.Json;

namespace BeagleTerm.App;

/// <summary>
/// Field reads on an inbound frontend payload. A missing field, a field of the wrong kind, or a
/// payload that is not an object at all (<c>null</c>, an array) all read as absent and never throw.
/// Several handlers kept their own copy, and the ones without the object check threw on a
/// non-object payload.
/// </summary>
internal static class JsonPayload
{
    public static string? String(JsonElement payload, string name)
        => payload.ValueKind == JsonValueKind.Object
           && payload.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>A 32-bit integer, or null. A fractional or out-of-range number is absent, not an exception.</summary>
    public static int? Int(JsonElement payload, string name)
        => payload.ValueKind == JsonValueKind.Object
           && payload.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.Number
           && value.TryGetInt32(out var number)
            ? number
            : null;

    /// <summary>True, or null for anything else: a flag nobody set is not sent on.</summary>
    public static bool? True(JsonElement payload, string name)
        => payload.ValueKind == JsonValueKind.Object
           && payload.TryGetProperty(name, out var value)
           && value.ValueKind == JsonValueKind.True ? true : null;
}

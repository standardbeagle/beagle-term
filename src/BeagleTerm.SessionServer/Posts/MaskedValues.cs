using System.Text.Json;
using System.Text.Json.Nodes;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// Keeps what a form calls secret out of <c>posts.db</c>. BeagleTerm's surfaces have no masked input (a credential
/// belongs in Settings › Secrets, a console prompt or <c>secret run</c>, none of which pass here), but an emitter may
/// still declare a field as one: <c>type: "password"</c> / <c>"secret"</c>, or <c>secret</c> / <c>masked</c> /
/// <c>sensitive: true</c>. Such a value goes to the waiting terminal from memory only. The post and the unheard
/// answer keep a null in its place, and an answer read back from disk names the field in <c>withheld</c>. A value a
/// frame's own page sends carries no field types, so nothing in it can be told apart.
/// </summary>
internal static class MaskedValues
{
    /// <summary><paramref name="values"/> as they may be stored, and the names of the fields left out (null when none).</summary>
    internal static (JsonElement? Stored, IReadOnlyList<string>? Withheld) Withhold(JsonElement? data, JsonElement? values)
    {
        if (values is not { ValueKind: JsonValueKind.Object } given || data is not { ValueKind: JsonValueKind.Object } d
            || !d.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array) return (values, null);
        List<string>? names = null;
        foreach (var f in fields.EnumerateArray())
            if (f.ValueKind == JsonValueKind.Object && IsMasked(f) && f.TryGetProperty("name", out var n)
                && n.ValueKind == JsonValueKind.String && given.TryGetProperty(n.GetString()!, out var value) && !IsEmpty(value))
                (names ??= []).Add(n.GetString()!);
        if (names is null) return (values, null);
        var kept = JsonObject.Create(given)!;
        foreach (var name in names) kept[name] = null;
        return (JsonSerializer.SerializeToElement(kept), names);
    }

    /// <summary>Nothing was typed (a form sends every field, also with Cancel): there is no value to keep from anyone.</summary>
    private static bool IsEmpty(JsonElement value) =>
        value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.String && value.GetString() is "";

    private static bool IsMasked(JsonElement field) =>
        field.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString()?.ToLowerInvariant() is "password" or "secret"
        || Says(field, "secret") || Says(field, "masked") || Says(field, "sensitive");

    private static bool Says(JsonElement field, string name) => field.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

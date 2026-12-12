using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BeagleTerm.Telemetry;

/// <summary>
/// The allowlist every usage-statistics batch and feedback message is held to before it leaves the
/// machine: <c>docs/privacy/telemetry-schema.v1.json</c>, embedded here and read by the collector too
/// (<c>services/telemetry-collector/src/schema.ts</c> interprets the same file the same way).
///
/// <para>
/// The interpreter is deliberately small: <c>const</c>, <c>string</c> (pattern + length),
/// <c>enum</c>, <c>object</c> (known fields only), <c>map</c> (enumerated keys), <c>list</c> (bounded)
/// and <c>ref</c>. Anything the file does not name is a violation, so a field added in code without
/// adding it here — and to the privacy page — cannot be sent.
/// </para>
/// </summary>
public sealed class TelemetrySchema
{
    private const string ResourceName = "BeagleTerm.Telemetry.telemetry-schema.v1.json";

    private static readonly Lazy<TelemetrySchema> _embedded = new(LoadEmbedded);

    /// <summary>The schema this build validates against.</summary>
    public static TelemetrySchema Current => _embedded.Value;

    private readonly JsonElement _root;
    private readonly JsonElement _definitions;
    private readonly Dictionary<string, Regex> _patterns = new(StringComparer.Ordinal);

    public int Version { get; }
    public int MaxBatchBytes { get; }
    public int MaxFeedbackBytes { get; }

    /// <summary>
    /// A digest of what may be collected (the definitions and the batch shape, comments removed). A
    /// "No thanks" records it, and the question is asked again after a major version only when this
    /// differs — the collected set changed — never because the wording of a comment did.
    /// </summary>
    public string Fingerprint { get; }

    public TelemetrySchema(string json)
    {
        using var doc = JsonDocument.Parse(json);
        _root = doc.RootElement.Clone();
        _definitions = _root.GetProperty("definitions");
        Version = _root.GetProperty("version").GetInt32();
        var limits = _root.GetProperty("limits");
        MaxBatchBytes = limits.GetProperty("maxBatchBytes").GetInt32();
        MaxFeedbackBytes = limits.GetProperty("maxFeedbackBytes").GetInt32();

        var shape = new JsonObject
        {
            ["definitions"] = StripComments(JsonNode.Parse(_definitions.GetRawText())),
            ["batch"] = StripComments(JsonNode.Parse(_root.GetProperty("batch").GetRawText())),
        };
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(shape.ToJsonString())))[..16].ToLowerInvariant();
    }

    private static TelemetrySchema LoadEmbedded()
    {
        using var stream = typeof(TelemetrySchema).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("telemetry schema resource missing");
        using var reader = new StreamReader(stream);
        return new TelemetrySchema(reader.ReadToEnd());
    }

    private static JsonNode? StripComments(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).Where(k => k == "$comment").ToList()) o.Remove(key);
                foreach (var p in o.ToList()) StripComments(p.Value);
                break;
            case JsonArray a:
                foreach (var item in a) StripComments(item);
                break;
        }
        return node;
    }

    /// <summary>The values an enum definition allows (e.g. <c>feature</c>, <c>count</c>).</summary>
    public IReadOnlyList<string> EnumValues(string definition) =>
        _definitions.GetProperty(definition).GetProperty("values").EnumerateArray()
            .Select(v => v.GetString() ?? "").ToArray();

    /// <summary>Validates a usage-statistics batch. Empty when it is allowed.</summary>
    public IReadOnlyList<string> ValidateBatch(JsonElement batch) => Validate(batch, _root.GetProperty("batch"), MaxBatchBytes);

    /// <summary>Validates a feedback message. Empty when it is allowed.</summary>
    public IReadOnlyList<string> ValidateFeedback(JsonElement feedback) => Validate(feedback, _root.GetProperty("feedback"), MaxFeedbackBytes);

    /// <summary>Whether <paramref name="value"/> is allowed by the named definition (e.g. <c>errorSignature</c>).</summary>
    public bool IsValid(string definition, JsonElement value)
    {
        if (!_definitions.TryGetProperty(definition, out var node)) return false;
        var errors = new List<string>();
        Check(value, node, "$", errors);
        return errors.Count == 0;
    }

    private IReadOnlyList<string> Validate(JsonElement value, JsonElement node, int maxBytes)
    {
        var errors = new List<string>();
        var bytes = Encoding.UTF8.GetByteCount(value.GetRawText());
        if (bytes > maxBytes) errors.Add($"$: {bytes} bytes is over the {maxBytes}-byte limit");
        Check(value, node, "$", errors);
        return errors;
    }

    private JsonElement Resolve(JsonElement node)
    {
        // A ref chain is at most a few links in a file we ship; the bound only stops a typo looping.
        for (var hops = 0; hops < 8 && node.TryGetProperty("ref", out var r); hops++)
            node = _definitions.GetProperty(r.GetString()!);
        return node;
    }

    private Regex PatternOf(string pattern)
    {
        lock (_patterns)
        {
            if (!_patterns.TryGetValue(pattern, out var rx))
                _patterns[pattern] = rx = new Regex(pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            return rx;
        }
    }

    private void Check(JsonElement value, JsonElement node, string at, List<string> errors)
    {
        if (errors.Count > 20) return;
        node = Resolve(node);
        var type = node.GetProperty("type").GetString();
        switch (type)
        {
            case "const":
                if (value.GetRawText() != node.GetProperty("value").GetRawText())
                    errors.Add($"{at}: must be {node.GetProperty("value").GetRawText()}");
                break;
            case "string":
                CheckString(value, node, at, errors);
                break;
            case "enum":
                if (value.ValueKind != JsonValueKind.String
                    || !node.GetProperty("values").EnumerateArray().Any(v => v.GetString() == value.GetString()))
                    errors.Add($"{at}: not an allowed value");
                break;
            case "object":
                CheckObject(value, node, at, errors);
                break;
            case "map":
                if (value.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: must be an object"); break; }
                var keys = node.GetProperty("keys");
                foreach (var p in value.EnumerateObject())
                {
                    using var keyDoc = JsonDocument.Parse(JsonSerializer.Serialize(p.Name));
                    var before = errors.Count;
                    Check(keyDoc.RootElement, keys, at + ".<key>", errors);
                    if (errors.Count > before) continue;
                    Check(p.Value, node.GetProperty("values"), $"{at}.{p.Name}", errors);
                }
                break;
            case "list":
                if (value.ValueKind != JsonValueKind.Array) { errors.Add($"{at}: must be a list"); break; }
                var max = node.GetProperty("maxItems").GetInt32();
                if (value.GetArrayLength() > max) errors.Add($"{at}: more than {max} items");
                var i = 0;
                foreach (var item in value.EnumerateArray()) Check(item, node.GetProperty("items"), $"{at}[{i++}]", errors);
                break;
            default:
                errors.Add($"{at}: schema type '{type}' is unknown");
                break;
        }
    }

    private void CheckString(JsonElement value, JsonElement node, string at, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.String) { errors.Add($"{at}: must be a string"); return; }
        var s = value.GetString() ?? "";
        if (node.TryGetProperty("maxLength", out var ml) && s.Length > ml.GetInt32())
        {
            errors.Add($"{at}: longer than {ml.GetInt32()}");
            return;
        }
        if (node.TryGetProperty("pattern", out var pat))
        {
            bool ok;
            // The whole string must match. .NET's `$` also matches before a final newline, which the
            // collector's (JavaScript) `$` does not: "BeagleTerm.X\n" would pass here and fail there.
            try { var m = PatternOf(pat.GetString()!).Match(s); ok = m.Success && m.Index == 0 && m.Length == s.Length; }
            catch (RegexMatchTimeoutException) { ok = false; }
            if (!ok) errors.Add($"{at}: does not match its pattern");
        }
    }

    private void CheckObject(JsonElement value, JsonElement node, string at, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Object) { errors.Add($"{at}: must be an object"); return; }
        var fields = node.GetProperty("fields");
        foreach (var p in value.EnumerateObject())
        {
            if (!fields.TryGetProperty(p.Name, out var field)) { errors.Add($"{at}: field '{Shorten(p.Name)}' is not allowed"); continue; }
            Check(p.Value, field, $"{at}.{p.Name}", errors);
        }
        if (node.TryGetProperty("required", out var required))
            foreach (var r in required.EnumerateArray())
                if (!value.TryGetProperty(r.GetString()!, out _)) errors.Add($"{at}: '{r.GetString()}' is required");
    }

    // A rejected field name is the caller's own input; the message quotes only a little of it.
    private static string Shorten(string s) => s.Length <= 24 ? s : s[..24] + "…";
}

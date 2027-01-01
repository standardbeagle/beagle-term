using System.Text.RegularExpressions;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>Resolves a secret name to its value on this host, or null when the host does not hold it.</summary>
internal delegate string? SecretLookup(string name);

/// <summary>
/// The request with every reference resolved, the secret values and typed credentials that went into it (for
/// redaction), and what could not be resolved: <c>Blanked</c> names variables whose typed credential was not kept.
/// </summary>
internal sealed record ResolvedRequest(HttpRequestSpec Request, IReadOnlyList<string> SecretValues, IReadOnlyList<string> Missing, IReadOnlyList<string> Blanked);

/// <summary>
/// <c>{{name}}</c> and <c>{{secret:NAME}}</c> in a request, resolved on the host at send time.
///
/// <para>
/// A variable comes from the chosen environment; its value may itself be a <c>{{secret:NAME}}</c>
/// (resolved too — one level, so a value cannot recurse). A secret comes from the host's leased
/// secrets (<c>SecretLeaseCache</c>), never from a file: the environment stores the NAME. The
/// resolved request exists only for the send; what is echoed, stored and shown is the template.
/// </para>
/// <para>
/// Without an environment (a curl typed at the prompt) a plain <c>{{name}}</c> is literal text and
/// left alone — curl would send it as typed — while a secret reference is still resolved.
/// </para>
/// </summary>
internal static partial class HttpVariables
{
    [GeneratedRegex(@"\{\{\s*(secret:)?([A-Za-z_][A-Za-z0-9_.\-]{0,127})\s*\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Reference();

    public static ResolvedRequest Resolve(HttpRequestSpec request, HttpEnvironment? environment, SecretLookup secrets)
    {
        var variables = new Dictionary<string, HttpKeyValue>(StringComparer.Ordinal);
        if (environment is not null)
            foreach (var v in environment.Variables.Where(v => v.Enabled && v.Name.Length > 0))
                variables[v.Name] = v;

        var secretValues = new List<string>();
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        var blanked = new SortedSet<string>(StringComparer.Ordinal);

        string Sub(string? text, int depth)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{{", StringComparison.Ordinal)) return text ?? "";
            return Reference().Replace(text, m =>
            {
                var name = m.Groups[2].Value;
                if (m.Groups[1].Success)
                {
                    var value = secrets(name);
                    if (value is null) { missing.Add("secret:" + name); return m.Value; }
                    secretValues.Add(value);
                    return value;
                }
                if (environment is null) return m.Value;
                if (!variables.TryGetValue(name, out var v)) { missing.Add(name); return m.Value; }
                var template = v.Value ?? "";
                if (v.Redacted && template.Length == 0) { blanked.Add(name); return m.Value; }
                var text = depth == 0 ? Sub(template, 1) : template;
                if (HttpCredentials.TypedCredentials(name, template).Count > 0) secretValues.AddRange(HttpCredentials.TypedCredentials(name, text));
                return text;
            });
        }

        string S(string? text) => Sub(text, 0);
        List<HttpKeyValue> Rows(List<HttpKeyValue> rows) =>
            rows.Where(r => r.Enabled).Select(r => r with { Name = S(r.Name), Value = S(r.Value) }).ToList();

        var body = request.Body ?? new HttpBodySpec();
        var auth = request.Auth ?? new HttpAuthSpec();
        var resolved = request with
        {
            Method = S(request.Method),
            Url = S(request.Url),
            Query = Rows(request.Query),
            Headers = Rows(request.Headers),
            Body = body with { Text = body.Text is null ? null : S(body.Text), ContentType = body.ContentType is null ? null : S(body.ContentType), Fields = Rows(body.Fields) },
            Auth = auth with
            {
                Token = auth.Token is null ? null : S(auth.Token),
                Username = auth.Username is null ? null : S(auth.Username),
                Password = auth.Password is null ? null : S(auth.Password),
                KeyName = auth.KeyName is null ? null : S(auth.KeyName),
                KeyValue = auth.KeyValue is null ? null : S(auth.KeyValue),
            },
        };
        return new ResolvedRequest(resolved, secretValues, missing.ToList(), blanked.ToList());
    }
}

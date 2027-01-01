using System.Globalization;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>
/// A request as a curl command line — "Copy as curl". For a request in the parser's canonical form
/// (enabled rows only; no Content-Type header beside a raw body; basic, bearer or no auth)
/// <c>HttpCommandLine.Parse(Format(r, includeCredentials: true)).Request</c> equals <c>r</c>; the
/// round trip is property-tested. Disabled rows are left out (curl has no off switch), and API-key
/// auth becomes the header or query parameter it is sent as.
///
/// <para>
/// Credentials are redacted unless the caller asks for them (<see cref="HttpCredentials.ForDisplay"/>). A
/// <c>{{secret:NAME}}</c> reference is never redacted — it is a name, not a value, and it is what makes
/// the copied command useful.
/// </para>
/// </summary>
internal static class CurlFormatter
{
    public static string Format(HttpRequestSpec request, bool includeCredentials)
    {
        if (!includeCredentials) request = HttpCredentials.ForDisplay(request);
        var parts = new List<string> { "curl" };
        var body = request.Body ?? new HttpBodySpec();
        var auth = request.Auth ?? new HttpAuthSpec();

        var implied = body.Mode != HttpBodyModes.None ? "POST" : "GET";
        var method = string.IsNullOrEmpty(request.Method) ? "GET" : request.Method;
        if (method == "HEAD" && body.Mode == HttpBodyModes.None) parts.Add("-I");
        else if (method != implied) { parts.Add("-X"); parts.Add(ShellWords.Quote(method)); }

        if (request.Insecure) parts.Add("-k");
        if (request.FollowRedirects) parts.Add("-L");
        if (request.Compressed) parts.Add("--compressed");
        if (request.FailOnError) parts.Add("-f");
        if (request.TimeoutSeconds is { } t) { parts.Add("-m"); parts.Add(t.ToString("0.###", CultureInfo.InvariantCulture)); }

        var query = request.Query.Where(q => q.Enabled).ToList();
        if (auth.Type == HttpAuthTypes.ApiKey && auth.KeyIn == "query" && !string.IsNullOrEmpty(auth.KeyName))
            query.Add(new HttpKeyValue { Name = auth.KeyName, Value = auth.KeyValue ?? "" });
        var url = request.Url + (query.Count == 0 ? "" : "?" + string.Join('&', query.Select(Pair)));
        if (url.IndexOfAny(['[', ']', '{', '}']) >= 0) parts.Add("-g");
        parts.Add(ShellWords.Quote(url));

        foreach (var h in request.Headers.Where(h => h.Enabled))
        {
            parts.Add("-H");
            parts.Add(ShellWords.Quote(h.Value.Length == 0 ? h.Name + ";" : h.Name + ": " + h.Value));
        }
        if (body.Mode == HttpBodyModes.Raw && !string.IsNullOrEmpty(body.ContentType)
            && !request.Headers.Any(h => h.Enabled && h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add("-H");
            parts.Add(ShellWords.Quote("Content-Type: " + body.ContentType));
        }

        switch (auth.Type)
        {
            case HttpAuthTypes.Basic:
                parts.Add("-u");
                parts.Add(ShellWords.Quote((auth.Username ?? "") + ":" + auth.Password));
                break;
            case HttpAuthTypes.Bearer:
                parts.Add("--oauth2-bearer");
                parts.Add(ShellWords.Quote(auth.Token ?? ""));
                break;
            case HttpAuthTypes.ApiKey when auth.KeyIn != "query" && !string.IsNullOrEmpty(auth.KeyName):
                parts.Add("-H");
                parts.Add(ShellWords.Quote(auth.KeyName + ": " + auth.KeyValue));
                break;
        }

        switch (body.Mode)
        {
            case HttpBodyModes.Raw:
                parts.Add("--data-raw");
                parts.Add(ShellWords.Quote(body.Text ?? ""));
                break;
            case HttpBodyModes.Json:
                parts.Add("--json");
                parts.Add(ShellWords.Quote(body.Text ?? ""));
                break;
            case HttpBodyModes.Form:
            {
                var fields = body.Fields.Where(f => f.Enabled).ToList();
                if (fields.Count > 0 && fields.All(f => f.Name.Length > 0 && f.Name.IndexOfAny(['=', '@']) < 0))
                {
                    foreach (var f in fields)
                    {
                        parts.Add("--data-urlencode");
                        parts.Add(ShellWords.Quote(f.Name + "=" + f.Value));
                    }
                }
                else
                {
                    // A name curl would misread: send exactly the encoded text instead.
                    parts.Add("--data-raw");
                    parts.Add(ShellWords.Quote(HttpRequestRunner.EncodeForm(fields)));
                }
                break;
            }
            case HttpBodyModes.Multipart:
                foreach (var f in body.Fields.Where(f => f.Enabled))
                {
                    parts.Add("--form-string");
                    parts.Add(ShellWords.Quote(f.Name + "=" + f.Value));
                }
                break;
        }

        return string.Join(' ', parts);
    }

    private static string Pair(HttpKeyValue row) => row.Value.Length == 0 ? row.Name : row.Name + "=" + row.Value;
}

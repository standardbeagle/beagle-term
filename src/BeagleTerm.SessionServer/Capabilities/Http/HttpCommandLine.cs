using System.Globalization;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.Http;

/// <summary>A curl/wget command line as a request, or why it is not one the client can take.</summary>
internal sealed record HttpCommandDecision(HttpRequestSpec? Request, string? NativeReason)
{
    public bool IsWidget => Request is not null;
    public static HttpCommandDecision Native(string reason) => new(null, reason);
}

/// <summary>
/// THE one place that turns curl or wget arguments into an HTTP client request — an IMPORT, never an
/// interception. A <c>curl</c> or <c>wget</c> the user types runs the real program, always; this is
/// only asked by <c>beaglectl http</c> / the MCP <c>http_request</c> tool (<c>http.request</c>) and by
/// the panel's own <c>http.parse</c>. Nothing else may parse them — not the frontend, not beaglectl,
/// not the GUI backend.
///
/// <para>
/// Two entry points, one parser: <see cref="Parse"/> takes a pasted line (split by
/// <see cref="ShellWords"/>, which refuses shell syntax it cannot reproduce: pipes, <c>$VAR</c>,
/// substitutions), <see cref="ParseArgs"/> takes argv a shell has already split, as beaglectl
/// forwards it verbatim. Flags that only say where curl puts its output (<c>-o</c>, <c>-O</c>,
/// <c>-w</c>, <c>-D</c>, progress) are ignored: the panel shows the response. A flag that changes what
/// is sent and that the client cannot reproduce (<c>@file</c> data, an unknown option, two URLs) is
/// refused with its reason, never dropped. The panel never globs, so <c>[]</c> and <c>{{var}}</c> in
/// a URL are literal (variables are substituted at send time).
/// </para>
/// </summary>
internal static class HttpCommandLine
{
    private const string FormContentType = "application/x-www-form-urlencoded";

    /// <summary>A pasted command line: <c>curl …</c> or <c>wget …</c>.</summary>
    public static HttpCommandDecision Parse(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.Length == 0) return HttpCommandDecision.Native("empty");
        if (!trimmed.StartsWith("curl", StringComparison.Ordinal) && !trimmed.StartsWith("wget", StringComparison.Ordinal))
            return HttpCommandDecision.Native("not curl or wget");
        if (!ShellWords.TrySplit(trimmed, out var words, out var refusal))
            return HttpCommandDecision.Native(refusal!);
        return ParseWords(words);
    }

    /// <summary>
    /// Arguments as a shell split them. <c>curl …</c> / <c>wget …</c> import that command; anything
    /// else is read as curl's arguments (<c>-X POST https://x -H 'A: b'</c>). A single argument that is
    /// itself a whole <c>curl …</c> line (pasted inside quotes) is split as a line.
    /// </summary>
    public static HttpCommandDecision ParseArgs(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0) return HttpCommandDecision.Native("no arguments");
        if (argv.Count == 1 && (argv[0].TrimStart().StartsWith("curl ", StringComparison.Ordinal)
                                || argv[0].TrimStart().StartsWith("wget ", StringComparison.Ordinal)))
            return Parse(argv[0]);
        var words = argv[0] is "curl" or "wget" ? argv.ToList() : ["curl", .. argv];
        return ParseWords(words);
    }

    private static HttpCommandDecision ParseWords(List<string> words)
    {
        if (words.Count < 2) return HttpCommandDecision.Native("no arguments");
        return words[0] switch
        {
            "curl" => ParseCurl(words),
            "wget" => ParseWget(words),
            _ => HttpCommandDecision.Native("not curl or wget"),
        };
    }

    // ---- curl ---------------------------------------------------------------------------------

    private enum DataKind { Data, Raw, UrlEncode, Json }

    private static readonly Dictionary<char, string> CurlShort = new()
    {
        ['X'] = "--request", ['H'] = "--header", ['d'] = "--data", ['F'] = "--form", ['u'] = "--user",
        ['A'] = "--user-agent", ['e'] = "--referer", ['b'] = "--cookie", ['m'] = "--max-time",
        ['L'] = "--location", ['k'] = "--insecure", ['I'] = "--head", ['G'] = "--get", ['g'] = "--globoff",
        ['s'] = "--silent", ['S'] = "--show-error", ['i'] = "--include", ['v'] = "--verbose", ['f'] = "--fail",
        ['o'] = "--output", ['O'] = "--remote-name", ['w'] = "--write-out", ['D'] = "--dump-header",
        ['#'] = "--progress-bar", ['N'] = "--no-buffer",
    };

    private static readonly HashSet<string> CurlValued = new(StringComparer.Ordinal)
    {
        "--request", "--header", "--data", "--data-ascii", "--data-raw", "--data-binary", "--data-urlencode",
        "--json", "--form", "--form-string", "--user", "--user-agent", "--referer", "--cookie", "--max-time",
        "--url", "--oauth2-bearer", "--output", "--write-out", "--dump-header",
    };

    private static readonly HashSet<string> CurlFlags = new(StringComparer.Ordinal)
    {
        "--location", "--insecure", "--head", "--get", "--globoff", "--compressed", "--silent", "--show-error",
        "--include", "--verbose", "--no-progress-meter", "--fail", "--remote-name", "--progress-bar",
        "--no-buffer", "--create-dirs",
    };

    private static HttpCommandDecision ParseCurl(List<string> words)
    {
        // (option, value) in order; flags carry a null value.
        var options = new List<(string Name, string? Value)>();
        var urls = new List<string>();
        for (var i = 1; i < words.Count; i++)
        {
            var w = words[i];
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                if (CurlFlags.Contains(w)) { options.Add((w, null)); continue; }
                if (!CurlValued.Contains(w)) return HttpCommandDecision.Native($"unsupported option {w}");
                if (i + 1 >= words.Count) return HttpCommandDecision.Native($"{w} needs a value");
                options.Add((w, words[++i]));
                continue;
            }
            if (w.StartsWith('-') && w.Length > 1)
            {
                // A cluster: -sSL, -XPOST, -sH 'a: b'. A valued letter takes the rest of the cluster,
                // or the next word.
                for (var j = 1; j < w.Length; j++)
                {
                    if (!CurlShort.TryGetValue(w[j], out var name))
                        return HttpCommandDecision.Native($"unsupported option -{w[j]}");
                    if (!CurlValued.Contains(name)) { options.Add((name, null)); continue; }
                    string value;
                    if (j + 1 < w.Length) value = w[(j + 1)..];
                    else if (i + 1 < words.Count) value = words[++i];
                    else return HttpCommandDecision.Native($"-{w[j]} needs a value");
                    options.Add((name, value));
                    break;
                }
                continue;
            }
            urls.Add(w);
        }

        string? method = null;
        var headers = new List<HttpKeyValue>();
        var data = new List<(DataKind Kind, string Text)>();
        var multipart = new List<HttpKeyValue>();
        HttpAuthSpec auth = new();
        bool insecure = false, follow = false, head = false, get = false, compressed = false, fail = false;
        double? timeout = null;

        foreach (var (name, value) in options)
        {
            switch (name)
            {
                case "--request": method = value!; break;
                case "--header":
                {
                    var header = ParseHeader(value!);
                    if (header is null) return HttpCommandDecision.Native("header from a file or removing a header");
                    headers.Add(header);
                    break;
                }
                case "--data" or "--data-ascii" or "--data-binary":
                    if (value!.StartsWith('@')) return HttpCommandDecision.Native("data from a file");
                    data.Add((DataKind.Data, value));
                    break;
                case "--data-raw": data.Add((DataKind.Raw, value!)); break;
                case "--data-urlencode":
                {
                    var at = value!.IndexOf('@');
                    var eq = value.IndexOf('=');
                    if (at >= 0 && (eq < 0 || at < eq)) return HttpCommandDecision.Native("data from a file");
                    data.Add((DataKind.UrlEncode, value));
                    break;
                }
                case "--json":
                    if (value!.StartsWith('@')) return HttpCommandDecision.Native("data from a file");
                    data.Add((DataKind.Json, value));
                    break;
                case "--form" or "--form-string":
                {
                    var eq = value!.IndexOf('=');
                    if (eq <= 0) return HttpCommandDecision.Native("form field without a name");
                    var fieldValue = value[(eq + 1)..];
                    // -F reads @file / <file and ;type=… ; --form-string takes the value literally.
                    if (name == "--form" && (fieldValue.StartsWith('@') || fieldValue.StartsWith('<') || fieldValue.Contains(';')))
                        return HttpCommandDecision.Native("form field from a file or with attributes");
                    multipart.Add(new HttpKeyValue { Name = value[..eq], Value = fieldValue });
                    break;
                }
                case "--user":
                {
                    var colon = value!.IndexOf(':');
                    // No password: curl prompts for one, which only the real program can do.
                    if (colon < 0) return HttpCommandDecision.Native("user without a password");
                    if (auth.Type == HttpAuthTypes.Bearer) return HttpCommandDecision.Native("two kinds of auth");
                    auth = new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = value[..colon], Password = value[(colon + 1)..] };
                    break;
                }
                case "--oauth2-bearer":
                    if (auth.Type == HttpAuthTypes.Basic) return HttpCommandDecision.Native("two kinds of auth");
                    auth = new HttpAuthSpec { Type = HttpAuthTypes.Bearer, Token = value };
                    break;
                case "--user-agent": headers.Add(new HttpKeyValue { Name = "User-Agent", Value = value! }); break;
                case "--referer":
                    if (value!.Contains(";auto", StringComparison.Ordinal)) return HttpCommandDecision.Native("automatic referer");
                    headers.Add(new HttpKeyValue { Name = "Referer", Value = value });
                    break;
                case "--cookie":
                    // Without '=' it names a cookie FILE to read.
                    if (!value!.Contains('=')) return HttpCommandDecision.Native("cookie file");
                    headers.Add(new HttpKeyValue { Name = "Cookie", Value = value });
                    break;
                case "--max-time":
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0 || seconds > 86400)
                        return HttpCommandDecision.Native("max-time is not a number of seconds");
                    timeout = seconds;
                    break;
                case "--url": urls.Add(value!); break;
                case "--location": follow = true; break;
                case "--insecure": insecure = true; break;
                case "--head": head = true; break;
                case "--get": get = true; break;
                case "--globoff": break; // the panel never globs
                case "--compressed": compressed = true; break;
                case "--fail": fail = true; break;
                // --silent --show-error --include --verbose --no-progress-meter, and the output flags
                // (-o -O -w -D --progress-bar): how and where curl shows what came back. The panel
                // shows the response itself, so they change nothing it sends.
            }
        }

        if (urls.Count != 1) return HttpCommandDecision.Native(urls.Count == 0 ? "no URL" : "more than one URL");
        var url = urls[0];
        if (url.Contains('#')) return HttpCommandDecision.Native("URL fragment");
        if (url.Length == 0) return HttpCommandDecision.Native("empty URL");
        if (multipart.Count > 0 && data.Count > 0) return HttpCommandDecision.Native("both form and data");
        if (head && (data.Count > 0 || multipart.Count > 0) && !get) return HttpCommandDecision.Native("head with a body");

        var (path, query) = SplitUrl(url);
        var body = new HttpBodySpec();

        if (data.Count > 0)
        {
            var hasJson = data.Any(d => d.Kind == DataKind.Json);
            if (hasJson && (data.Count > 1 || get))
                return HttpCommandDecision.Native("--json with other data");
            if (get)
            {
                query.AddRange(SplitPairs(string.Join('&', data.Select(EncodeDataPart))));
            }
            else if (hasJson)
            {
                body = new HttpBodySpec { Mode = HttpBodyModes.Json, Text = data[0].Text };
            }
            else if (data.All(d => d.Kind == DataKind.UrlEncode && d.Text.IndexOf('=') > 0))
            {
                body = new HttpBodySpec
                {
                    Mode = HttpBodyModes.Form,
                    Fields = data.Select(d =>
                    {
                        var eq = d.Text.IndexOf('=');
                        return new HttpKeyValue { Name = d.Text[..eq], Value = d.Text[(eq + 1)..] };
                    }).ToList(),
                };
            }
            else
            {
                body = new HttpBodySpec { Mode = HttpBodyModes.Raw, Text = string.Join('&', data.Select(EncodeDataPart)) };
            }
        }
        else if (multipart.Count > 0)
        {
            body = new HttpBodySpec { Mode = HttpBodyModes.Multipart, Fields = multipart };
        }

        // A raw body's own type lives on the body: that is where the panel edits it, and it is what
        // makes copy-as-curl read back as the same request.
        if (body.Mode == HttpBodyModes.Raw)
        {
            var typeHeaders = headers.Where(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).ToList();
            if (typeHeaders.Count == 1)
            {
                body = body with { ContentType = typeHeaders[0].Value };
                headers.Remove(typeHeaders[0]);
            }
        }

        var implied = body.Mode != HttpBodyModes.None ? "POST" : head ? "HEAD" : "GET";
        return new HttpCommandDecision(new HttpRequestSpec
        {
            Method = string.IsNullOrEmpty(method) ? implied : method,
            Url = path,
            Query = query,
            Headers = headers,
            Body = body,
            Auth = auth,
            Insecure = insecure,
            FollowRedirects = follow,
            TimeoutSeconds = timeout,
            Compressed = compressed,
            FailOnError = fail,
        }, null);
    }

    /// <summary>How curl puts one data part on the wire: <c>--data-urlencode</c> encodes the content.</summary>
    private static string EncodeDataPart((DataKind Kind, string Text) part)
    {
        if (part.Kind != DataKind.UrlEncode) return part.Text;
        var eq = part.Text.IndexOf('=');
        if (eq < 0) return Uri.EscapeDataString(part.Text);
        var name = part.Text[..eq];
        var content = Uri.EscapeDataString(part.Text[(eq + 1)..]);
        return name.Length == 0 ? content : name + "=" + content;
    }

    /// <summary><c>Name: value</c>; <c>Name;</c> is an empty header. Null for what only curl can do.</summary>
    private static HttpKeyValue? ParseHeader(string text)
    {
        if (text.StartsWith('@')) return null;
        var colon = text.IndexOf(':');
        if (colon < 0)
        {
            if (text.EndsWith(';') && text.Length > 1) return new HttpKeyValue { Name = text[..^1].Trim(), Value = "" };
            return null;
        }
        var name = text[..colon].Trim();
        var value = text[(colon + 1)..].Trim();
        // `Name:` with nothing after it REMOVES a header curl would send.
        if (name.Length == 0 || value.Length == 0) return null;
        return new HttpKeyValue { Name = name, Value = value };
    }

    // ---- wget ---------------------------------------------------------------------------------

    private static HttpCommandDecision ParseWget(List<string> words)
    {
        var urls = new List<string>();
        var headers = new List<HttpKeyValue>();
        string? method = null, body = null, user = null, password = null, output = null;
        bool insecure = false, follow = true;
        double? timeout = null;

        for (var i = 1; i < words.Count; i++)
        {
            var w = words[i];
            if (w.StartsWith("--", StringComparison.Ordinal))
            {
                var eq = w.IndexOf('=');
                var name = eq < 0 ? w : w[..eq];
                string? Value()
                {
                    if (eq >= 0) return w[(eq + 1)..];
                    return i + 1 < words.Count ? words[++i] : null;
                }
                switch (name)
                {
                    case "--quiet" or "--server-response" or "--no-verbose": continue;
                    case "--no-check-certificate": insecure = true; continue;
                }
                var value = Value();
                if (value is null) return HttpCommandDecision.Native($"{name} needs a value");
                switch (name)
                {
                    case "--output-document": output = value; break;
                    case "--method": method = value; break;
                    case "--header":
                        var header = ParseHeader(value);
                        if (header is null) return HttpCommandDecision.Native("header wget cannot send as is");
                        headers.Add(header);
                        break;
                    case "--body-data" or "--post-data":
                        if (body is not null) return HttpCommandDecision.Native("two bodies");
                        body = value;
                        break;
                    case "--user-agent": headers.Add(new HttpKeyValue { Name = "User-Agent", Value = value }); break;
                    case "--referer": headers.Add(new HttpKeyValue { Name = "Referer", Value = value }); break;
                    case "--user" or "--http-user": user = value; break;
                    case "--password" or "--http-password": password = value; break;
                    case "--timeout":
                        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) || t <= 0 || t > 86400)
                            return HttpCommandDecision.Native("timeout is not a number of seconds");
                        timeout = t;
                        break;
                    case "--max-redirect":
                        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var max))
                            return HttpCommandDecision.Native("max-redirect is not a number");
                        follow = max > 0;
                        break;
                    default: return HttpCommandDecision.Native($"unsupported option {name}");
                }
                continue;
            }
            if (w.StartsWith('-') && w.Length > 1)
            {
                for (var j = 1; j < w.Length; j++)
                {
                    var c = w[j];
                    if (c is 'q' or 'S') continue;
                    if (c is 'O' or 'U' or 'T')
                    {
                        string? value = j + 1 < w.Length ? w[(j + 1)..] : i + 1 < words.Count ? words[++i] : null;
                        if (value is null) return HttpCommandDecision.Native($"-{c} needs a value");
                        if (c == 'O') output = value;
                        else if (c == 'U') headers.Add(new HttpKeyValue { Name = "User-Agent", Value = value });
                        else
                        {
                            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) || t <= 0 || t > 86400)
                                return HttpCommandDecision.Native("timeout is not a number of seconds");
                            timeout = t;
                        }
                        break;
                    }
                    return HttpCommandDecision.Native($"unsupported option -{c}");
                }
                continue;
            }
            urls.Add(w);
        }

        // -O names where wget writes; the panel shows the response, so it changes nothing sent.
        _ = output;
        if (urls.Count != 1) return HttpCommandDecision.Native(urls.Count == 0 ? "no URL" : "more than one URL");
        if (urls[0].Contains('#')) return HttpCommandDecision.Native("URL fragment");
        if ((user is null) != (password is null)) return HttpCommandDecision.Native("user without a password");

        var (path, query) = SplitUrl(urls[0]);
        var bodySpec = body is null ? new HttpBodySpec() : new HttpBodySpec { Mode = HttpBodyModes.Raw, Text = body };
        if (bodySpec.Mode == HttpBodyModes.Raw)
        {
            var typeHeaders = headers.Where(h => h.Name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).ToList();
            if (typeHeaders.Count == 1)
            {
                bodySpec = bodySpec with { ContentType = typeHeaders[0].Value };
                headers.Remove(typeHeaders[0]);
            }
        }
        return new HttpCommandDecision(new HttpRequestSpec
        {
            Method = method?.ToUpperInvariant() ?? (body is null ? "GET" : "POST"),
            Url = path,
            Query = query,
            Headers = headers,
            Body = bodySpec,
            Auth = user is null ? new HttpAuthSpec() : new HttpAuthSpec { Type = HttpAuthTypes.Basic, Username = user, Password = password },
            Insecure = insecure,
            FollowRedirects = follow,
            TimeoutSeconds = timeout,
        }, null);
    }

    // ---- shared -------------------------------------------------------------------------------

    /// <summary>The URL before '?', and its query as rows, raw (not decoded) so they round-trip.</summary>
    internal static (string Path, List<HttpKeyValue> Query) SplitUrl(string url)
    {
        var q = url.IndexOf('?');
        if (q < 0) return (url, []);
        return (url[..q], SplitPairs(url[(q + 1)..]));
    }

    internal static List<HttpKeyValue> SplitPairs(string text)
    {
        var rows = new List<HttpKeyValue>();
        foreach (var part in text.Split('&'))
        {
            if (part.Length == 0) continue;
            var eq = part.IndexOf('=');
            rows.Add(eq < 0
                ? new HttpKeyValue { Name = part, Value = "" }
                : new HttpKeyValue { Name = part[..eq], Value = part[(eq + 1)..] });
        }
        return rows;
    }

    internal static string DefaultRawContentType => FormContentType;
}

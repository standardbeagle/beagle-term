using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.Http;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary>
/// The one importer: curl/wget arguments (a pasted line, or argv beaglectl forwards verbatim) as an
/// HTTP client request, or the reason they cannot be one. It never intercepts a typed command — see
/// <c>TypedCurlRunsTheRealProgramTests</c> — so a refusal here is an error shown to whoever asked to
/// import, never a fallback.
/// </summary>
public sealed class HttpCommandLineTests
{
    private static HttpRequestSpec Widget(string line)
    {
        var d = HttpCommandLine.Parse(line);
        Assert.True(d.IsWidget, $"expected a request, got native: {d.NativeReason}");
        return d.Request!;
    }

    private static void Native(string line)
    {
        var d = HttpCommandLine.Parse(line);
        Assert.False(d.IsWidget, $"expected native for: {line}");
        Assert.False(string.IsNullOrEmpty(d.NativeReason));
    }

    [Fact]
    public void PlainGet()
    {
        var r = Widget("curl https://example.com/api");
        Assert.Equal("GET", r.Method);
        Assert.Equal("https://example.com/api", r.Url);
        Assert.Empty(r.Query);
        Assert.Equal(HttpBodyModes.None, r.Body.Mode);
        Assert.False(r.FollowRedirects);
        Assert.False(r.Insecure);
    }

    [Fact]
    public void QueryStringIsSplitIntoRows_Raw()
    {
        var r = Widget("curl 'https://x.test/a?b=1&c=%20d&flag'");
        Assert.Equal("https://x.test/a", r.Url);
        Assert.Equal(["b", "c", "flag"], r.Query.Select(q => q.Name));
        Assert.Equal(["1", "%20d", ""], r.Query.Select(q => q.Value));
    }

    [Fact]
    public void UrlFlag_AndMethod_AndHeaders()
    {
        var r = Widget("curl -X PUT --url https://x.test -H 'Accept: application/json' --header \"X-Trace: a b\"");
        Assert.Equal("PUT", r.Method);
        Assert.Equal("https://x.test", r.Url);
        Assert.Equal([("Accept", "application/json"), ("X-Trace", "a b")], r.Headers.Select(h => (h.Name, h.Value)));
    }

    [Theory]
    [InlineData("curl -XPOST https://x.test", "POST")]
    [InlineData("curl -sSLXDELETE https://x.test", "DELETE")]
    [InlineData("curl -I https://x.test", "HEAD")]
    [InlineData("curl --head https://x.test", "HEAD")]
    public void ShortClustersAndAttachedValues(string line, string method)
    {
        Assert.Equal(method, Widget(line).Method);
    }

    [Fact]
    public void ClusterFlagsAreAllApplied()
    {
        var r = Widget("curl -sSLkf https://x.test");
        Assert.True(r.FollowRedirects);
        Assert.True(r.Insecure);
        Assert.True(r.FailOnError);
    }

    [Fact]
    public void Insecure_IsExplicitAndCarried()
    {
        Assert.True(Widget("curl -k https://self-signed.test").Insecure);
        Assert.True(Widget("curl --insecure https://self-signed.test").Insecure);
        Assert.False(Widget("curl https://self-signed.test").Insecure);
    }

    [Fact]
    public void RepeatedData_IsJoinedWithAmpersand_AndImpliesPost()
    {
        var r = Widget("curl -d a=1 --data b=2 --data-raw '@c' --data-binary d=4 https://x.test");
        Assert.Equal("POST", r.Method);
        Assert.Equal(HttpBodyModes.Raw, r.Body.Mode);
        Assert.Equal("a=1&b=2&@c&d=4", r.Body.Text);
        Assert.Null(r.Body.ContentType);
    }

    [Fact]
    public void DataUrlencode_AllNamed_IsAForm()
    {
        var r = Widget("curl --data-urlencode 'q=hello world' --data-urlencode 'x=a&b' https://x.test");
        Assert.Equal(HttpBodyModes.Form, r.Body.Mode);
        Assert.Equal([("q", "hello world"), ("x", "a&b")], r.Body.Fields.Select(f => (f.Name, f.Value)));
    }

    [Fact]
    public void DataUrlencode_MixedWithData_IsRawAndEncoded()
    {
        var r = Widget("curl -d a=1 --data-urlencode 'b=c d' --data-urlencode 'e f' https://x.test");
        Assert.Equal(HttpBodyModes.Raw, r.Body.Mode);
        Assert.Equal("a=1&b=c%20d&e%20f", r.Body.Text);
    }

    [Fact]
    public void Json_SetsModeAndPost()
    {
        var r = Widget("curl --json '{\"a\": 1}' https://x.test");
        Assert.Equal("POST", r.Method);
        Assert.Equal(HttpBodyModes.Json, r.Body.Mode);
        Assert.Equal("{\"a\": 1}", r.Body.Text);
    }

    [Fact]
    public void ContentTypeHeader_MovesOntoARawBody()
    {
        var r = Widget("curl -H 'Content-Type: text/xml' -H 'X-A: 1' -d '<a/>' https://x.test");
        Assert.Equal("text/xml", r.Body.ContentType);
        Assert.Equal(["X-A"], r.Headers.Select(h => h.Name));
    }

    [Fact]
    public void Get_PutsDataInTheQuery()
    {
        var r = Widget("curl -G -d a=1 --data-urlencode 'q=x y' 'https://x.test/s?z=0'");
        Assert.Equal("GET", r.Method);
        Assert.Equal(HttpBodyModes.None, r.Body.Mode);
        Assert.Equal([("z", "0"), ("a", "1"), ("q", "x%20y")], r.Query.Select(q => (q.Name, q.Value)));
    }

    [Fact]
    public void Form_TextFields_AreMultipart()
    {
        var r = Widget("curl -F name=bob --form-string 'note=@literal' https://x.test");
        Assert.Equal(HttpBodyModes.Multipart, r.Body.Mode);
        Assert.Equal([("name", "bob"), ("note", "@literal")], r.Body.Fields.Select(f => (f.Name, f.Value)));
    }

    [Fact]
    public void UserAgentRefererCookie_AreHeaders()
    {
        var r = Widget("curl -A agent/1 -e https://ref.test -b 'a=1; b=2' https://x.test");
        Assert.Equal([("User-Agent", "agent/1"), ("Referer", "https://ref.test"), ("Cookie", "a=1; b=2")],
            r.Headers.Select(h => (h.Name, h.Value)));
    }

    [Fact]
    public void User_IsBasicAuth_Bearer_IsBearer()
    {
        var basic = Widget("curl -u 'me:p@ss:word' https://x.test").Auth;
        Assert.Equal((HttpAuthTypes.Basic, "me", "p@ss:word"), (basic.Type, basic.Username, basic.Password));
        var bearer = Widget("curl --oauth2-bearer tok https://x.test").Auth;
        Assert.Equal((HttpAuthTypes.Bearer, "tok"), (bearer.Type, bearer.Token));
    }

    [Fact]
    public void MaxTime_Compressed_Globoff()
    {
        var r = Widget("curl -m 2.5 --compressed -g 'https://x.test/[1-2]'");
        Assert.Equal(2.5, r.TimeoutSeconds);
        Assert.True(r.Compressed);
        Assert.Equal("https://x.test/[1-2]", r.Url);
    }

    [Fact]
    public void Quoting_SingleDoubleBackslashContinuation()
    {
        var r = Widget("curl -H 'It'\\''s: \"q\"' -H \"X-B: \\\"y\\\" \\\\ z\" \\\n  https://x.test/a\\ b");
        Assert.Equal(("It's", "\"q\""), (r.Headers[0].Name, r.Headers[0].Value));
        Assert.Equal("\"y\" \\ z", r.Headers[1].Value);
        Assert.Equal("https://x.test/a b", r.Url);
    }

    [Fact]
    public void Wget_WithStdoutOutput()
    {
        var r = Widget("wget -qO- --header='X-A: 1' --post-data='a=1' https://x.test");
        Assert.Equal("POST", r.Method);
        Assert.True(r.FollowRedirects);
        Assert.Equal("a=1", r.Body.Text);
        Assert.Equal(("X-A", "1"), (r.Headers[0].Name, r.Headers[0].Value));

        var put = Widget("wget -O - --method=put --body-data '{}' --no-check-certificate https://x.test");
        Assert.Equal("PUT", put.Method);
        Assert.True(put.Insecure);
    }

    [Theory]
    // Output flags say where curl puts what came back; the panel shows it, so they are ignored.
    [InlineData("curl -o out.html https://x.test")]
    [InlineData("curl -O https://x.test")]
    [InlineData("curl --output f https://x.test")]
    [InlineData("curl -sw '%{http_code}' https://x.test")]
    [InlineData("curl -D - --progress-bar https://x.test")]
    public void OutputFlags_AreIgnored(string line)
    {
        var r = Widget(line);
        Assert.Equal("https://x.test", r.Url);
        Assert.Equal("GET", r.Method);
        Assert.Empty(r.Headers);
    }

    [Fact]
    public void Url_WithBracketsOrVariables_IsLiteral()
    {
        Assert.Equal("https://x.test/[1-3]", Widget("curl 'https://x.test/[1-3]'").Url);
        Assert.Equal("https://x.test/{{id}}", Widget("curl 'https://x.test/{{id}}'").Url);
    }

    [Fact]
    public void Wget_WithoutStdout_IsImportedToo()
    {
        Assert.Equal("https://x.test", Widget("wget https://x.test").Url);
        Assert.Equal("https://x.test", Widget("wget -O page.html https://x.test").Url);
    }

    [Fact]
    public void Args_CurlStyle_WithoutTheProgramName()
    {
        var d = HttpCommandLine.ParseArgs(["-X", "POST", "https://x.test", "-H", "A: b", "-d", "{}"]);
        Assert.True(d.IsWidget, d.NativeReason);
        Assert.Equal("POST", d.Request!.Method);
        Assert.Equal(("A", "b"), (d.Request.Headers[0].Name, d.Request.Headers[0].Value));
        Assert.Equal("{}", d.Request.Body.Text);
    }

    [Fact]
    public void Args_AreTakenVerbatim_NotReSplitOrExpanded()
    {
        // A shell already expanded and split these; `$HOME` and `|` here are literal text.
        var d = HttpCommandLine.ParseArgs(["curl", "-H", "X-A: $HOME | x", "https://x.test/a b"]);
        Assert.True(d.IsWidget, d.NativeReason);
        Assert.Equal("$HOME | x", d.Request!.Headers[0].Value);
        Assert.Equal("https://x.test/a b", d.Request.Url);
    }

    [Fact]
    public void Args_WgetImport_AndAPastedLineInOneArgument()
    {
        var wget = HttpCommandLine.ParseArgs(["wget", "--method=PUT", "--body-data", "x", "https://x.test"]);
        Assert.Equal("PUT", wget.Request!.Method);
        var pasted = HttpCommandLine.ParseArgs(["curl -H 'A: b' https://x.test"]);
        Assert.True(pasted.IsWidget, pasted.NativeReason);
        Assert.Equal("A", pasted.Request!.Headers[0].Name);
    }

    [Fact]
    public void Args_Refusals_SayWhy()
    {
        Assert.Equal("no arguments", HttpCommandLine.ParseArgs([]).NativeReason);
        Assert.Equal("data from a file", HttpCommandLine.ParseArgs(["-d", "@f", "https://x.test"]).NativeReason);
        Assert.Equal("unsupported option --resolve", HttpCommandLine.ParseArgs(["--resolve", "x:1:2", "https://x.test"]).NativeReason);
    }

    [Theory]
    // An upload reads a file.
    [InlineData("curl -T file https://x.test")]
    // Unknown flags are never dropped.
    [InlineData("curl --resolve x:443:1.2.3.4 https://x.test")]
    [InlineData("curl -Z https://x.test")]
    [InlineData("curl --connect-timeout 3 https://x.test")]
    // Data or headers from files.
    [InlineData("curl -d @body.json https://x.test")]
    [InlineData("curl --data-binary @f https://x.test")]
    [InlineData("curl --data-urlencode name@file https://x.test")]
    [InlineData("curl -F file=@a.png https://x.test")]
    [InlineData("curl -F 'a=b;type=text/plain' https://x.test")]
    [InlineData("curl -H @headers.txt https://x.test")]
    [InlineData("curl -H 'Accept:' https://x.test")]
    [InlineData("curl -b cookies.txt https://x.test")]
    // curl would prompt for the password.
    [InlineData("curl -u me https://x.test")]
    // Shell features: the words would not be what curl receives.
    [InlineData("curl https://x.test | jq .")]
    [InlineData("curl https://x.test > out")]
    [InlineData("curl https://x.test && echo ok")]
    [InlineData("curl $URL")]
    [InlineData("curl \"https://x.test/$PATH\"")]
    [InlineData("curl `cat url`")]
    [InlineData("curl https://x.test/*")]
    [InlineData("curl ~/x")]
    [InlineData("curl https://x.test # comment")]
    [InlineData("curl https://x.test\ncurl https://y.test")]
    [InlineData("curl 'unterminated")]
    // More than one URL, none.
    [InlineData("curl https://a.test https://b.test")]
    [InlineData("curl -s")]
    [InlineData("curl")]
    [InlineData("curl --help")]
    // A wget option the client cannot reproduce.
    [InlineData("wget -r https://x.test")]
    // Not curl at all.
    [InlineData("curly https://x.test")]
    [InlineData("FOO=1 curl https://x.test")]
    [InlineData("curl.exe https://x.test")]
    [InlineData("command curl https://x.test")]
    public void IsRefused(string line) => Native(line);

    [Fact]
    public void ExplicitMethodWinsOverImplied()
    {
        Assert.Equal("PATCH", Widget("curl -X PATCH -d a https://x.test").Method);
        Assert.Equal("GET", Widget("curl -X GET -d a https://x.test").Method);
    }
}

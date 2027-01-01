using System.Net;
using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.PowerShell.Api;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.Http;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.HttpRequests;

/// <summary><c>http.*</c> over the wire: shapes, validation before use, and the secret rule end to end.</summary>
public sealed class HttpClientRpcHandlerTests : IDisposable
{
    private const string SecretValue = "wire-secret-987";
    private readonly TestTempDir _rootTemp = TestTempDir.Create("http-rpc");
    private string _root => _rootTemp.Path;
    private readonly HttpClientRpcHandler _handler;

    public HttpClientRpcHandlerTests()
    {
        var api = new ApiService(new EchoHandler());
        _handler = new HttpClientRpcHandler(
            new HttpClientStore(_root, t => t.Contains(SecretValue, StringComparison.Ordinal)),
            new HttpRequestRunner(api, n => n == "TOKEN" ? SecretValue : null, t => t.Replace(SecretValue, "[held]")));
    }

    public void Dispose()
    {
        _handler.Dispose();
        _rootTemp.Dispose();
    }

    [Fact]
    public async Task Parse_AnswersTheDecision()
    {
        var yes = await Dispatch(HttpCapabilityMethods.Parse, new { commandLine = "curl -k https://x.test" });
        Assert.True(yes.GetProperty("result").GetProperty("widget").GetBoolean());
        Assert.True(yes.GetProperty("result").GetProperty("request").GetProperty("insecure").GetBoolean());

        var no = await Dispatch(HttpCapabilityMethods.Parse, new { commandLine = "curl -T f https://x.test" });
        Assert.False(no.GetProperty("result").GetProperty("widget").GetBoolean());
        Assert.False(string.IsNullOrEmpty(no.GetProperty("result").GetProperty("reason").GetString()));
    }

    [Fact]
    public async Task Format_RedactsByDefault()
    {
        var request = new { url = "https://x.test", headers = new[] { new { name = "Authorization", value = "Bearer abc", enabled = true } } };
        var redacted = await Dispatch(HttpCapabilityMethods.Format, new { request });
        Assert.DoesNotContain("abc", redacted.GetProperty("result").GetProperty("commandLine").GetString());
        var full = await Dispatch(HttpCapabilityMethods.Format, new { request, includeCredentials = true });
        Assert.Contains("Bearer abc", full.GetProperty("result").GetProperty("commandLine").GetString());
    }

    [Fact]
    public async Task Send_WithAnEnvironment_NeverPutsTheSecretOnTheWire()
    {
        var saved = await Dispatch(HttpCapabilityMethods.EnvironmentsSave, new
        {
            environment = new { name = "dev", variables = new[] { new { name = "tok", value = "{{secret:TOKEN}}", enabled = true } } },
        });
        Assert.True(saved.GetProperty("result").GetProperty("saved").GetBoolean());

        var reply = await Dispatch(HttpCapabilityMethods.Send, new
        {
            request = new { url = "https://echo.test", headers = new[] { new { name = "Authorization", value = "Bearer {{tok}}", enabled = true } } },
            environment = "dev",
        });

        var text = reply.GetRawText();
        Assert.DoesNotContain(SecretValue, text);
        Assert.Equal(200, reply.GetProperty("result").GetProperty("response").GetProperty("status").GetInt32());
        Assert.Equal("Bearer {{tok}}", reply.GetProperty("result").GetProperty("request").GetProperty("headers")[0].GetProperty("value").GetString());
        Assert.DoesNotContain(SecretValue, File.ReadAllText(Path.Combine(_root, HttpClientStore.EnvironmentsFile)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"request\":{\"url\":\"\"}}")]
    [InlineData("{\"request\":{\"url\":\"https://x\",\"body\":{\"mode\":\"weird\"}}}")]
    [InlineData("{\"request\":{\"url\":\"https://x\",\"timeoutSeconds\":-1}}")]
    [InlineData("{\"request\":\"not an object\"}")]
    public async Task Send_RefusesABadRequest_BeforeSending(string parameters)
    {
        var reply = await DispatchRaw(HttpCapabilityMethods.Send, parameters);
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Send_RefusesTooManyRows()
    {
        var rows = Enumerable.Range(0, HttpClientRpcHandler.MaxRows + 1).Select(i => new { name = "h" + i, value = "v", enabled = true });
        var reply = await Dispatch(HttpCapabilityMethods.Send, new { request = new { url = "https://x.test", headers = rows } });
        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UnknownEnvironment_IsAnError()
    {
        var reply = await Dispatch(HttpCapabilityMethods.Send, new { request = new { url = "https://x.test" }, environment = "missing" });
        Assert.Equal("No such environment on this host", reply.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Collections_ListSaveDelete()
    {
        var empty = await Dispatch(HttpCapabilityMethods.CollectionsList, new { });
        Assert.Equal(0, empty.GetProperty("result").GetProperty("items").GetArrayLength());

        await Dispatch(HttpCapabilityMethods.CollectionsSave, new
        {
            collection = new { name = "api", items = new[] { new { name = "me", folder = "", request = new { url = "https://x.test/me" } } } },
        });
        var listed = await Dispatch(HttpCapabilityMethods.CollectionsList, new { });
        Assert.Equal("api", listed.GetProperty("result").GetProperty("items")[0].GetProperty("name").GetString());

        var deleted = await Dispatch(HttpCapabilityMethods.CollectionsDelete, new { name = "api" });
        Assert.True(deleted.GetProperty("result").GetProperty("deleted").GetBoolean());
    }

    // ---- http.history: the same caller rule as secret.credential ----------------------------

    [Theory]
    [InlineData("window", true)]
    [InlineData("terminal", false)]
    [InlineData("ended terminal", false)]
    public async Task HistoryEntry_TypedCredentials_AreForTheWindow_NotForATerminal(string caller, bool given)
    {
        var terminal = "terminal-" + Guid.NewGuid().ToString("N");
        var parameters = new Dictionary<string, object> { ["includeCredentials"] = true };
        if (caller != "window") parameters[ProcessTokens.Param] = ProcessTokens.Issue(terminal);
        try
        {
            if (caller == "ended terminal") ProcessTokens.Revoke(terminal);
            await Dispatch(HttpCapabilityMethods.Send, new
            {
                request = new
                {
                    url = "https://user:typed-url-pw@echo.test/a",
                    headers = new[] { new { name = "Authorization", value = "Bearer typed-token", enabled = true } },
                },
            });
            parameters["id"] = _handler.Runner.History(1)[0].Id;

            var reply = await Dispatch(HttpCapabilityMethods.History, parameters);

            // A terminal gets the entry, not an error.
            var request = reply.GetProperty("result").GetProperty("entry").GetProperty("request");
            Assert.Equal(given ? "https://user:typed-url-pw@echo.test/a" : "https://user@echo.test/a", request.GetProperty("url").GetString());
            Assert.Equal(given ? "Bearer typed-token" : HttpCredentials.Placeholder, request.GetProperty("headers")[0].GetProperty("value").GetString());
            if (!given) Assert.DoesNotContain("typed-", reply.GetRawText());

            parameters.Remove("id");
            Assert.DoesNotContain("typed-", (await Dispatch(HttpCapabilityMethods.History, parameters)).GetRawText());
        }
        finally
        {
            ProcessTokens.Revoke(terminal);
        }
    }

    /// <summary>A terminal needs no value from the history, so none has to be recognised: it gets names and references.</summary>
    [Fact]
    public async Task History_GivesATerminalNames_AndNoValues()
    {
        var terminal = "terminal-" + Guid.NewGuid().ToString("N");
        var token = ProcessTokens.Issue(terminal);
        try
        {
            object Row(string name, string value) => new { name, value, enabled = true };
            foreach (var body in new object[]
                     {
                         new { mode = "raw", contentType = "text/plain", text = "typed-body" },
                         new { mode = "form", fields = new[] { Row("colour", "typed-field") } },
                     })
            {
                await Dispatch(HttpCapabilityMethods.Send, new
                {
                    request = new
                    {
                        method = "POST",
                        url = "https://echo.test/a?colour=typed-url&typed-bare#typed-end",
                        query = new[] { Row("shape", "a&typed-query"), Row("typed-word", "") },
                        headers = new[] { Row("X-Unlisted", "typed-header"), Row("X-Ref", "{{secret:TOKEN}}") },
                        body,
                    },
                });
                var id = _handler.Runner.History(1)[0].Id;

                var entry = (await Dispatch(HttpCapabilityMethods.History, new Dictionary<string, object>
                    { ["id"] = id, ["includeCredentials"] = true, [ProcessTokens.Param] = token })).GetRawText();
                var list = (await Dispatch(HttpCapabilityMethods.History, new Dictionary<string, object> { [ProcessTokens.Param] = token })).GetRawText();
                Assert.DoesNotContain("typed-", entry);
                Assert.DoesNotContain("typed-", list);
                Assert.Contains("echo.test/a?colour=", list);
                Assert.Contains("X-Unlisted", entry);
                Assert.Contains("{{secret:TOKEN}}", entry);

                // The window's own list names what is no credential as it was typed.
                Assert.Contains("colour=typed-url", (await Dispatch(HttpCapabilityMethods.History, new { })).GetRawText());
            }
        }
        finally
        {
            ProcessTokens.Revoke(terminal);
        }
    }

    // ---- http.request: bctl http / MCP http_request ----------------------------------------

    [Fact]
    public async Task Request_Send_ParsesArgvAndAnswers_WithoutAWindow()
    {
        var opened = 0;
        _handler.OpenInWindow = (_, _, _, _, _) => { opened++; return Task.FromResult(new WindowRequests.Answer(true, null, null)); };
        var reply = await Dispatch(HttpCapabilityMethods.Request, new
        {
            args = new[] { "-X", "POST", "https://echo.test/a", "-H", "Authorization: Bearer typed", "-d", "{}" },
            send = true,
        });
        var result = reply.GetProperty("result");
        Assert.Equal(200, result.GetProperty("response").GetProperty("status").GetInt32());
        Assert.Contains("Bearer typed", result.GetProperty("response").GetProperty("body").GetString());
        Assert.Equal("POST", result.GetProperty("request").GetProperty("method").GetString());
        Assert.Equal(0, result.GetProperty("exitCode").GetInt32());
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task Request_WithoutSend_OpensThePanel_PreFilled_AndSendsNothing()
    {
        (string Domain, string Cmd, string Args, string? Caller)? call = null;
        _handler.OpenInWindow = (domain, cmd, args, caller, _) =>
        {
            call = (domain, cmd, JsonSerializer.Serialize(args, new JsonSerializerOptions(JsonSerializerDefaults.Web)), caller);
            return Task.FromResult(new WindowRequests.Answer(true, JsonSerializer.SerializeToElement(new { id = "w1" }), null));
        };
        var reply = await Dispatch(HttpCapabilityMethods.Request, new { args = new[] { "curl", "-H", "A: b", "https://x.test/q?z=1" } });

        Assert.NotNull(call);
        Assert.Equal(("panel", "http"), (call!.Value.Domain, call.Value.Cmd));
        // A parsed definition, not a command line: the window renders, it does not parse.
        Assert.Contains("\"url\":\"https://x.test/q\"", call.Value.Args);
        Assert.DoesNotContain("\"response\"", call.Value.Args);
        Assert.Null(call.Value.Caller); // no token: no claimed id is ever forwarded
        Assert.Equal("w1", reply.GetProperty("result").GetProperty("panel").GetProperty("id").GetString());
        Assert.Empty(_handler.Runner.History(200));
    }

    [Fact]
    public async Task Request_WithNoWindow_IsTheWindowsFixedError()
    {
        var reply = await Dispatch(HttpCapabilityMethods.Request, new { args = new[] { "https://x.test" } });
        Assert.Equal("no-window", reply.GetProperty("error").GetProperty("data").GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Request_SentButThePanelFailed_StillAnswersTheResponse()
    {
        _handler.OpenInWindow = (_, _, _, _, _) => Task.FromResult(new WindowRequests.Answer(false, null, "timeout"));
        var reply = await Dispatch(HttpCapabilityMethods.Request, new { args = new[] { "https://echo.test" }, send = true, open = true });
        var result = reply.GetProperty("result");
        Assert.Equal(200, result.GetProperty("response").GetProperty("status").GetInt32());
        Assert.False(result.GetProperty("panel").GetProperty("opened").GetBoolean());
        Assert.Equal("timeout", result.GetProperty("panel").GetProperty("reason").GetString());
    }

    [Theory]
    [InlineData("{\"args\":[\"-d\",\"@body.json\",\"https://x.test\"]}", "Cannot import that request: data from a file")]
    [InlineData("{\"args\":[\"--resolve\",\"x:1:2\",\"https://x.test\"]}", "Cannot import that request: unsupported option --resolve")]
    [InlineData("{\"args\":[1]}", "'args' must be strings")]
    [InlineData("{}", "Give 'args' (curl or wget arguments) or 'request'")]
    public async Task Request_Refusals_SayWhy(string parameters, string message)
    {
        var reply = await DispatchRaw(HttpCapabilityMethods.Request, parameters);
        Assert.Equal(message, reply.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Request_Structured_IsTheSameAsArgs()
    {
        var reply = await Dispatch(HttpCapabilityMethods.Request, new { request = new { method = "PUT", url = "https://echo.test" }, send = true });
        Assert.Equal("PUT", reply.GetProperty("result").GetProperty("request").GetProperty("method").GetString());
    }

    [Fact]
    public async Task SaveRequest_AddsToTheCollection_AndNeedsBothFields()
    {
        foreach (var name in new[] { "one", "two" })
        {
            var saved = await Dispatch(HttpCapabilityMethods.CollectionsSaveRequest,
                new { collection = "api", item = new { name, request = new { url = "https://x.test/" + name } } });
            Assert.True(saved.GetProperty("result").GetProperty("saved").GetBoolean());
        }
        var listed = await Dispatch(HttpCapabilityMethods.CollectionsList, new { });
        Assert.Equal(2, listed.GetProperty("result").GetProperty("items")[0].GetProperty("items").GetArrayLength());

        Assert.True((await Dispatch(HttpCapabilityMethods.CollectionsSaveRequest, new { collection = "api" })).TryGetProperty("error", out _));
        Assert.True((await Dispatch(HttpCapabilityMethods.CollectionsSaveRequest,
            new { item = new { name = "x", request = new { url = "https://x.test" } } })).TryGetProperty("error", out _));
    }

    [Fact]
    public async Task CollectionSave_BlanksTypedCredentials_AndSaysWhich()
    {
        var reply = await Dispatch(HttpCapabilityMethods.CollectionsSave, new
        {
            collection = new
            {
                name = "api",
                items = new[]
                {
                    new
                    {
                        name = "me", folder = "",
                        request = new
                        {
                            url = "https://x.test/me",
                            headers = new[] { new { name = "Authorization", value = "Bearer typed-token", enabled = true } },
                            auth = new { type = "basic", username = "u", password = "{{secret:PW}}" },
                        },
                    },
                },
            },
        });
        var redacted = reply.GetProperty("result").GetProperty("redacted");
        Assert.Equal(["me: Authorization header"], redacted.EnumerateArray().Select(e => e.GetString()));
        var file = File.ReadAllText(Path.Combine(_root, HttpClientStore.CollectionsFile));
        Assert.DoesNotContain("typed-token", file);
        Assert.Contains("{{secret:PW}}", file);
    }

    // ---- http.environments: the rule of HttpCredentials, as for a saved request -----------------

    private string EnvironmentsPath => Path.Combine(_root, HttpClientStore.EnvironmentsFile);

    private static object Variable(string name, string value) => new { name, value, enabled = true };

    /// <summary>As the user writes it by hand, or an earlier version saved it.</summary>
    private void WriteEnvironment(params object[] variables) =>
        File.WriteAllText(EnvironmentsPath, JsonSerializer.Serialize(new { version = 1, items = new[] { new { name = "dev", variables } } }));

    private static Dictionary<string, string?> Values(JsonElement listed) =>
        listed.GetProperty("result").GetProperty("items")[0].GetProperty("variables").EnumerateArray()
            .ToDictionary(v => v.GetProperty("name").GetString()!, v => v.GetProperty("value").GetString());

    private static string[] Marked(JsonElement listed) =>
        listed.GetProperty("result").GetProperty("items")[0].GetProperty("variables").EnumerateArray()
            .Where(v => v.TryGetProperty("redacted", out var r) && r.GetBoolean()).Select(v => v.GetProperty("name").GetString()!).ToArray();

    private async Task AsCaller(bool terminal, Func<Func<string, Dictionary<string, object>, Task<JsonElement>>, Task> act)
    {
        var id = "terminal-" + Guid.NewGuid().ToString("N");
        var token = terminal ? ProcessTokens.Issue(id) : null;
        try
        {
            await act((method, parameters) =>
            {
                if (token is not null) parameters[ProcessTokens.Param] = token;
                return Dispatch(method, parameters);
            });
        }
        finally
        {
            ProcessTokens.Revoke(id);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnvironmentSave_BlanksTypedCredentials_SaysWhich_AndASendSaysWhatToDo(bool terminal) =>
        await AsCaller(terminal, async call =>
        {
            var saved = await call(HttpCapabilityMethods.EnvironmentsSave, new()
            {
                ["environment"] = new
                {
                    name = "dev",
                    variables = new[]
                    {
                        Variable("base", "https://echo.test"), Variable("token", "typed-token"),
                        Variable("db", "https://me:typed-url-pw@echo.test"), Variable("auth", "Bearer {{secret:TOKEN}}"),
                    },
                },
            });

            Assert.Equal(["token", "db"], saved.GetProperty("result").GetProperty("redacted").EnumerateArray().Select(e => e.GetString()));
            var file = File.ReadAllText(EnvironmentsPath);
            Assert.DoesNotContain("typed-", file);
            Assert.Contains("{{secret:TOKEN}}", file);
            Assert.Contains("https://echo.test", file);

            // What needs no blanked variable is sent.
            var sent = await call(HttpCapabilityMethods.Send, new() { ["request"] = new { url = "{{base}}" }, ["environment"] = "dev" });
            Assert.Equal(200, sent.GetProperty("result").GetProperty("response").GetProperty("status").GetInt32());

            var failed = await call(HttpCapabilityMethods.Send, new()
            {
                ["request"] = new { url = "{{base}}", headers = new[] { Variable("Authorization", "Bearer {{token}}") } },
                ["environment"] = "dev",
            });
            var response = failed.GetProperty("result").GetProperty("response");
            Assert.Equal(0, response.GetProperty("status").GetInt32());
            Assert.Contains("token", response.GetProperty("error").GetString());
            Assert.Contains("{{secret:NAME}}", response.GetProperty("error").GetString());
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnvironmentsList_GivesTheWindowNoCredential_AndATerminalNamesAndReferences(bool terminal) =>
        await AsCaller(terminal, async call =>
        {
            WriteEnvironment(Variable("base", "https://echo.test"), Variable("token", "typed-token"),
                Variable("site", "https://me:typed-url-pw@echo.test"), Variable("auth", "Bearer {{secret:TOKEN}}"));

            var listed = await call(HttpCapabilityMethods.EnvironmentsList, new());

            Assert.DoesNotContain("typed-", listed.GetRawText());
            var values = Values(listed);
            Assert.Equal(["base", "token", "site", "auth"], values.Keys);
            Assert.Equal("Bearer {{secret:TOKEN}}", values["auth"]);
            Assert.Equal(terminal ? "" : "https://echo.test", values["base"]);
            Assert.Equal(terminal ? ["base", "token", "site"] : ["token", "site"], Marked(listed));
        });

    /// <summary>A value that stands in the file already is the user's: it stays there and works, and is not shown.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnEarlierValue_StaysInTheFile_IsSent_AndIsMaskedInTheResponse(bool terminal) =>
        await AsCaller(terminal, async call =>
        {
            WriteEnvironment(Variable("base", "https://echo.test"), Variable("token", "typed-token"));

            var sent = await call(HttpCapabilityMethods.Send, new()
            {
                ["request"] = new { url = "{{base}}", headers = new[] { Variable("Authorization", "Bearer {{token}}") } },
                ["environment"] = "dev",
            });
            Assert.DoesNotContain("typed-", sent.GetRawText());
            Assert.Equal("auth=Bearer [secret]", sent.GetProperty("result").GetProperty("response").GetProperty("body").GetString());

            // Another environment comes and goes; then what was listed is saved back.
            await call(HttpCapabilityMethods.EnvironmentsSave, new() { ["environment"] = new { name = "other", variables = Array.Empty<object>() } });
            await call(HttpCapabilityMethods.EnvironmentsDelete, new() { ["name"] = "other" });
            var listed = await call(HttpCapabilityMethods.EnvironmentsList, new());
            var back = await call(HttpCapabilityMethods.EnvironmentsSave, new() { ["environment"] = listed.GetProperty("result").GetProperty("items")[0] });
            Assert.True(back.GetProperty("result").GetProperty("saved").GetBoolean());

            var file = File.ReadAllText(EnvironmentsPath);
            Assert.Contains("typed-token", file);
            Assert.Contains("https://echo.test", file);
        });

    private Task<JsonElement> Dispatch(string method, object parameters) => DispatchRaw(method, JsonSerializer.Serialize(parameters));

    private async Task<JsonElement> DispatchRaw(string method, string parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{parameters}}}";
        await _handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }

    private sealed class EchoHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("auth=" + request.Headers.Authorization, Encoding.UTF8, "text/plain"),
            });
    }
}

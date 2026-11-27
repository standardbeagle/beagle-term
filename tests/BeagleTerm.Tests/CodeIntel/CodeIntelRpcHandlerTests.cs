using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities;
using BeagleTerm.SessionServer.Capabilities.CodeIntel;
using BeagleTerm.Terminal;
using Xunit;

namespace BeagleTerm.Tests.CodeIntel;

/// <summary>
/// The <c>code.*</c> wire: a bad request is InvalidParams, "nothing can answer" is a successful
/// <c>available:false</c>, a failed provider is <see cref="CodeIntelErrors.ProviderFailed"/> with
/// an allowlisted message, and no path outside the root reaches a provider.
/// </summary>
public sealed class CodeIntelRpcHandlerTests : IDisposable
{
    private readonly TempProject _project = new();
    private readonly FakeProvider _provider = new("fake");
    private readonly CodeIntelRpcHandler _handler;

    public CodeIntelRpcHandlerTests() => _handler = new CodeIntelRpcHandler(new CodeIntelRegistry([_provider]));

    public void Dispose() => _project.Dispose();

    private async Task<JsonElement> Dispatch(string method, object parameters)
    {
        using var output = new MemoryStream();
        var client = new ServerClient(new StreamReader(new MemoryStream()),
            new StreamWriter(output, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true });
        var json = $"{{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"{method}\",\"params\":{JsonSerializer.Serialize(parameters)}}}";
        await _handler.HandleAsync(method, client, JsonRpcProtocol.TryParseRequest(json)!, CancellationToken.None);
        return JsonDocument.Parse(Encoding.UTF8.GetString(output.ToArray())).RootElement.Clone();
    }

    [Fact]
    public async Task ASearch_AnswersWithTheProvidersShape_SerializedAsItsRuntimeType()
    {
        _provider.Answer = () => new CodeSearchResponse
        {
            Hits = [new CodeSearchHit("src/app.py", 7, 4, "helper", 1.5, null)],
            Truncated = true,
        };

        var reply = await Dispatch(CodeIntelCapabilityMethods.Search, new { root = _project.Directory, query = "helper" });

        var result = reply.GetProperty("result");
        Assert.True(result.GetProperty("available").GetBoolean());
        Assert.Equal("fake", result.GetProperty("provider").GetString());
        Assert.Equal(_project.Root.Path, result.GetProperty("root").GetString());
        Assert.Equal("literal", result.GetProperty("mode").GetString());
        Assert.True(result.GetProperty("truncated").GetBoolean());
        Assert.Equal("src/app.py", result.GetProperty("hits")[0].GetProperty("path").GetString());
    }

    [Fact]
    public async Task NothingToAnswerWith_IsASuccessfulUnavailableResult()
    {
        _provider.Probe = CodeIntelProbe.No(CodeIntelReasons.NoProvider, "install it");

        var reply = await Dispatch(CodeIntelCapabilityMethods.Summary, new { root = _project.Directory });

        var result = reply.GetProperty("result");
        Assert.False(result.GetProperty("available").GetBoolean());
        Assert.Equal(CodeIntelReasons.NoProvider, result.GetProperty("reason").GetString());
        Assert.Equal("install it", result.GetProperty("hint").GetString());
    }

    [Theory]
    [InlineData(CodeIntelCapabilityMethods.Outline, """{ "path": "../outside.py" }""")]
    [InlineData(CodeIntelCapabilityMethods.Summary, """{ "path": "../" }""")]
    [InlineData(CodeIntelCapabilityMethods.Modules, """{ "path": "src/../../x" }""")]
    [InlineData(CodeIntelCapabilityMethods.Search, """{ "query": "x", "paths": ["src", "../../etc"] }""")]
    public async Task APathOutsideTheRoot_IsInvalidParams_AndNoProviderIsAsked(string method, string extra)
    {
        var parameters = JsonSerializer.Deserialize<Dictionary<string, object?>>(extra)!;
        parameters["root"] = _project.Directory;

        var reply = await Dispatch(method, parameters);

        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Contains("inside the project root", reply.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public async Task AnAbsolutePathOutsideTheRoot_IsInvalidParams()
    {
        var outside = Path.Combine(Path.GetDirectoryName(_project.Root.Path)!, "x.py");

        var reply = await Dispatch(CodeIntelCapabilityMethods.Outline, new { root = _project.Directory, path = outside });

        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, _provider.Calls);
    }

    [Theory]
    [InlineData(CodeIntelCapabilityMethods.Search, """{ "root": "relative" , "query": "x" }""")]
    [InlineData(CodeIntelCapabilityMethods.Search, """{ "query": "x" }""")]
    [InlineData(CodeIntelCapabilityMethods.Search, """{ "root": "ROOT" }""")]
    [InlineData(CodeIntelCapabilityMethods.Search, """{ "root": "ROOT", "query": "x", "mode": "fuzzy" }""")]
    [InlineData(CodeIntelCapabilityMethods.Modules, """{ "root": "ROOT", "kinds": ["inherits"] }""")]
    [InlineData(CodeIntelCapabilityMethods.Modules, """{ "root": "ROOT", "depth": 99 }""")]
    [InlineData(CodeIntelCapabilityMethods.Definition, """{ "root": "ROOT" }""")]
    [InlineData(CodeIntelCapabilityMethods.Outline, """{ "root": "ROOT" }""")]
    [InlineData(CodeIntelCapabilityMethods.Symbols, """{ "root": "ROOT", "kind": "class; rm -rf" }""")]
    [InlineData(CodeIntelCapabilityMethods.Search, """{ "root": "ROOT", "query": 42 }""")]
    public async Task AMalformedRequest_IsInvalidParams(string method, string parameters)
    {
        var json = parameters.Replace("ROOT", JsonEncodedText.Encode(_project.Directory).ToString());

        var reply = await Dispatch(method, JsonDocument.Parse(json).RootElement);

        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(0, _provider.Calls);
    }

    [Fact]
    public async Task AQueryOverTheBound_IsRefusedBeforeAnythingIsAsked()
    {
        var reply = await Dispatch(CodeIntelCapabilityMethods.Search,
            new { root = _project.Directory, query = new string('x', CodeIntelRpcHandler.MaxQueryChars + 1) });

        Assert.Equal(JsonRpcProtocol.InvalidParams, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Theory]
    [InlineData(null, CodeIntelRpcHandler.DefaultMax)]
    [InlineData(0, CodeIntelRpcHandler.DefaultMax)]
    [InlineData(5, 5)]
    [InlineData(100000, CodeIntelRpcHandler.MaxResults)]
    public void Max_IsDefaultedAndCapped(int? asked, int expected)
        => Assert.Equal(expected, CodeIntelRpcHandler.Bound(asked));

    [Fact]
    public async Task AFailedProvider_IsProviderFailed_WithTheAllowlistedMessageOnly()
    {
        _provider.Answer = () => throw new CodeIntelProviderException(CodeIntelProviderException.CouldNotAnswer,
            new InvalidOperationException("/home/me/secret"));

        var reply = await Dispatch(CodeIntelCapabilityMethods.Search, new { root = _project.Directory, query = "x" });

        var error = reply.GetProperty("error");
        Assert.Equal(CodeIntelErrors.ProviderFailed, error.GetProperty("code").GetInt32());
        Assert.Equal(CodeIntelProviderException.CouldNotAnswer, error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task AnUnexpectedException_LeaksNothing()
    {
        _provider.Answer = () => throw new InvalidOperationException("/home/me/secret");

        var reply = await Dispatch(CodeIntelCapabilityMethods.Search, new { root = _project.Directory, query = "x" });

        Assert.DoesNotContain("secret", reply.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task Capability_DescribesEveryProvider()
    {
        Assert.Equal(CapabilityIds.CodeIntel, _handler.CapabilityId);
        var provider = Assert.Single(_handler.Details!.Providers!);
        Assert.Equal("fake", provider.Id);
        Assert.True(await _handler.IsAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public void EveryMethod_IsUnordered_AndOnlySearchIsCancellable()
    {
        foreach (var method in CodeIntelCapabilityMethods.All)
        {
            Assert.True(DispatchOrdering.HasPolicy(method), method);
            Assert.Equal(method == CodeIntelCapabilityMethods.Search, DispatchOrdering.IsCancellable(method));
        }
    }

    [Fact]
    public void Composition_RegistersTheCapability()
    {
        using var composition = CapabilityComposition.Create();
        Assert.IsType<CodeIntelRpcHandler>(composition.CodeIntel);
    }
}

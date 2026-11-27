using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.CodeIntel;
using Xunit;

namespace BeagleTerm.Tests.CodeIntel;

/// <summary>
/// The one selection rule: the first provider available for the root that implements the
/// operation (and mode) answers; a provider whose installed version lacks it falls through.
/// </summary>
public sealed class CodeIntelRegistryTests : IDisposable
{
    private readonly TempProject _project = new();

    public void Dispose() => _project.Dispose();

    private Task<CodeIntelAnswer> Search(CodeIntelRegistry registry, string mode = CodeSearchModes.Literal)
        => registry.RunAsync(_project.Root, CodeIntelOperations.Search, mode,
            p => p.SearchAsync(_project.Root, new CodeSearchQuery("x", mode, [], 10, false), CancellationToken.None),
            CancellationToken.None);

    [Fact]
    public async Task FirstAvailableProviderAnswers_AndTheAnswerIsStamped()
    {
        var down = new FakeProvider("a", CodeIntelProbe.No(CodeIntelReasons.NoProvider, "install a"));
        var up = new FakeProvider("b");
        var later = new FakeProvider("c");

        var answer = await Search(new CodeIntelRegistry([down, up, later]));

        Assert.True(answer.Available);
        Assert.Equal("b", answer.Provider);
        Assert.Equal(_project.Root.Path, answer.Root);
        Assert.Equal(0, down.Calls);
        Assert.Equal(1, up.Calls);
        Assert.Equal(0, later.Calls);
    }

    [Fact]
    public async Task OrderVariable_ReordersAndFilters()
    {
        var a = new FakeProvider("a");
        var b = new FakeProvider("b");
        var registry = new CodeIntelRegistry([a, b], "b");

        Assert.Equal(["b"], registry.Providers.Select(p => p.Id));
        Assert.Equal("b", (await Search(registry)).Provider);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("none")]
    public async Task OrderVariable_Off_DisablesTheCapability(string order)
    {
        var registry = new CodeIntelRegistry([new FakeProvider("a")], order);

        var answer = await Search(registry);

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.NoProvider, answer.Reason);
        Assert.False(await registry.AnyAvailableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task NoProviderInstalled_IsASuccessfulUnavailableAnswer_WithTheProvidersHint()
    {
        var registry = new CodeIntelRegistry([new FakeProvider("a", CodeIntelProbe.No(CodeIntelReasons.NoProvider, "install a"))]);

        var answer = await Search(registry);

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.NoProvider, answer.Reason);
        Assert.Equal("install a", answer.Hint);
    }

    [Fact]
    public async Task AModeNoProviderOffers_IsUnsupportedMode()
    {
        var answer = await Search(new CodeIntelRegistry([new FakeProvider("a")]), CodeSearchModes.Semantic);

        Assert.False(answer.Available);
        Assert.Equal(CodeIntelReasons.UnsupportedMode, answer.Reason);
    }

    [Fact]
    public async Task AModeOnlyTheSecondOffers_GoesToTheSecond()
    {
        var a = new FakeProvider("a");
        var b = new FakeProvider("b") { SearchModes = [CodeSearchModes.Literal, CodeSearchModes.Regex] };

        var answer = await Search(new CodeIntelRegistry([a, b]), CodeSearchModes.Regex);

        Assert.Equal("b", answer.Provider);
        Assert.Equal(0, a.Calls);
    }

    [Fact]
    public async Task AnOperationNoProviderImplements_IsUnsupported()
    {
        var a = new FakeProvider("a") { Operations = [CodeIntelOperations.Search] };
        var registry = new CodeIntelRegistry([a]);

        var answer = await registry.RunAsync(_project.Root, CodeIntelOperations.Modules, null,
            p => p.ModulesAsync(_project.Root, new CodeModulesQuery(null, null, []), CancellationToken.None),
            CancellationToken.None);

        Assert.Equal(CodeIntelReasons.Unsupported, answer.Reason);
        Assert.Equal(0, a.Calls);
    }

    [Fact]
    public async Task AProviderWhoseVersionLacksTheOperation_FallsThroughToTheNext()
    {
        var old = new FakeProvider("old")
        {
            Answer = () => new CodeSummaryResponse { Available = false, Reason = CodeIntelReasons.Unsupported, Hint = "update" },
        };
        var next = new FakeProvider("next") { Answer = () => new CodeSummaryResponse { Files = 7 } };

        var answer = await new CodeIntelRegistry([old, next]).RunAsync(_project.Root, CodeIntelOperations.Summary, null,
            p => p.SummaryAsync(_project.Root, new CodeSummaryQuery(null), CancellationToken.None), CancellationToken.None);

        var summary = Assert.IsType<CodeSummaryResponse>(answer);
        Assert.Equal("next", summary.Provider);
        Assert.Equal(7, summary.Files);
    }

    [Fact]
    public async Task OnlyDeclines_ReturnsTheFirstDecline()
    {
        var old = new FakeProvider("old")
        {
            Answer = () => new CodeSummaryResponse { Available = false, Reason = CodeIntelReasons.Unsupported, Hint = "update old" },
        };

        var answer = await new CodeIntelRegistry([old]).RunAsync(_project.Root, CodeIntelOperations.Summary, null,
            p => p.SummaryAsync(_project.Root, new CodeSummaryQuery(null), CancellationToken.None), CancellationToken.None);

        Assert.False(answer.Available);
        Assert.Equal("update old", answer.Hint);
        Assert.Equal("old", answer.Provider);
    }

    [Fact]
    public async Task AnIndexingAnswer_DoesNotFallThrough()
    {
        var a = new FakeProvider("a")
        {
            Answer = () => new CodeSearchResponse { Available = false, Reason = CodeIntelReasons.Indexing },
        };
        var b = new FakeProvider("b");

        var answer = await Search(new CodeIntelRegistry([a, b]));

        Assert.Equal(CodeIntelReasons.Indexing, answer.Reason);
        Assert.Equal(0, b.Calls);
    }

    [Fact]
    public async Task AProbeThatThrowsOrInventsAReason_IsFoldedIntoProviderUnavailable()
    {
        var invented = new FakeProvider("a", new CodeIntelProbe(false, "lci exploded at /home/me/secret", "h"));

        var answer = await Search(new CodeIntelRegistry([invented]));

        Assert.Equal(CodeIntelReasons.ProviderUnavailable, answer.Reason);
    }

    [Fact]
    public async Task Status_ReportsTheChosenProvider_AndEveryProvidersVerdict()
    {
        var down = new FakeProvider("a", CodeIntelProbe.No(CodeIntelReasons.NoProvider, "install a"));
        var up = new FakeProvider("b");

        var status = await new CodeIntelRegistry([down, up]).StatusAsync(_project.Root, start: false, CancellationToken.None);

        Assert.True(status.Available);
        Assert.Equal("b", status.Provider);
        Assert.Equal(CodeIntelOperations.All, status.Operations);
        Assert.Equal(["a", "b"], status.Providers.Select(p => p.Id));
        Assert.False(status.Providers[0].Available);
        Assert.True(status.Providers[1].Available);
    }
}

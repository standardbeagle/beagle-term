using System.Net;
using System.Runtime.InteropServices;
using BeagleTerm.App.Updates;
using Xunit;

namespace BeagleTerm.Tests.Updates;

public class ReleaseListUpdateEngineTests
{
    private const string Linux = "BeagleTerm-linux-x64.tar.gz";

    private static string Release(string tag, bool prerelease = false, bool draft = false, string[]? assets = null, string body = "notes") =>
        $$"""
        {"tag_name":"{{tag}}","name":"BeagleTerm {{tag}}","draft":{{(draft ? "true" : "false")}},"prerelease":{{(prerelease ? "true" : "false")}},
         "assets":[{{string.Join(",", (assets ?? [Linux]).Select(a => $$"""{"name":"{{a}}","size":1234}"""))}}],"body":"{{body}}"}
        """;

    private static string List(params string[] releases) => "[" + string.Join(",", releases) + "]";

    [Theory]
    [InlineData("1.2.0", "1.2.0-beta.1", 1)]
    [InlineData("1.2.0-beta.2", "1.2.0-beta.10", -1)]
    [InlineData("1.2.0-beta.1", "1.2.0-rc.1", -1)]
    [InlineData("1.2.0-beta", "1.2.0-beta.1", -1)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("1.2.0+abc", "1.2.0", 0)]
    [InlineData("2.0.0", "1.99.99", 1)]
    public void SemVer_OrdersAsTheSpecSays(string a, string b, int expected)
    {
        Assert.True(SemVer.TryParse(a, out var va));
        Assert.True(SemVer.TryParse(b, out var vb));
        Assert.Equal(expected, Math.Sign(va.CompareTo(vb)));
    }

    [Theory]
    [InlineData("dev")]
    [InlineData("1.2")]
    [InlineData("1.2.x")]
    [InlineData("1.2.0-")]
    [InlineData("")]
    public void SemVer_RefusesWhatIsNotAVersion(string text) => Assert.False(SemVer.TryParse(text, out _));

    [Fact]
    public void Offers_TheNewestStableReleaseCarryingThisPlatformsArchive()
    {
        var json = List(Release("v1.4.0", assets: ["BeagleTerm-win-Setup.exe"]), Release("v1.3.0", body: "what changed"), Release("v1.2.5"));
        var offer = ReleaseListUpdateEngine.PickOffer(json, "1.2.0", Linux);
        Assert.NotNull(offer);
        Assert.Equal("1.3.0", offer.Version);
        Assert.Equal("what changed", offer.Notes);
        Assert.Equal(1234, offer.SizeBytes);
    }

    [Fact]
    public void AStableInstall_IsNotOfferedAPrerelease()
    {
        var json = List(Release("v1.3.0-beta.1", prerelease: true), Release("v1.2.0"));
        Assert.Null(ReleaseListUpdateEngine.PickOffer(json, "1.2.0", Linux));
    }

    [Fact]
    public void APrereleaseInstall_IsOfferedTheNextBeta_AndTheStableThatFollows()
    {
        var betas = List(Release("v1.2.0-beta.2", prerelease: true), Release("v1.2.0-beta.1", prerelease: true));
        Assert.Equal("1.2.0-beta.2", ReleaseListUpdateEngine.PickOffer(betas, "1.2.0-beta.1", Linux)?.Version);

        var stable = List(Release("v1.2.0"), Release("v1.2.0-beta.2", prerelease: true));
        Assert.Equal("1.2.0", ReleaseListUpdateEngine.PickOffer(stable, "1.2.0-beta.1", Linux)?.Version);
    }

    [Fact]
    public void NothingNewer_DraftsAndUnparsableTags_OfferNothing()
    {
        var json = List(Release("v9.0.0", draft: true), Release("nightly"), Release("v1.2.0"), Release("v1.1.0"));
        Assert.Null(ReleaseListUpdateEngine.PickOffer(json, "1.2.0", Linux));
    }

    [Fact]
    public void NoArchiveForThisPlatform_OrAnUnversionedBuild_OfferNothing()
    {
        var json = List(Release("v2.0.0"));
        Assert.Null(ReleaseListUpdateEngine.PickOffer(json, "1.2.0", null));
        Assert.Null(ReleaseListUpdateEngine.PickOffer(json, "dev", Linux));
        Assert.Null(ReleaseListUpdateEngine.PickOffer("{\"message\":\"rate limited\"}", "1.2.0", Linux));
    }

    [Theory]
    [InlineData(false, Architecture.X64, "BeagleTerm-linux-x64.tar.gz")]
    [InlineData(true, Architecture.Arm64, "BeagleTerm-osx-arm64.tar.gz")]
    [InlineData(true, Architecture.X64, "BeagleTerm-osx-x64.tar.gz")]
    [InlineData(false, Architecture.Arm64, null)]
    public void ArchiveFor_NamesTheReleaseAsset(bool macOS, Architecture arch, string? expected) =>
        Assert.Equal(expected, ReleaseListUpdateEngine.ArchiveFor(macOS, arch));

    [Fact]
    public void IsPackagedInstall_OnlyForAPackageDirectory_NotADevTree()
    {
        var dir = Directory.CreateTempSubdirectory("bt-pkg-").FullName;
        try
        {
            Assert.False(ReleaseListUpdateEngine.IsPackagedInstall(dir, _ => false));
            File.WriteAllText(Path.Combine(dir, "BeagleTerm.SessionServer.dll"), "");
            Assert.True(ReleaseListUpdateEngine.IsPackagedInstall(dir, _ => false));
            Assert.False(ReleaseListUpdateEngine.IsPackagedInstall(dir, p => p.EndsWith(Path.Combine("BeagleTerm.SessionServer", "bin"))));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task CheckAsync_ReadsTheConfiguredList_AndNamesItself()
    {
        var handler = new FakeHandler(List(Release("v1.3.0")));
        var engine = new ReleaseListUpdateEngine(true, "1.2.0", Linux, "https://example.invalid/releases", handler);
        Assert.True(engine.IsInstalled);
        Assert.Equal(ReleaseListUpdateEngine.InstallCommand, engine.ManualUpgradeCommand);

        var offer = await engine.CheckAsync(CancellationToken.None);

        Assert.Equal("1.3.0", offer?.Version);
        Assert.Equal("https://example.invalid/releases", handler.Uri?.ToString());
        Assert.Contains("BeagleTerm-update-check", handler.UserAgent);
    }

    [Fact]
    public async Task CheckAsync_AFailedRequestThrows_SoTheServiceRecordsAnError()
    {
        var engine = new ReleaseListUpdateEngine(true, "1.2.0", Linux, "https://example.invalid/", new FakeHandler("", HttpStatusCode.Forbidden));
        await Assert.ThrowsAsync<HttpRequestException>(() => engine.CheckAsync(CancellationToken.None));
    }

    [Fact]
    public void NotInstalled_WhenTheVersionOrPlatformIsUnknown()
    {
        Assert.False(new ReleaseListUpdateEngine(true, "dev", Linux, handler: new FakeHandler("[]")).IsInstalled);
        Assert.False(new ReleaseListUpdateEngine(true, "1.2.0", null, handler: new FakeHandler("[]")).IsInstalled);
        Assert.False(new ReleaseListUpdateEngine(false, "1.2.0", Linux, handler: new FakeHandler("[]")).IsInstalled);
    }

    [Fact]
    public async Task TheService_ReportsTheReleaseAndTheCommand_ButNeverDownloads()
    {
        var engine = new ReleaseListUpdateEngine(true, "1.2.0", Linux, "https://example.invalid/", new FakeHandler(List(Release("v1.3.0"))));
        using var service = new UpdateService(engine, () => throw new InvalidOperationException("must not stop the daemon"));
        Assert.Equal(ReleaseListUpdateEngine.InstallCommand, service.State.ManualUpgradeCommand);

        await service.CheckAsync();
        Assert.Equal(UpdatePhase.Available, service.State.Phase);
        Assert.Equal("1.3.0", service.State.AvailableVersion);

        await service.DownloadAsync();
        Assert.Equal(UpdatePhase.Available, service.State.Phase);
        Assert.Null(service.State.Error);
        Assert.False(service.Apply());
    }

    private sealed class FakeHandler(string body, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public Uri? Uri { get; private set; }
        public string UserAgent { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            UserAgent = request.Headers.UserAgent.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }
}

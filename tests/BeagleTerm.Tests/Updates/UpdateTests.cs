using System.Security.Cryptography;
using System.Text;
using BeagleTerm.App.Updates;
using Microsoft.Extensions.Time.Testing;
using Velopack.Sources;
using Xunit;
using BeagleTerm.Tests.Helpers;

namespace BeagleTerm.Tests.Updates;

public class UpdateFeedVerifierTests
{
    private static (UpdateFeedVerifier verifier, ECDsa key) NewKey()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (new UpdateFeedVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())), key);
    }

    private static string Sign(ECDsa key, byte[] data) =>
        Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256));

    [Fact]
    public void AcceptsTheFeedItWasSignedFor_AndNothingElse()
    {
        var (v, key) = NewKey();
        var feed = Encoding.UTF8.GetBytes("{\"Assets\":[]}");
        var sig = Sign(key, feed);

        Assert.True(v.Verify(feed, sig));
        Assert.False(v.Verify(Encoding.UTF8.GetBytes("{\"Assets\":[1]}"), sig));
    }

    [Fact]
    public void RejectsAFeedSignedByAnotherKey()
    {
        var (v, _) = NewKey();
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var feed = new byte[] { 1, 2, 3 };
        Assert.False(v.Verify(feed, Sign(other, feed)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!!")]
    [InlineData("AAAA")]
    public void MalformedSignaturesAreRejectedNotThrown(string sig)
    {
        var (v, _) = NewKey();
        Assert.False(v.Verify(new byte[] { 1 }, sig));
    }

    [Fact]
    public void TheShippedPublicKeyParses() => _ = new UpdateFeedVerifier();
}

public class SignedFeedDownloaderTests
{
    private sealed class FakeInner : IFileDownloader
    {
        public Dictionary<string, byte[]> Files = new();
        public List<string> Requested = new();
        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        { Requested.Add(url); return Task.FromResult(Files[url]); }
        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30)
        { Requested.Add(url); return Task.FromResult(Encoding.UTF8.GetString(Files[url])); }
        public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers = null,
            double timeout = 30, CancellationToken cancelToken = default)
        { Requested.Add(url); return Task.CompletedTask; }
    }

    private const string Feed = "https://example.test/dl/releases.win.json";

    private static (SignedFeedDownloader d, FakeInner inner, ECDsa key) Make()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var inner = new FakeInner();
        var d = new SignedFeedDownloader(inner, new UpdateFeedVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        return (d, inner, key);
    }

    [Theory]
    [InlineData("https://x/y/releases.win.json", true)]
    [InlineData("https://x/y/releases.beta-win.json?cb=1", true)]
    [InlineData("https://x/y/BeagleTerm-1.0.0-full.nupkg", false)]
    [InlineData("https://x/y/RELEASES", false)]
    public void RecognisesTheFeed(string url, bool isFeed) => Assert.Equal(isFeed, SignedFeedDownloader.IsFeed(url));

    [Fact]
    public async Task ReturnsAVerifiedFeed()
    {
        var (d, inner, key) = Make();
        var body = Encoding.UTF8.GetBytes("{\"Assets\":[]}");
        inner.Files[Feed] = body;
        inner.Files[Feed + ".sig"] = Encoding.UTF8.GetBytes(Convert.ToBase64String(key.SignData(body, HashAlgorithmName.SHA256)));

        Assert.Equal("{\"Assets\":[]}", await d.DownloadString(Feed));
    }

    [Fact]
    public async Task RefusesAFeedWhoseSignatureDoesNotVerify()
    {
        var (d, inner, _) = Make();
        inner.Files[Feed] = Encoding.UTF8.GetBytes("{\"Assets\":[]}");
        inner.Files[Feed + ".sig"] = Encoding.UTF8.GetBytes(Convert.ToBase64String(new byte[64]));

        await Assert.ThrowsAsync<InvalidOperationException>(() => d.DownloadString(Feed));
    }

    [Fact]
    public async Task RefusesAFeedWithNoSignature()
    {
        var (d, inner, _) = Make();
        inner.Files[Feed] = Encoding.UTF8.GetBytes("{}");
        // .sig is absent: the inner downloader throws, so the feed is never returned.
        await Assert.ThrowsAnyAsync<Exception>(() => d.DownloadString(Feed));
    }

    [Fact]
    public async Task RefusesPlainHttp()
    {
        var (d, _, _) = Make();
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.DownloadString("http://example.test/releases.win.json"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => d.DownloadFile("http://example.test/a.nupkg", "x", _ => { }));
    }

    [Fact]
    public async Task PackagesPassThroughWithoutASignatureLookup()
    {
        var (d, inner, _) = Make();
        await d.DownloadFile("https://example.test/dl/BeagleTerm-1.0.0-full.nupkg", "x", _ => { });
        Assert.DoesNotContain(inner.Requested, u => u.EndsWith(".sig"));
    }
}

public class UpdateServiceTests
{
    private sealed class FakeEngine : IUpdateEngine
    {
        public bool IsInstalled { get; set; } = true;
        public string CurrentVersion => "1.0.0";
        public UpdateOffer? Offer;
        public Exception? CheckFails, DownloadFails;
        public List<string> Calls = new();
        public Task<UpdateOffer?> CheckAsync(CancellationToken ct)
        {
            Calls.Add("check");
            return CheckFails is null ? Task.FromResult(Offer) : Task.FromException<UpdateOffer?>(CheckFails);
        }
        public Task DownloadAsync(UpdateOffer offer, Action<int> progress, CancellationToken ct)
        {
            Calls.Add("download"); progress(50);
            return DownloadFails is null ? Task.CompletedTask : Task.FromException(DownloadFails);
        }
        public void ApplyAndRestart(UpdateOffer offer) => Calls.Add("apply");
    }

    private static readonly UpdateOffer Offer2 = new("2.0.0", "notes", 1234, new object());

    private static (UpdateService s, FakeEngine e) Make(FakeEngine? e = null, FakeTimeProvider? t = null)
    {
        e ??= new FakeEngine();
        var s = new UpdateService(e, () => e.Calls.Add("stop-daemon"), t ?? new FakeTimeProvider());
        return (s, e);
    }

    [Fact]
    public void ADevBuildOrPortableCopyIsDisabled_AndNeverChecks()
    {
        var (s, e) = Make(new FakeEngine { IsInstalled = false });
        Assert.Equal(UpdatePhase.Disabled, s.State.Phase);
        s.CheckAsync().GetAwaiter().GetResult();
        Assert.Empty(e.Calls);
    }

    [Fact]
    public async Task ANewerReleaseBecomesAvailable_NothingIsDownloadedYet()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2 });
        await s.CheckAsync();
        Assert.Equal(UpdatePhase.Available, s.State.Phase);
        Assert.Equal("2.0.0", s.State.AvailableVersion);
        Assert.Equal(["check"], e.Calls);
    }

    [Fact]
    public async Task NoNewerRelease_IsIdle()
    {
        var (s, _) = Make();
        await s.CheckAsync();
        Assert.Equal(UpdatePhase.Idle, s.State.Phase);
        Assert.NotNull(s.State.LastCheckedAt);
    }

    [Fact]
    public async Task AFailedCheckIsRecordedWithoutInternals_AndTheNextOneRecovers()
    {
        var e = new FakeEngine { CheckFails = new HttpRequestException("secret host detail") };
        var (s, _) = Make(e);
        await s.CheckAsync();
        Assert.Equal(UpdatePhase.Error, s.State.Phase);
        Assert.DoesNotContain("secret", s.State.Error);

        e.CheckFails = null; e.Offer = Offer2;
        await s.CheckAsync();
        Assert.Equal(UpdatePhase.Available, s.State.Phase);
    }

    [Fact]
    public async Task ApplyStopsTheDaemonBeforeSwapping_AndOnlyOnceDownloaded()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2 });
        await s.CheckAsync();
        Assert.False(s.Apply());                       // not downloaded yet
        Assert.DoesNotContain("apply", e.Calls);

        await s.DownloadAsync();
        Assert.Equal(UpdatePhase.Ready, s.State.Phase);
        Assert.True(s.Apply());
        Assert.Equal(["check", "download", "stop-daemon", "apply"], e.Calls);
    }

    [Fact]
    public async Task AFailedDownloadReturnsToAvailableSoItCanBeRetried()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2, DownloadFails = new IOException("disk") });
        await s.CheckAsync();
        await s.DownloadAsync();
        Assert.Equal(UpdatePhase.Available, s.State.Phase);
        Assert.NotNull(s.State.Error);

        e.DownloadFails = null;
        await s.DownloadAsync();
        Assert.Equal(UpdatePhase.Ready, s.State.Phase);
    }

    [Fact]
    public async Task ADownloadedUpdateIsNotReplacedByAnotherCheck()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2 });
        await s.CheckAsync();
        await s.DownloadAsync();
        await s.CheckAsync();
        Assert.Equal(UpdatePhase.Ready, s.State.Phase);
        Assert.Single(e.Calls, c => c == "check");
    }

    [Fact]
    public async Task ChecksOnASchedule_NotOnlyAtStartup()
    {
        var time = new FakeTimeProvider();
        var (s, e) = Make(t: time);
        s.Start();
        time.Advance(UpdateService.StartupDelay + TimeSpan.FromSeconds(1));
        await WaitFor(() => e.Calls.Count == 1);
        time.Advance(UpdateService.CheckInterval);
        await WaitFor(() => e.Calls.Count == 2);
    }

    private static async Task WaitFor(Func<bool> done)
    {
        using var cts = TestTimeouts.HangToken();
        while (!done()) await Task.Delay(10, cts.Token);
    }
}

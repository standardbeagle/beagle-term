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

/// <summary>
/// The default source reads the releases repository through Velopack's GithubSource. GitHub's
/// <c>releases/latest</c> skips prereleases, and every beta is published as one, so the old
/// <c>latest/download/</c> base could never serve <c>releases.beta-win.json</c>.
/// </summary>
public class ReleasesRepoSourceTests
{
    private sealed class FakeGitHub : IFileDownloader
    {
        public Dictionary<string, byte[]> Files = new();
        public List<string> Requested = new();
        private byte[] Get(string url)
        {
            Requested.Add(url);
            return Files.TryGetValue(url, out var b) ? b : throw new HttpRequestException("404 " + url);
        }
        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30) => Task.FromResult(Get(url));
        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) => Task.FromResult(Encoding.UTF8.GetString(Get(url)));
        public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers = null,
            double timeout = 30, CancellationToken cancelToken = default) { Requested.Add(url); return Task.CompletedTask; }
    }

    private const string Repo = "https://github.com/standardbeagle/beagle-term-releases";
    private const string Dl = Repo + "/releases/download/";

    private static string FeedJson(string version) =>
        "{\"Assets\":[{\"PackageId\":\"BeagleTerm\",\"Version\":\"" + version + "\",\"Type\":\"Full\",\"FileName\":\"BeagleTerm-" + version +
        "-full.nupkg\",\"SHA1\":\"00\",\"SHA256\":\"00\",\"Size\":1}]}";

    private static string Release(string tag, bool pre, string published, string feedName) =>
        "{\"name\":\"" + tag + "\",\"prerelease\":" + (pre ? "true" : "false") + ",\"published_at\":\"" + published + "\",\"assets\":[" +
        "{\"name\":\"" + feedName + "\",\"browser_download_url\":\"" + Dl + tag + "/" + feedName + "\",\"url\":\"https://api.github.com/x/1\"}," +
        "{\"name\":\"" + feedName + ".sig\",\"browser_download_url\":\"" + Dl + tag + "/" + feedName + ".sig\",\"url\":\"https://api.github.com/x/2\"}]}";

    /// <summary>A repository with a stable v1.2.0 and a NEWER beta v1.3.0-beta.1, both signed.</summary>
    private static (IUpdateSource source, FakeGitHub gh) Make(bool signBeta = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var gh = new FakeGitHub();
        void Put(string tag, string feedName, string version, bool sign)
        {
            var body = Encoding.UTF8.GetBytes(FeedJson(version));
            gh.Files[Dl + tag + "/" + feedName] = body;
            var sig = sign ? key.SignData(body, HashAlgorithmName.SHA256) : new byte[64];
            gh.Files[Dl + tag + "/" + feedName + ".sig"] = Encoding.UTF8.GetBytes(Convert.ToBase64String(sig));
        }
        Put("v1.2.0", "releases.win.json", "1.2.0", sign: true);
        Put("v1.3.0-beta.1", "releases.beta-win.json", "1.3.0-beta.1", sign: signBeta);
        gh.Files["https://api.github.com/repos/standardbeagle/beagle-term-releases/releases?per_page=10&page=1"] = Encoding.UTF8.GetBytes(
            "[" + Release("v1.3.0-beta.1", true, "2027-01-02T00:00:00Z", "releases.beta-win.json") + "," +
                  Release("v1.2.0", false, "2027-01-01T00:00:00Z", "releases.win.json") + "]");
        var signed = new SignedFeedDownloader(gh, new UpdateFeedVerifier(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())));
        return (new GithubSource(Repo, accessToken: null, prerelease: true, signed), gh);
    }

    [Fact]
    public async Task ABetaInstall_FindsTheBetaFeed_InAPrerelease()
    {
        var (source, gh) = Make();
        var feed = await source.GetReleaseFeed(new Velopack.Logging.NullVelopackLogger(), null, "beta-win");
        Assert.Equal("1.3.0-beta.1", Assert.Single(feed.Assets).Version.ToString());
        Assert.Contains(Dl + "v1.3.0-beta.1/releases.beta-win.json.sig", gh.Requested);
    }

    [Fact]
    public async Task AStableInstall_IgnoresTheNewerBeta()
    {
        var (source, _) = Make();
        var feed = await source.GetReleaseFeed(new Velopack.Logging.NullVelopackLogger(), null, "win");
        Assert.Equal("1.2.0", Assert.Single(feed.Assets).Version.ToString());
    }

    [Fact]
    public async Task AFeedFoundThroughTheReleaseList_IsStillSignatureChecked()
    {
        var (source, _) = Make(signBeta: false);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.GetReleaseFeed(new Velopack.Logging.NullVelopackLogger(), null, "beta-win"));
    }

    [Fact]
    public void TheDefaultSourceIsTheReleasesRepository_WithPrereleases_AndAnOverrideIsAFixedDirectory()
    {
        var gh = Assert.IsType<GithubSource>(VelopackUpdateEngine.CreateSource(null));
        Assert.True(gh.Prerelease);
        Assert.Equal(new Uri(UpdateTrust.ReleasesRepoUrl), gh.RepoUri);
        Assert.IsType<SimpleWebSource>(VelopackUpdateEngine.CreateSource("https://example.test/feed/"));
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
        public bool ServerHoldsInstall;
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
        var s = new UpdateService(e, () => e.ServerHoldsInstall, (v, ends) => { Assert.Equal("2.0.0", v); e.Calls.Add(ends ? "stop-daemon" : "keep-daemon"); }, t ?? new FakeTimeProvider());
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
    public async Task WhatStoodInTheWayIsPassedOn_ForTheCheckAndForTheDownload()
    {
        // Wrapped, as a library may do it.
        var refused = new InvalidOperationException("internals", new BeagleTerm.Networking.OutboundRequestException(
            HttpRequestError.ProxyTunnelError, "internals", "The proxy p:1 refused.", null, null));
        var (s, e) = Make(new FakeEngine { CheckFails = refused, DownloadFails = refused });
        await s.CheckAsync();
        Assert.Equal("Couldn't check for updates. The proxy p:1 refused.", s.State.Error);

        e.CheckFails = null; e.Offer = Offer2;
        await s.CheckAsync();
        await s.DownloadAsync();
        Assert.Equal("The download failed. The proxy p:1 refused.", s.State.Error);
    }

    [Fact]
    public async Task ARequestThatRanOutOfTime_IsAFailedCheck_NotAnEndlessOne()
    {
        var (s, _) = Make(new FakeEngine { CheckFails = new TaskCanceledException("timeout", new TimeoutException()) });
        await s.CheckAsync();
        Assert.Equal(UpdatePhase.Error, s.State.Phase);
    }

    [Fact]
    public async Task ApplyLeavesAServerThatRunsFromItsOwnCopyRunning()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2 });
        await s.CheckAsync();
        await s.DownloadAsync();
        Assert.False(s.State.EndsSessions);
        Assert.True(s.Apply(sessionsMayEnd: false));
        Assert.Equal(["check", "download", "keep-daemon", "apply"], e.Calls);
    }

    /// <summary>A server that came to run from the install after the user was told that nothing ends: they are asked again.</summary>
    [Fact]
    public async Task SessionsEndOnlyAfterTheUserWasToldThatTheyDo()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2 });
        await s.CheckAsync();
        await s.DownloadAsync();
        e.ServerHoldsInstall = true;

        Assert.False(s.Apply(sessionsMayEnd: false));
        Assert.True(s.State is { Phase: UpdatePhase.Ready, EndsSessions: true });
        Assert.False(s.Apply(sessionsMayEnd: false)); // the second click of a double click
        Assert.Equal(["check", "download"], e.Calls);

        Assert.True(s.Apply(sessionsMayEnd: true));
        Assert.Equal(["check", "download", "stop-daemon", "apply"], e.Calls);
    }

    [Fact]
    public async Task APressWhileTheUpdateGoesInDoesNothing()
    {
        var e = new FakeEngine { Offer = Offer2 };
        UpdateService s = null!;
        s = new UpdateService(e, () => false, (_, _) => { e.Calls.Add("before"); Assert.False(s.Apply(sessionsMayEnd: true)); }, new FakeTimeProvider());
        await s.CheckAsync();
        await s.DownloadAsync();
        Assert.True(s.Apply(sessionsMayEnd: false));
        Assert.Equal(["check", "download", "before", "apply"], e.Calls);
    }

    [Fact]
    public void AnUpdateThatDidNotGoInIsSaidOnce_AndOneThatDidIsNot()
    {
        using var dir = TestTempDir.Create("update-attempt");
        var path = Path.Combine(dir.Path, "state", UpdateAttempt.FileName);
        Assert.Null(UpdateAttempt.Take(path, "1.0.0", _ => { }));
        UpdateAttempt.Record(path, "2.0.0", _ => { });
        Assert.Equal("2.0.0", UpdateAttempt.Take(path, "1.0.0", _ => { }));
        Assert.Null(UpdateAttempt.Take(path, "1.0.0", _ => { }));
        UpdateAttempt.Record(path, "2.0.0", _ => { });
        Assert.Null(UpdateAttempt.Take(path, "2.0.0", _ => { }));
        Assert.Equal("2.0.0", new UpdateService(new FakeEngine(), () => false, (_, _) => { }, notInstalled: "2.0.0").State.NotInstalled);
    }

    [Fact]
    public async Task ApplyStopsAServerThatHoldsTheInstallBeforeSwapping_AndOnlyOnceDownloaded()
    {
        var (s, e) = Make(new FakeEngine { Offer = Offer2, ServerHoldsInstall = true });
        await s.CheckAsync();
        Assert.False(s.Apply(sessionsMayEnd: true));   // not downloaded yet
        Assert.DoesNotContain("apply", e.Calls);

        await s.DownloadAsync();
        Assert.True(s.State is { Phase: UpdatePhase.Ready, EndsSessions: true });
        Assert.True(s.Apply(sessionsMayEnd: true));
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

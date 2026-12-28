using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.App.Updates;
using BeagleTerm.Networking;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Networking;

/// <summary>
/// BeagleTerm's own requests on a company network: which proxy may be offered the user's sign-in, and what is said when one
/// is in the way (docs/design/windows-local-persistence.md §7.4).
/// </summary>
public class SystemProxyTests
{
    private const string Feed = "https://updates.example/releases";

    private static ConfiguredProxy Configured(string? variable = null, WindowsProxySettings? windows = null, string? script = null) =>
        new(name => name == "https_proxy" ? variable : null, () => windows, (_, _) => script);

    [Theory]
    [InlineData("proxy.corp:8080", "proxy.corp:8080")]
    [InlineData("http://Proxy.Corp:8080/", "proxy.corp:8080")]
    [InlineData("http://user:p;w=1 @proxy.corp:8080", "proxy.corp:8080")]
    [InlineData("http=a.corp:80;https=b.corp:8443", "a.corp:80,b.corp:8443")]
    [InlineData("https=http://b.corp:3128", "b.corp:3128")]
    [InlineData("proxy.corp", "proxy.corp:80")]
    [InlineData("", "")]
    public void Addresses_AreHostAndPortOnly(string text, string expected) =>
        Assert.Equal(expected, string.Join(",", ConfiguredProxy.AddressesIn(text)));

    [Fact]
    public void AProxyIsNamed_ByAVariable_TheTypedAddress_OrTheNamedScript_AndByNothingElse()
    {
        var proxy = new Uri("http://proxy.corp:8080");
        var to = new Uri(Feed);
        Assert.Equal(ProxyVouch.Yes, Configured(variable: "http://proxy.corp:8080").Vouch(proxy, to));
        Assert.Equal(ProxyVouch.Yes, Configured(windows: new("proxy.corp:8080", null)).Vouch(proxy, to));
        Assert.Equal(ProxyVouch.Yes, Configured(windows: new(null, "https://pac.corp/p.pac"), script: "proxy.corp:8080").Vouch(proxy, to));

        // Anyone on the network can answer for these, so what the script says proves nothing.
        Assert.Equal(ProxyVouch.ScriptNotSecure, Configured(windows: new(null, "http://pac.corp/p.pac"), script: "proxy.corp:8080").Vouch(proxy, to));
        Assert.Equal(ProxyVouch.ScriptNotSecure, Configured(windows: new(null, "file://pac.corp/p.pac"), script: "proxy.corp:8080").Vouch(proxy, to));

        // Found on the network: Windows says to use it, but no setting on this computer does.
        Assert.Equal(ProxyVouch.No, Configured(windows: new(null, null), script: "proxy.corp:8080").Vouch(proxy, to));
        Assert.Equal(ProxyVouch.No, Configured(windows: new("other.corp:8080", null)).Vouch(proxy, to));
        Assert.Equal(ProxyVouch.No, Configured(windows: new("proxy.corp:3128", null)).Vouch(proxy, to));
        Assert.Equal(ProxyVouch.No, Configured(windows: new(null, "https://pac.corp/p.pac"), script: "other.corp:8080").Vouch(proxy, to));
    }

    [Fact]
    public async Task AProxyTheNetworkOffered_GetsNoSignIn_AndTheUserIsToldWhy()
    {
        using var proxy = new FakeProxy("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Negotiate\r\nProxy-Authenticate: NTLM\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(), proxy);

        Assert.Contains($"127.0.0.1:{proxy.Port} asked for a sign-in (407)", failure.Reason);
        Assert.Contains("did not send it", failure.Reason);
        Assert.NotEmpty(proxy.Requests);
        Assert.DoesNotContain(proxy.Requests, r => r.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AProxyOnlyAnUnprotectedScriptNames_GetsNoSignIn_AndTheUserIsToldWhatToChange()
    {
        using var proxy = new FakeProxy("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: NTLM\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(windows: new(null, "http://pac.corp/p.pac"), script: $"127.0.0.1:{proxy.Port}"), proxy);

        Assert.Contains("not fetched over https", failure.Reason);
        Assert.DoesNotContain(proxy.Requests, r => r.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AProxyThatCannotReachTheServer_IsNotSaidToRefuseIt()
    {
        using var proxy = new FakeProxy("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(), proxy);
        Assert.Contains($"The proxy 127.0.0.1:{proxy.Port} could not reach updates.example (502)", failure.Reason);
        Assert.DoesNotContain("refused", failure.Reason);
    }

    [Fact]
    public async Task AProxyThatWantsANameAndPassword_IsNeverGivenThem()
    {
        using var proxy = new FakeProxy("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"x\"\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(variable: $"127.0.0.1:{proxy.Port}"), proxy);

        Assert.Contains("asked for a user name and password (407)", failure.Reason);
        Assert.DoesNotContain(proxy.Requests, r => r.Contains("Proxy-Authorization", StringComparison.OrdinalIgnoreCase));
    }

    [SkippableFact]
    public async Task TheConfiguredProxy_IsOfferedTheSignedInUser()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "the signed-in Windows account");
        using var proxy = new FakeProxy("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: NTLM\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(variable: $"127.0.0.1:{proxy.Port}"), proxy);

        Assert.Contains(proxy.Requests, r => r.Contains("Proxy-Authorization: NTLM ", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("did not accept your Windows account (407)", failure.Reason);
    }

    [Fact]
    public async Task AProxyThatRefusesTheServer_IsNamedWithTheServer()
    {
        using var proxy = new FakeProxy("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(), proxy);
        Assert.Contains($"The proxy 127.0.0.1:{proxy.Port} refused the connection to updates.example (403)", failure.Reason);
    }

    [Fact]
    public async Task AnAnswerThatIsNotSuccess_IsAFailure()
    {
        using var proxy = new FakeProxy("HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(), proxy, "http://updates.example/releases");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failure.StatusCode);
        Assert.Contains("updates.example answered 503", failure.Reason);
    }

    [Fact]
    public async Task APasswordInTheProxysAddress_IsNeitherSaidNorLogged()
    {
        using var proxy = new FakeProxy("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
        var failure = await Refused(Configured(), proxy, address: $"http://bob:hunter2@127.0.0.1:{proxy.Port}");
        Assert.DoesNotContain("hunter2", $"{failure.Reason} {failure}");
        Assert.DoesNotContain("bob", $"{failure.Reason} {failure}");
    }

    [Theory]
    [InlineData(HttpRequestError.NameResolutionError, "proxy.corp:8080", "The proxy proxy.corp:8080 was not found")]
    [InlineData(HttpRequestError.NameResolutionError, null, "The name updates.example was not found")]
    [InlineData(HttpRequestError.ConnectionError, "proxy.corp:8080", "The proxy proxy.corp:8080 did not connect to updates.example")]
    [InlineData(HttpRequestError.ConnectionError, null, "updates.example did not answer")]
    [InlineData(HttpRequestError.SecureConnectionError, null, "Check this computer's date and time")]
    public void EachFailure_HasItsOwnWords(HttpRequestError error, string? proxy, string expected) =>
        Assert.Contains(expected, OutboundFailure.Explain(new("updates.example", proxy, error, null, null, ProxySignIn.NotPossible, Online: true)));

    [Fact]
    public void AnInspectingNetwork_IsNamedByWhoSigned_EvenWhenTheAdaptersSayOffline() =>
        Assert.Contains("signed by \"Corp Inspection CA\"", OutboundFailure.Explain(
            new("updates.example", null, HttpRequestError.SecureConnectionError, null, "Corp Inspection CA", ProxySignIn.NotPossible, Online: false)));

    [Fact]
    public void Offline_IsSaidAsOffline() =>
        Assert.StartsWith("This computer is offline.", OutboundFailure.Explain(
            new("updates.example", null, HttpRequestError.NameResolutionError, null, null, ProxySignIn.NotPossible, Online: false)));

    [Fact]
    public async Task VelopacksDownloader_AsksOnce_AndPassesTheReasonOn()
    {
        using var proxy = new FakeProxy("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
        var downloader = new SystemProxyDownloader(() => new SystemProxyHandler(Configured(), new WebProxy(proxy.Address)));
        var ex = await Record.ExceptionAsync(() => downloader.DownloadString(Feed + "/Feed.json", null, 30)).WaitAsync(TestTimeouts.Hang);
        Assert.IsType<OutboundRequestException>(ex);
        Assert.Single(proxy.Requests);
    }

    private static async Task<OutboundRequestException> Refused(ConfiguredProxy configured, FakeProxy proxy, string url = Feed, string? address = null)
    {
        using var client = new HttpClient(new SystemProxyHandler(configured, new WebProxy(address ?? proxy.Address)));
        return await Assert.ThrowsAsync<OutboundRequestException>(() => client.GetAsync(url)).WaitAsync(TestTimeouts.Hang);
    }

    /// <summary>A proxy that gives every request the same answer and keeps what it was sent.</summary>
    private sealed class FakeProxy : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _requests = new();
        private readonly byte[] _answer;

        public FakeProxy(string answer)
        {
            _answer = Encoding.ASCII.GetBytes(answer);
            _listener.Start();
            _ = AcceptAsync();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string Address => $"http://127.0.0.1:{Port}";
        public IReadOnlyCollection<string> Requests => _requests;

        private async Task AcceptAsync()
        {
            try
            {
                while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var text = "";
                while (await stream.ReadAsync(buffer, _stop.Token) is > 0 and var n)
                {
                    text += Encoding.ASCII.GetString(buffer, 0, n);
                    for (int end; (end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal)) >= 0; text = text[(end + 4)..])
                    {
                        _requests.Enqueue(text[..end]);
                        await stream.WriteAsync(_answer, _stop.Token);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        public void Dispose() { _stop.Cancel(); _listener.Stop(); }
    }
}

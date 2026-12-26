using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace BeagleTerm.Networking;

/// <summary>
/// A request of BeagleTerm's own that did not get through, with <see cref="Reason"/>: what stopped it and what to do, in words
/// for the user. The message is for the log.
/// </summary>
internal sealed class OutboundRequestException(HttpRequestError error, string message, string reason, HttpStatusCode? status, Exception? inner)
    : HttpRequestException(error, message, inner, status)
{
    public string Reason { get; } = reason;
}

/// <summary>
/// The one HTTP handler for a request BeagleTerm makes for itself (updates) on a network we know nothing about. It goes through
/// the proxy the system is configured with, signs in to that proxy as the signed-in user when it asks, and says why when a
/// request fails.
/// <para>
/// The sign-in goes to a proxy <see cref="ConfiguredProxy"/> vouches for and to nothing else. It is set as the handler's proxy
/// credentials, which .NET uses only for a proxy's own challenge; <see cref="HttpClientHandler.Credentials"/> stays unset, so a
/// server that asks gets nothing. It is only ever the Windows or Kerberos kind, never a user name and password.
/// </para>
/// <para>
/// Any answer but success is thrown, with its status, since the callers here want a file or nothing.
/// </para>
/// </summary>
internal sealed class SystemProxyHandler : HttpClientHandler
{
    private readonly ConfiguredProxy _configured;
    private readonly SignIn _signIn;
    private volatile HttpRequestMessage? _current;
    private volatile string? _untrustedIssuer;

    public SystemProxyHandler() : this(new ConfiguredProxy(), null) { }

    /// <param name="proxy">Tests: the proxy to use in place of the system's.</param>
    internal SystemProxyHandler(ConfiguredProxy configured, IWebProxy? proxy)
    {
        _configured = configured;
        _signIn = new SignIn(this);
        if (proxy is not null) Proxy = proxy;
        DefaultProxyCredentials = _signIn;
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        MaxAutomaticRedirections = 10;
        // The same answer .NET gives without a callback; it is here to learn who signed a refused certificate.
        ServerCertificateCustomValidationCallback = (_, cert, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            _untrustedIssuer = IsUntrusted(chain, errors) ? Issuer(cert) : null;
            return false;
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        _current = request;
        _untrustedIssuer = null;
        _signIn.Forget();
        HttpResponseMessage response;
        try
        {
            response = await base.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
        {
            throw Explained(request.RequestUri!, ex.HttpRequestError, ex.StatusCode, ex);
        }
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw Explained(request.RequestUri!, HttpRequestError.Unknown, response.StatusCode, null);
    }

    // A redirect rewrites the request's own address, so `target` is where it had got to.
    private OutboundRequestException Explained(Uri target, HttpRequestError error, HttpStatusCode? status, Exception? inner)
    {
        var proxy = _signIn.AskedFor(target) ?? ProxyFor(target);
        var address = proxy is null ? null : ConfiguredProxy.Address(proxy);
        var reason = OutboundFailure.Explain(new OutboundFailure(
            target.Host, address, error, status, _untrustedIssuer, _signIn.Outcome,
            Online: NetworkInterface.GetIsNetworkAvailable()));
        // .NET's own text can hold the proxy's whole URL, with a password in it, so neither it nor the exception is passed on.
        return new OutboundRequestException(error,
            $"{target.Host} through {address ?? "no proxy"}: {error}{(status is { } s ? $" {(int)s}" : "")}, proxy sign-in {_signIn.Outcome}",
            reason, status, inner is null ? null : Cause(inner));
    }

    /// <summary>What lies under .NET's own exception (a socket error, a TLS failure), for a log; those never saw the proxy's URL.</summary>
    private static Exception? Cause(Exception ex)
    {
        while (ex is HttpRequestException { InnerException: { } next }) ex = next;
        return ex is HttpRequestException ? null : ex;
    }

    private Uri? ProxyFor(Uri target)
    {
        try
        {
            var proxy = Proxy ?? HttpClient.DefaultProxy;
            return proxy.IsBypassed(target) ? null : proxy.GetProxy(target);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    private static bool IsUntrusted(X509Chain? chain, SslPolicyErrors errors) =>
        errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) && chain is not null
        && chain.ChainStatus.Any(s => (s.Status & (X509ChainStatusFlags.UntrustedRoot | X509ChainStatusFlags.PartialChain)) != 0);

    /// <summary>The issuer's name, which the network chose: one short line of printable text.</summary>
    private static string Issuer(X509Certificate2? cert)
    {
        var name = cert?.GetNameInfo(X509NameType.SimpleName, forIssuer: true) ?? "";
        name = new string(name.Where(c => !char.IsControl(c) && char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        return name.Length > 60 ? name[..60] + "…" : name;
    }

    /// <summary>The signed-in user's credentials, for a proxy that asked and that the configuration names.</summary>
    private sealed class SignIn(SystemProxyHandler owner) : ICredentials
    {
        private volatile int _outcome;
        private volatile Tuple<Uri, string?>? _asked;

        public ProxySignIn Outcome => (ProxySignIn)_outcome;
        /// <summary>
        /// The proxy that asked on the way to <paramref name="target"/>'s host; looking it up again after the failure may name another.
        /// Null when it asked for an earlier host only: a redirect can lead past that proxy.
        /// </summary>
        public Uri? AskedFor(Uri target) => _asked is { } a && a.Item2 == target.Authority ? a.Item1 : null;
        public void Forget() { _asked = null; _outcome = (int)ProxySignIn.NotPossible; }

        // .NET asks once per scheme the proxy offers, strongest first.
        public NetworkCredential? GetCredential(Uri uri, string authType)
        {
            if (!authType.Equals("Negotiate", StringComparison.OrdinalIgnoreCase)
                && !authType.Equals("NTLM", StringComparison.OrdinalIgnoreCase)
                && !authType.Equals("Kerberos", StringComparison.OrdinalIgnoreCase)) return null;
            var vouch = owner._configured.Vouch(uri, owner._current?.RequestUri);
            _asked = Tuple.Create(uri, owner._current?.RequestUri?.Authority);
            _outcome = (int)(vouch switch
            {
                ProxyVouch.Yes => ProxySignIn.Offered,
                ProxyVouch.ScriptNotSecure => ProxySignIn.ScriptNotSecure,
                _ => ProxySignIn.NotConfigured,
            });
            return vouch == ProxyVouch.Yes ? CredentialCache.DefaultNetworkCredentials : null;
        }
    }
}

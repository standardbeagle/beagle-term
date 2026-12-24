using System.Net;

namespace BeagleTerm.Networking;

internal enum ProxySignIn
{
    /// <summary>The proxy did not ask, or asked only for a user name and password.</summary>
    NotPossible,
    /// <summary>The signed-in user's credentials were given to it.</summary>
    Offered,
    /// <summary>It asked, but its address did not come from this computer's configuration, so it got nothing.</summary>
    NotConfigured,
    /// <summary>It asked, but only a setup script fetched without encryption names it, so it got nothing.</summary>
    ScriptNotSecure,
}

/// <summary>What is known about a request that did not get through, and the words for it.</summary>
/// <param name="Host">The server the request was for.</param>
/// <param name="Proxy">Host and port of the proxy in between, never anything else of its URL; null without one.</param>
/// <param name="UntrustedIssuer">Who signed the refused certificate, when it was refused because nobody here trusts the signer.</param>
internal sealed record OutboundFailure(
    string Host, string? Proxy, HttpRequestError Error, HttpStatusCode? Status, string? UntrustedIssuer, ProxySignIn SignIn, bool Online)
{
    public const string TriesAgain = "BeagleTerm will try again by itself.";

    /// <summary>What stopped it and what to do about it, in one to three sentences.</summary>
    public static string Explain(OutboundFailure f)
    {
        var account = OperatingSystem.IsWindows() ? "your Windows account" : "your account on this computer";
        var through = f.Proxy is null ? "" : $" through the proxy {f.Proxy}";
        // First: an answer proves the network is there, whatever the adapters say.
        if (f.UntrustedIssuer is not null)
        {
            var by = f.UntrustedIssuer.Length == 0 ? "" : $" by \"{f.UntrustedIssuer}\"";
            return $"The connection to {f.Host}{through} was signed{by} with a certificate this computer does not trust. " +
                   "Company networks that inspect traffic do this. Ask IT to install that certificate on this computer, then check again.";
        }
        if (f.Status is { } status)
        {
            var code = (int)status;
            if (f.Proxy is null)
                return $"{f.Host} answered {code}. {TriesAgain}";
            if (status == HttpStatusCode.ProxyAuthenticationRequired)
                return f.SignIn switch
                {
                    ProxySignIn.Offered =>
                        $"The proxy {f.Proxy} asked for a sign-in and did not accept {account} (407). Ask IT to allow it to reach {f.Host}.",
                    ProxySignIn.NotConfigured =>
                        $"The proxy {f.Proxy} asked for a sign-in (407). This computer's proxy settings don't name it, " +
                        $"so BeagleTerm did not send it {account}. If it is your company's proxy, enter its address in the system's proxy settings, then check again.",
                    ProxySignIn.ScriptNotSecure =>
                        $"The proxy {f.Proxy} asked for a sign-in (407). The proxy setup script in this computer's settings is not fetched over https, " +
                        $"so anyone on the network could have written it, and BeagleTerm did not send {account}. Ask IT for an https address for the script, " +
                        "or enter the proxy's address in the system's proxy settings, then check again.",
                    _ => $"The proxy {f.Proxy} asked for a user name and password (407), which BeagleTerm cannot give. " +
                         $"Ask IT to let this computer reach {f.Host} without them.",
                };
            if (f.Error == HttpRequestError.ProxyTunnelError && code >= 500)
                return $"The proxy {f.Proxy} could not reach {f.Host} ({code}). {TriesAgain} If it keeps failing, ask IT whether {f.Host} is blocked.";
            if (f.Error == HttpRequestError.ProxyTunnelError)
                return $"The proxy {f.Proxy} refused the connection to {f.Host} ({code}). Ask IT to allow {f.Host}, then check again.";
            return $"{f.Host} answered {code}{through}. {TriesAgain} If it keeps failing, ask IT whether the proxy blocks {f.Host}.";
        }
        if (!f.Online)
            return $"This computer is offline. {TriesAgain}";
        return f.Error switch
        {
            HttpRequestError.NameResolutionError when f.Proxy is not null =>
                $"The proxy {f.Proxy} was not found. If it belongs to your company, connect to the company network or VPN. " +
                "Otherwise remove it from the system's proxy settings. Then check again.",
            HttpRequestError.NameResolutionError =>
                $"The name {f.Host} was not found. Check that this computer is online. On a company network, ask IT which proxy to set.",
            HttpRequestError.SecureConnectionError =>
                $"A secure connection to {f.Host}{through} could not be made. Check this computer's date and time. If they are right, ask IT whether {f.Host} is blocked.",
            _ when f.Proxy is not null =>
                $"The proxy {f.Proxy} did not connect to {f.Host}. Check that you are on the network it belongs to. {TriesAgain}",
            _ => $"{f.Host} did not answer. {TriesAgain} On a company network, ask IT whether it is blocked.",
        };
    }
}

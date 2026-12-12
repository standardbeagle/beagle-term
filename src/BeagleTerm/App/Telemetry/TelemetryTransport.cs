using System.Net.Http.Headers;
using System.Text;

namespace BeagleTerm.App.Telemetry;

/// <summary>The network half, behind an interface so tests never open a socket.</summary>
internal interface ITelemetryTransport
{
    /// <summary>POSTs JSON; the HTTP status, or null when nothing answered (offline, timeout, refused).</summary>
    Task<int?> PostAsync(Uri url, string json, CancellationToken ct);

    /// <summary>DELETE; the HTTP status, or null when nothing answered.</summary>
    Task<int?> DeleteAsync(Uri url, CancellationToken ct);
}

/// <summary>
/// The one HTTP client statistics use. A short timeout, no cookies, no redirects followed (a redirect
/// would send the payload somewhere the user was not told about), a generic user agent, and no
/// headers that say anything about the machine. Every failure is a null, never an exception.
/// </summary>
internal sealed class HttpTelemetryTransport : ITelemetryTransport
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(5),
    })
    {
        Timeout = Timeout,
        DefaultRequestHeaders = { UserAgent = { new ProductInfoHeaderValue("BeagleTerm-Telemetry", "1") } },
    };

    public Task<int?> PostAsync(Uri url, string json, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, Encoding.UTF8, "application/json") }, ct);

    public Task<int?> DeleteAsync(Uri url, CancellationToken ct) =>
        SendAsync(new HttpRequestMessage(HttpMethod.Delete, url), ct);

    private static async Task<int?> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using (request)
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(Timeout);
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                return (int)response.StatusCode;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}

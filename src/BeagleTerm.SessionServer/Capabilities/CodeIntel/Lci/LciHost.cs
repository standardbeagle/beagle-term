using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel.Lci;

/// <summary>A run of the lci CLI: its output, exit code, and whether the deadline killed it.</summary>
public sealed record LciCliResult(string Stdout, int ExitCode, bool TimedOut);

/// <summary>One HTTP answer from an lci index server: status code and body text.</summary>
public sealed record LciHttpResult(int Status, string Body);

/// <summary>
/// What <see cref="LciProvider"/> needs from the host: the lci executable, its CLI, and HTTP to one
/// index server's address. The seam tests replace, so the mapping and the server lifecycle are
/// tested against fixture JSON with no lci installed.
/// </summary>
public interface ILciHost
{
    /// <summary>The lci executable on this host, or null when it is not installed.</summary>
    string? Executable { get; }

    Task<LciCliResult> RunCliAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct);

    /// <summary>POSTs <paramref name="jsonBody"/> to <paramref name="route"/> on the server at <paramref name="address"/>.</summary>
    Task<LciHttpResult> PostAsync(string address, string route, string jsonBody, TimeSpan timeout, CancellationToken ct);
}

/// <summary>
/// The real host: lci found on PATH (or <see cref="PathEnvVar"/>, or the usual install
/// directories), its CLI run bounded, and HTTP over the index server's Unix socket — or loopback
/// TCP, which is what lci listens on under Windows. The daemon already runs on the host the
/// project lives on, so local, WSL and SSH are the same code: nothing here crosses a transport.
/// </summary>
internal sealed class LciHost : ILciHost, IDisposable
{
    public const string PathEnvVar = "BEAGLE_LCI_PATH";

    /// <summary>Largest answer read from an index server. A listing at lci's own max is far below it.</summary>
    internal const int MaxResponseBytes = 32 * 1024 * 1024;
    private const long MaxCliOutputBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan ExecutableCacheFor = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);
    private readonly object _exeLock = new();
    private string? _exe;
    private long _exeResolvedAt = long.MinValue;

    public string? Executable
    {
        get
        {
            lock (_exeLock)
            {
                var now = Environment.TickCount64;
                if (_exeResolvedAt != long.MinValue && now - _exeResolvedAt < ExecutableCacheFor.TotalMilliseconds)
                    return _exe;
                _exe = FindExecutable(Environment.GetEnvironmentVariable(PathEnvVar),
                    Environment.GetEnvironmentVariable("PATH"),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
                _exeResolvedAt = now;
                return _exe;
            }
        }
    }

    /// <summary>
    /// Where lci is: an explicit override when it names a file, else the first PATH entry holding
    /// it, else the install directories a daemon started without a login shell's PATH would miss
    /// (<c>~/.local/bin</c> is where lci's installer puts it).
    /// </summary>
    internal static string? FindExecutable(string? overridePath, string? pathVariable, string? home)
    {
        if (!string.IsNullOrWhiteSpace(overridePath))
            return Path.IsPathFullyQualified(overridePath) && File.Exists(overridePath) ? overridePath : null;

        var names = OperatingSystem.IsWindows() ? new[] { "lci.exe" } : new[] { "lci" };
        var dirs = new List<string>();
        if (!string.IsNullOrEmpty(pathVariable))
            dirs.AddRange(pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        if (!string.IsNullOrEmpty(home))
        {
            dirs.Add(Path.Combine(home, ".local", "bin"));
            dirs.Add(Path.Combine(home, "go", "bin"));
        }
        if (!OperatingSystem.IsWindows())
        {
            dirs.Add("/usr/local/bin");
            dirs.Add("/opt/homebrew/bin");
        }

        foreach (var dir in dirs)
        {
            if (!Path.IsPathFullyQualified(dir)) continue; // a relative PATH entry is the cwd's, not ours
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    public async Task<LciCliResult> RunCliAsync(IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct)
    {
        var exe = Executable ?? throw new InvalidOperationException("lci is not installed");
        var result = await ProcessRunner.RunCappedAsync(exe, arguments, ct, new ProcessRunner.Options
        {
            Timeout = timeout,
            MaxOutputBytes = MaxCliOutputBytes,
            NullStandardInput = true,
            OutputEncoding = Encoding.UTF8,
        }).ConfigureAwait(false);
        return new LciCliResult(result.Stdout, result.ExitCode, result.TimedOut);
    }

    public async Task<LciHttpResult> PostAsync(string address, string route, string jsonBody, TimeSpan timeout, CancellationToken ct)
    {
        var client = _clients.GetOrAdd(address, CreateClient);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(route, content, timeoutCts.Token).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
        return new LciHttpResult((int)response.StatusCode, body);
    }

    /// <summary>
    /// An address is a Unix socket path, or <c>127.0.0.1:port</c>. Only loopback is accepted for
    /// TCP: the address comes from lci's own registry, and a registry entry pointing elsewhere would
    /// otherwise send the project's queries off the host.
    /// </summary>
    internal static (string? SocketPath, Uri BaseUri) ParseAddress(string address)
    {
        if (address.StartsWith('/') || address.EndsWith(".sock", StringComparison.Ordinal))
            return (address, new Uri("http://lci/"));
        var colon = address.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(address[(colon + 1)..], out var port) || port is <= 0 or > 65535)
            throw new ArgumentException("not an lci server address", nameof(address));
        var host = address[..colon].Trim('[', ']');
        if (!(host is "localhost" || IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip)))
            throw new ArgumentException("an lci server address must be loopback", nameof(address));
        return (null, new Uri($"http://{(host == "localhost" ? "127.0.0.1" : address[..colon])}:{port}/"));
    }

    private static HttpClient CreateClient(string address)
    {
        var (socketPath, baseUri) = ParseAddress(address);
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            UseProxy = false,
            AllowAutoRedirect = false,
        };
        if (socketPath is not null)
        {
            handler.ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return new HttpClient(handler)
        {
            BaseAddress = baseUri,
            Timeout = Timeout.InfiniteTimeSpan, // per request, in PostAsync
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values) client.Dispose();
        _clients.Clear();
    }
}

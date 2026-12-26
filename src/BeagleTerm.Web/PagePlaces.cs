using System.Text.Json;
using System.Text.Json.Serialization;
using BeagleTerm.App;

namespace BeagleTerm.Web;

/// <summary>The dev server whose page a phone last showed at one of the pages' addresses.</summary>
/// <param name="Address">The origin, <c>https://name:port</c>.</param>
/// <param name="PageId">That page. Whoever opens another server's page here names it, so nobody takes a place without having been told.</param>
/// <param name="Host">The computer's connection key; null is the web host's own.</param>
/// <param name="Used">When it closed, or was first shown.</param>
internal sealed record PagePlace(string DeviceId, string Address, string PageId, string? Host, string Computer, int Port, DateTimeOffset Used)
{
    /// <summary>Whose the cookies there are; not known any more after a restart of the web host.</summary>
    [JsonIgnore]
    public PageCookies? Cookies { get; init; }

    public bool Is(string? host, int port) => (Host, Port) == (host, port);
}

/// <summary>
/// Which address a dev server's page has on which phone, kept over a restart: the browser keeps what the page stored under that address,
/// and a tab of it may still be open. Neither may meet another server's page there unnoticed.
/// <para>The caller holds its lock. A list that cannot be read is empty: then nothing is known of an address, and it is cleared.</para>
/// </summary>
internal sealed class PagePlaces
{
    public const string FileName = "web.pages.seen.json";

    private readonly string? _path;
    private readonly List<PagePlace> _places = [];

    /// <param name="path">Null keeps the list in memory only.</param>
    public PagePlaces(string? path = null)
    {
        _path = path;
        if (path is null || !File.Exists(path)) return;
        try
        {
            var read = JsonSerializer.Deserialize<List<PagePlace?>>(File.ReadAllText(path)) ?? [];
            foreach (var p in read)
                if (p is { DeviceId: not null, Address: not null, PageId: not null, Computer: not null, Port: > 0 and <= 65535 } && At(p.DeviceId, p.Address) is null)
                    _places.Add(p);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[WebPages] the list of addresses could not be read: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// The list beside <c>web.json</c>. It is dropped when the web host before this one was of a version that shows pages and does not
    /// keep it: whose page was at an address last is then not what it says, and an address nothing is known of is cleared.
    /// </summary>
    public static PagePlaces Kept(string infoPath)
    {
        var path = Path.Combine(Path.GetDirectoryName(infoPath)!, FileName);
        try
        {
            if (File.Exists(path) && WasOfAnEarlierVersion(infoPath)) File.Delete(path);
            return new PagePlaces(path);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[WebPages] whether the list of addresses still holds is not known: {ex.GetType().Name}");
            return new PagePlaces();
        }
    }

    /// <summary>It says which pages it served, and not whether at several addresses.</summary>
    private static bool WasOfAnEarlierVersion(string infoPath)
    {
        if (!File.Exists(infoPath)) return false;
        using var doc = JsonDocument.Parse(File.ReadAllText(infoPath));
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("pages", out var pages)
            && pages.ValueKind == JsonValueKind.Object && !pages.TryGetProperty("several", out _);
    }

    public PagePlace? At(string deviceId, string address) => _places.Find(p => p.DeviceId == deviceId && p.Address == address);

    /// <summary>The other addresses' cookies on this phone: a browser sends them along to every port.</summary>
    public PageCookies[] CookiesBeside(string deviceId, string address) =>
        _places.Where(p => p.DeviceId == deviceId && p.Address != address).Select(p => p.Cookies).OfType<PageCookies>().ToArray();

    public void Put(PagePlace place)
    {
        _places.RemoveAll(p => p.DeviceId == place.DeviceId && p.Address == place.Address);
        _places.Add(place);
        Write();
    }

    /// <summary>Forgets the phones that are gone.</summary>
    public void Keep(Func<string, bool> device)
    {
        if (_places.RemoveAll(p => !device(p.DeviceId)) > 0) Write();
    }

    private void Write()
    {
        if (_path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_places));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Log($"[WebPages] the list of addresses could not be kept: {ex.GetType().Name}");
        }
    }
}

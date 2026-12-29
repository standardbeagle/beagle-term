using System.Net;
using System.Text.Json;

namespace BeagleTerm.Mosh;

/// <summary>
/// The <c>mosh</c> parameter of <c>sm.connect</c> and <c>process.spawn</c>: a <c>mosh-server</c> that the window has just started, for
/// the session server to speak to. It holds the key of that one terminal, so it is made for one request, never logged, and wiped. The
/// JSON it travels in is a string of each process, which can't be wiped; it is dropped with the request.
/// </summary>
internal sealed class MoshStart(IReadOnlyList<IPEndPoint> hosts, byte[] key) : IDisposable
{
    public const string Param = "mosh";

    /// <summary>The most addresses of one host that are tried.</summary>
    public const int MaxAddresses = 16;

    public IReadOnlyList<IPEndPoint> Hosts { get; } = hosts;
    public byte[] Key { get; } = key;

    /// <summary>
    /// Whether one computer can be there. Part of the list is the host's word, and it is not to have this computer send to a whole
    /// network.
    /// </summary>
    public static bool IsHost(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return !address.IsIPv6Multicast && !address.Equals(IPAddress.Any) && !address.Equals(IPAddress.IPv6Any)
            && (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork || address.GetAddressBytes()[0] < 224); // multicast, reserved, broadcast
    }

    /// <summary>As sent over the bridge, which only this user's own programs can open. Base64 there is what JSON makes of the bytes.</summary>
    public Dictionary<string, object?> ToParams() => new()
    {
        ["port"] = Hosts[0].Port,
        ["addresses"] = Hosts.Select(h => h.Address.ToString()).ToArray(),
        ["key"] = Key,
    };

    /// <summary>Null when there is none, or when it is not one.</summary>
    public static MoshStart? Read(JsonElement? param)
    {
        if (param is not { ValueKind: JsonValueKind.Object } p
            || !p.TryGetProperty("port", out var portEl) || portEl.ValueKind != JsonValueKind.Number || !portEl.TryGetInt32(out var port) || port is < 1 or > 65535
            || !p.TryGetProperty("addresses", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 or > MaxAddresses
            || !p.TryGetProperty("key", out var keyEl) || keyEl.ValueKind != JsonValueKind.String)
            return null;
        var hosts = new List<IPEndPoint>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !IPAddress.TryParse(item.GetString(), out var address) || !IsHost(address)) return null;
            hosts.Add(new IPEndPoint(address, port));
        }
        if (!keyEl.TryGetBytesFromBase64(out var key)) return null;
        if (key.Length == Ocb3.KeyBytes) return new MoshStart(hosts, key);
        System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
        return null;
    }

    /// <summary>Never the key: this is what a log would print.</summary>
    public override string ToString() => $"mosh-server on UDP port {Hosts[0].Port}";

    public void Dispose() => System.Security.Cryptography.CryptographicOperations.ZeroMemory(Key);
}

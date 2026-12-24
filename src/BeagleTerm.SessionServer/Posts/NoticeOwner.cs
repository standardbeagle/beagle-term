using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Posts;

/// <summary>
/// A poster that outlives its process: a program a timer starts is a new process on every run, so by its process alone it
/// could never take back what its last run posted. The daemon hands out a secret (<c>notice.owner</c>), the program keeps it
/// (<c>bctl notice post --owner NAME</c>: a file only its user can read), and a post made with it keeps the secret's hash.
/// Whoever shows the secret again owns that post.
/// <para>
/// The hash is the whole record: there is no list of owners to fill up, to lose or to lock a name in. <see cref="Name"/> is
/// what people read and proves nothing; two programs of one name have two secrets and own nothing of each other's.
/// Treated like a process token: never logged, never in a reply but the one that issues it.
/// </para>
/// </summary>
internal sealed partial record NoticeOwner(string Name, string Hash)
{
    internal const string Prefix = "nto_";
    internal const int MaxNameChars = 64;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9_.-]*\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\Anto_[0-9a-f]{64}\z")]
    private static partial Regex SecretPattern();

    internal static string NewSecret() => Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    /// <summary>
    /// The <c>owner {name, secret}</c> of a request: null when it names none. <paramref name="valid"/> is false when it is there
    /// and not one: a caller that meant to prove itself is told, never taken as one that did not.
    /// </summary>
    internal static NoticeOwner? Of(JsonRpcRequest request, out bool valid)
    {
        valid = true;
        if (request.GetParam("owner") is not { ValueKind: not JsonValueKind.Null } o) return null;
        valid = false;
        if (o.ValueKind != JsonValueKind.Object
            || !o.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String
            || !o.TryGetProperty("secret", out var s) || s.ValueKind != JsonValueKind.String) return null;
        var name = n.GetString()!;
        var secret = s.GetString()!;
        if (name.Length > MaxNameChars || !NamePattern().IsMatch(name) || !SecretPattern().IsMatch(secret)) return null;
        valid = true;
        return new(name, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret))));
    }

    /// <summary>
    /// Whether the caller, <paramref name="processId"/> by its token and <paramref name="owner"/> by its secret, is who posted
    /// <paramref name="post"/>. The one rule for replacing and withdrawing.
    /// </summary>
    internal static bool Owns(Post post, string? processId, NoticeOwner? owner) =>
        (processId is not null && post.From.ProcessId == processId)
        || (owner is not null && post.From.Owner is { } its
            && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(its.Hash), Encoding.ASCII.GetBytes(owner.Hash)));
}

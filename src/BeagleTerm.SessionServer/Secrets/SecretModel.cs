using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>How a secret reaches a session (SPEC §5.3).</summary>
internal static class SecretDelivery
{
    /// <summary>Set in the environment of every new terminal on a host the secret is allowed on.</summary>
    public const string Auto = "auto";

    /// <summary>Never injected; a program asks for it by name.</summary>
    public const string OnRequest = "on-request";

    public static bool IsValid(string? value) => value is Auto or OnRequest;
}

/// <summary>
/// What may be said about a secret without decrypting it: everything but the value. This is the
/// only shape that ever leaves the daemon toward the GUI's frontend.
/// </summary>
internal sealed record SecretMetadata(
    string Name,
    string EnvName,
    string? Description,
    string Delivery,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? RotatedAt,
    IReadOnlyDictionary<string, DateTimeOffset> LastUsed,
    int ValueLength);

/// <summary>One secret handed to a daemon's cache: in memory only, until it expires (SPEC §5.2).</summary>
internal sealed record SecretLease(string Name, string EnvName, string Value, string Delivery, DateTimeOffset ExpiresAt);

/// <summary>A lease the vault would grant a host, and whether only the <c>hosts:*</c> wildcard grants it (SPEC §6.2).</summary>
internal sealed record SecretGrant(SecretLease Lease, bool ByWildcardOnly);

/// <summary>The input rules every entry point applies, so a name the vault takes is one every consumer can use.</summary>
internal static partial class SecretRules
{
    /// <summary>A portable environment variable name: what the secret is set as.</summary>
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex NamePattern();

    /// <summary>Large enough for a PEM key or a service-account JSON; small enough to bound every copy.</summary>
    public const int MaxValueBytes = 16 * 1024;

    public const int MaxDescriptionChars = 500;

    public const int MaxScopes = 64;

    /// <summary>Below this a value is not redacted from output: short strings match ordinary text (SPEC §7.1).</summary>
    public const int MinRedactedLength = 8;

    public static bool IsValidName(string? name) => name is not null && NamePattern().IsMatch(name);

    /// <summary>Null when the value is acceptable, else why not (a name for the reason, never the value).</summary>
    public static string? ValueProblem(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "value is empty";
        if (value.Contains('\0')) return "value contains a NUL character";
        if (System.Text.Encoding.UTF8.GetByteCount(value) > MaxValueBytes) return $"value is larger than {MaxValueBytes} bytes";
        return null;
    }
}

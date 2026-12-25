using System.Text.RegularExpressions;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>How a secret reaches a session (SPEC §5.3).</summary>
internal static class SecretDelivery
{
    /// <summary>Set in the environment of every new terminal on a host the secret is allowed on, except one started as an agent (<see cref="AgentStart"/>).</summary>
    public const string Auto = "auto";

    /// <summary><see cref="Auto"/>, in a terminal started as an agent too: the user allowed agents to have it.</summary>
    public const string AutoAgents = "auto-agents";

    /// <summary>Never injected; a program asks for it by name.</summary>
    public const string OnRequest = "on-request";

    public static bool IsValid(string? value) => value is Auto or AutoAgents or OnRequest;

    /// <summary>What <see cref="IsValid"/> takes, for an error a caller reads.</summary>
    public const string Choices = "delivery must be 'auto', 'auto-agents' or 'on-request'";

    /// <summary>Whether a new terminal starts with a secret of this delivery; <paramref name="agent"/>: one started as an agent.</summary>
    public static bool InTerminal(string delivery, bool agent) => delivery == AutoAgents || (delivery == Auto && !agent);

    /// <summary>On a lease: a daemon from before <see cref="AutoAgents"/> refuses that word, so it is <c>auto</c> with <c>agents</c> beside it.</summary>
    public static (string Delivery, bool? Agents) ToWire(string delivery) => delivery == AutoAgents ? (Auto, true) : (delivery, null);

    public static string FromWire(string delivery, bool agents) => delivery == Auto && agents ? AutoAgents : delivery;
}

/// <summary>
/// What may be said about a secret without decrypting it: everything but the value. This is the
/// only shape that ever leaves the daemon toward the GUI's frontend.
/// </summary>
internal sealed record SecretMetadata(
    string Name,
    IReadOnlyList<string> Aliases,
    string? Description,
    string Delivery,
    IReadOnlyList<string> Scopes,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? RotatedAt,
    IReadOnlyDictionary<string, DateTimeOffset> LastUsed,
    int ValueLength);

/// <summary>One secret handed to a daemon's cache: in memory only, until it expires (SPEC §5.2).</summary>
/// <param name="Aliases">The other variables it is set as, besides its own name (<see cref="SecretVariables"/>).</param>
internal sealed record SecretLease(string Name, IReadOnlyList<string> Aliases, string Value, string Delivery, DateTimeOffset ExpiresAt)
{
    /// <summary>Every variable this secret is set as: its name, then its aliases.</summary>
    public IReadOnlyList<string> Variables => SecretVariables.Of(Name, Aliases);

    /// <summary>
    /// What a client from before aliases reads as <c>envName</c> on a value-bearing wire (a lease, a
    /// resolve, a status): the one variable it sets. The first alias keeps an older daemon or
    /// <c>bctl</c> setting the variable it always set; with no alias it is the name.
    /// </summary>
    public string LegacyEnvName => Aliases.Count > 0 ? Aliases[0] : Name;
}

/// <summary>A lease the vault would grant a host, and whether only the <c>hosts:*</c> wildcard grants it (SPEC §6.2).</summary>
internal sealed record SecretGrant(SecretLease Lease, bool ByWildcardOnly);

/// <summary>The input rules every entry point applies, so a name the vault takes is one every consumer can use.</summary>
internal static partial class SecretRules
{
    /// <summary>A portable environment variable name: what the secret, and each alias, is set as.</summary>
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

/// <summary>Two secrets that would set the same variable on one host. Names only, never a value.</summary>
internal sealed record SecretVariableConflict(string Variable, string Secret, string Other)
{
    /// <summary>For an error the user reads: both secrets and the variable.</summary>
    public string Message => $"{Secret} and {Other} both set {Variable}; remove it from one of them in Settings > Secrets";
}

/// <summary>
/// The ONE rule of which environment variables a secret sets and of when two secrets collide. A secret
/// is always set as its own name, and also as each of its aliases — the same key under the different
/// names projects expect (ANTHROPIC_API_KEY and CLAUDE_API_KEY). Two secrets that would set the same
/// variable on one host are a conflict: the vault refuses to save one (<see cref="SecretVault"/>,
/// over hosts their scopes share), and a host that holds both anyway — a vault from before aliases,
/// leases from elsewhere — never silently picks one. A lookup that names the contested variable is an
/// error naming both, and the environment a terminal starts with sets neither.
/// </summary>
/// <remarks>
/// Names compare ordinally, as the vault keys secrets. A secret's own name is its identity: a lookup
/// that equals one secret's name finds that secret even when another lists it as an alias.
/// </remarks>
internal static class SecretVariables
{
    /// <summary>Enough for every spelling a project might want; a bound on every copy.</summary>
    public const int MaxAliases = 8;

    public static IReadOnlyList<string> Of(string name, IReadOnlyList<string> aliases) => [name, .. aliases];

    /// <summary>
    /// <paramref name="aliases"/> as stored: each a valid variable name, in order, de-duplicated, never the
    /// secret's own name, at most <see cref="MaxAliases"/>. Throws <see cref="ArgumentException"/> naming the
    /// field, never echoing the input.
    /// </summary>
    public static IReadOnlyList<string> Normalize(string name, IEnumerable<string?>? aliases)
    {
        var list = new List<string>();
        foreach (var alias in aliases ?? [])
        {
            if (!SecretRules.IsValidName(alias)) throw new ArgumentException("each alias must be a valid environment variable name");
            if (alias == name || list.Contains(alias!, StringComparer.Ordinal)) continue;
            list.Add(alias!);
        }
        if (list.Count > MaxAliases) throw new ArgumentException($"a secret has at most {MaxAliases} aliases");
        return list;
    }

    /// <summary>
    /// A client from before aliases names ONE variable, <c>envName</c> (an older <c>bctl</c>, GUI or
    /// daemon). It is an alias unless it is the name itself. Null and the name mean no alias.
    /// </summary>
    public static IReadOnlyList<string> FromLegacyEnvName(string name, string? envName) =>
        envName is null || envName == name ? [] : [envName];

    /// <summary>The variables two or more of <paramref name="secrets"/> would set, each named once.</summary>
    public static IReadOnlyList<SecretVariableConflict> Conflicts(IEnumerable<(string Name, IReadOnlyList<string> Variables)> secrets)
    {
        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        var conflicts = new List<SecretVariableConflict>();
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, variables) in secrets.OrderBy(s => s.Name, StringComparer.Ordinal))
            foreach (var variable in variables.Distinct(StringComparer.Ordinal))
            {
                if (!owner.TryAdd(variable, name) && owner[variable] != name && reported.Add(variable))
                    conflicts.Add(new SecretVariableConflict(variable, owner[variable], name));
            }
        return conflicts;
    }

    /// <summary>Which held secret sets each variable; a contested variable is left out of the map and reported.</summary>
    public static (IReadOnlyDictionary<string, SecretLease> ByVariable, IReadOnlyList<SecretVariableConflict> Conflicts)
        Plan(IEnumerable<SecretLease> held)
    {
        var leases = held.ToList();
        var conflicts = Conflicts(leases.Select(l => (l.Name, l.Variables)));
        var contested = conflicts.Select(c => c.Variable).ToHashSet(StringComparer.Ordinal);
        var map = new Dictionary<string, SecretLease>(StringComparer.Ordinal);
        foreach (var lease in leases)
            foreach (var variable in lease.Variables)
                if (!contested.Contains(variable)) map[variable] = lease;
        return (map, conflicts);
    }

    /// <summary>
    /// The held secret <paramref name="nameOrAlias"/> names: the one with that name, else the one with that
    /// alias. Two with the alias is a conflict, never a pick.
    /// </summary>
    public static (SecretLease? Lease, SecretVariableConflict? Conflict) Find(IReadOnlyList<SecretLease> held, string nameOrAlias)
    {
        if (held.FirstOrDefault(l => l.Name == nameOrAlias) is { } byName) return (byName, null);
        var byAlias = held.Where(l => l.Aliases.Contains(nameOrAlias, StringComparer.Ordinal))
            .OrderBy(l => l.Name, StringComparer.Ordinal).Take(2).ToList();
        return byAlias.Count switch
        {
            0 => (null, null),
            1 => (byAlias[0], null),
            _ => (null, new SecretVariableConflict(nameOrAlias, byAlias[0].Name, byAlias[1].Name)),
        };
    }
}

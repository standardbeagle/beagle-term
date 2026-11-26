namespace BeagleTerm.PowerShell.Secrets;

/// <summary>
/// What <c>Get-BeagleSecret</c> reads (docs/design/secrets/SPEC.md §5.3): the secrets this host's session
/// server holds by lease, looked up by secret name or by variable name. The lookup is supplied by the
/// session server (<see cref="Resolver"/> / <see cref="Lister"/>), which owns the lease cache; with
/// none installed — a runspace outside a session server — nothing is held and nothing is returned.
/// </summary>
public sealed class SecretService
{
    /// <summary>name or variable name → (secret name, variable name, value), or null when not held.</summary>
    public static Func<string, (string Name, string EnvName, string Value)?>? Resolver { get; set; }

    /// <summary>What is held, without values.</summary>
    public static Func<IReadOnlyList<(string Name, string EnvName, string Delivery)>>? Lister { get; set; }

    /// <summary>The value, or null when this host does not hold it.</summary>
    public string? GetValue(string name) => Resolver?.Invoke(name)?.Value;

    /// <summary>The held secrets as objects with no value: Name, Variable, Delivery.</summary>
    public object[] List() =>
        (Lister?.Invoke() ?? [])
        .Select(h => (object)new HeldSecret(h.Name, h.EnvName, h.Delivery))
        .ToArray();
}

/// <summary>One held secret as <c>Get-BeagleSecret</c> lists it — never with its value.</summary>
public sealed record HeldSecret(string Name, string Variable, string Delivery);

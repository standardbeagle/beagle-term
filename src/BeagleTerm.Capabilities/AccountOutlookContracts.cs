using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>JSON-RPC methods of the AI-account outlook.</summary>
public static class AccountOutlookCapabilityMethods
{
    /// <summary>
    /// What each AI account on this host has left of its limits, when that fills up again, and whether it runs out before
    /// at the pace measured. Of every provider the host can read, never of Claude alone. No token is read or sent.
    /// </summary>
    public const string Outlook = "accounts.outlook";
}

/// <summary>What <see cref="AccountOutlook.State"/> can be.</summary>
public static class AccountOutlookStates
{
    public const string Ok = "ok";
    /// <summary>It could not be read now; what is shown is the last known, from <see cref="AccountOutlook.AsOf"/>.</summary>
    public const string Old = "old";
    /// <summary>The account is known, and nothing says what it has left.</summary>
    public const string Unknown = "unknown";
}

/// <summary>Response to <c>accounts.outlook</c>. Times are milliseconds since 1970.</summary>
/// <param name="Available">False: nothing on this host can read limits. That is an answer, not a fault.</param>
/// <param name="Text">Why there is nothing, in plain words; null when there is.</param>
public sealed record AccountOutlookResponse(
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("daemonInstanceId")] string DaemonInstanceId,
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("accounts")] IReadOnlyList<AccountOutlook> Accounts,
    [property: JsonPropertyName("text")] string? Text = null);

/// <summary>One account. A figure that is absent is unknown, never zero.</summary>
/// <param name="Id">The same for the same account while this daemon runs; says nothing about it.</param>
/// <param name="Name">A name to tell it by, never the email address it signs in with.</param>
/// <param name="Provider">Whose it is, as the reader names it (<c>claude</c>, <c>codex</c>, …).</param>
/// <param name="LeftPct">What is left of the limit that ends first.</param>
/// <param name="RefillsAt">When that limit starts anew.</param>
/// <param name="EmptyFrom">The range in which <paramref name="EmptyLimit"/> runs out at the measured pace; absent when it lasts until that limit's refill or the pace is not known.</param>
/// <param name="EmptyLimit">The name of the limit the range is of. It need not be the one that has least left now.</param>
/// <param name="Whose">The first word of the domain it signs in at, which tells two accounts of one name apart across hosts; null when it has no address.</param>
/// <param name="Identity">The same for the same account on every computer, and says nothing about it. Null where only something that can be guessed or that changes (an address, a name, a token) tells the account.</param>
public sealed record AccountOutlook(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("asOf")] long? AsOf,
    [property: JsonPropertyName("leftPct")] double? LeftPct,
    [property: JsonPropertyName("refillsAt")] long? RefillsAt,
    [property: JsonPropertyName("emptyFrom")] long? EmptyFrom,
    [property: JsonPropertyName("emptyUntil")] long? EmptyUntil,
    [property: JsonPropertyName("limits")] IReadOnlyList<AccountLimit> Limits,
    [property: JsonPropertyName("emptyLimit")] string? EmptyLimit = null,
    [property: JsonPropertyName("whose")] string? Whose = null,
    [property: JsonPropertyName("identity")] string? Identity = null);

/// <summary>One of an account's limits, for example the one of five hours or of the week.</summary>
/// <param name="OneModel">It is of one model's share, so the account goes on without it; null when that is not known.</param>
public sealed record AccountLimit(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("leftPct")] double LeftPct,
    [property: JsonPropertyName("refillsAt")] long? RefillsAt,
    [property: JsonPropertyName("oneModel")] bool? OneModel = null);

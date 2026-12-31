using System.Text.Json.Serialization;

namespace BeagleTerm.Capabilities;

/// <summary>
/// JSON-RPC methods of the Claude accounts capability (docs/features/claude-accounts.md): which Claude account each
/// config folder on this host is signed in to, what runs on it, and Claude Code's own sign-in run there. Nothing here
/// carries, reads or writes a token: the account's name comes from <c>claude auth status</c>.
/// </summary>
public static class ClaudeAccountMethods
{
    /// <summary>This host's config folders, their accounts, and the Claude sessions running on each.</summary>
    public const string State = "claudeacct.state";

    /// <summary>What every account has used, from <c>ai-usage pace --json</c> on this host, when it is installed.</summary>
    public const string Usage = "claudeacct.usage";

    /// <summary>Starts <c>claude auth login</c> for one folder, or (<c>processId</c>) for the one a <c>/claude</c> chat runs on, as whoever
    /// the user is; answers with the link to open. The local window only.</summary>
    public const string Login = "claudeacct.login";

    /// <summary>Waits for a sign-in to end; answers with who the folder is signed in as.</summary>
    public const string LoginWait = "claudeacct.loginWait";

    /// <summary>Gives up on a sign-in. The local window only.</summary>
    public const string LoginCancel = "claudeacct.loginCancel";

    /// <summary>Types "continue" into Claude sessions that stopped on a limit. The local window only: the user pressed Resume.</summary>
    public const string Resume = "claudeacct.resume";

    /// <summary>Posts, updates or takes back this host's notice that an account is running out. The local window only.</summary>
    public const string Announce = "claudeacct.announce";

    /// <summary>Daemon to window: the notice's button was pressed, on whichever device.</summary>
    public const string SwitchRequested = "claudeacct.switchRequested";
}

/// <summary>One Claude session: a terminal of this daemon, or (no <paramref name="ProcessId"/>) one started outside BeagleTerm.</summary>
public sealed record ClaudeAccountSession(
    [property: JsonPropertyName("processId")] string? ProcessId,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("stoppedOnLimit")] bool StoppedOnLimit);

/// <summary>A config folder. <paramref name="Email"/> is null when signed out or when Claude Code could not say (<paramref name="Error"/>).</summary>
public sealed record ClaudeAccountFolder(
    [property: JsonPropertyName("dir")] string Dir,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("isDefault")] bool IsDefault,
    [property: JsonPropertyName("email")] string? Email,
    [property: JsonPropertyName("sessions")] IReadOnlyList<ClaudeAccountSession> Sessions,
    [property: JsonPropertyName("loginId")] string? LoginId = null,
    [property: JsonPropertyName("error")] string? Error = null);

public sealed record ClaudeAccountStateResponse(
    [property: JsonPropertyName("claudeInstalled")] bool ClaudeInstalled,
    [property: JsonPropertyName("folders")] IReadOnlyList<ClaudeAccountFolder> Folders);

/// <summary>One limit window of an account. <paramref name="ResetsAt"/> is Unix milliseconds.</summary>
public sealed record ClaudeUsageWindow(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("usedPct")] double UsedPct,
    [property: JsonPropertyName("resetsAt")] long? ResetsAt);

/// <summary>One Claude account as ai-usage reports it. <paramref name="Blocked"/>: one of its limits is used up now.</summary>
public sealed record ClaudeAccountUse(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("roomPct")] double RoomPct,
    [property: JsonPropertyName("blocked")] bool Blocked,
    [property: JsonPropertyName("windows")] IReadOnlyList<ClaudeUsageWindow> Windows);

/// <summary><paramref name="Available"/> false: ai-usage is not on this host, or could not answer.</summary>
public sealed record ClaudeUsageResponse(
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("at")] long At,
    [property: JsonPropertyName("accounts")] IReadOnlyList<ClaudeAccountUse> Accounts,
    [property: JsonPropertyName("pick")] string? Pick,
    [property: JsonPropertyName("fallback")] string? Fallback);

/// <summary>
/// A sign-in under way. <paramref name="Joined"/>: another window had already started it for the same account, so its page is open
/// already and this caller only waits. <paramref name="Port"/> is the host port the page returns to.
/// <paramref name="Email"/>: the account asked for, or that the folder still names; null when nobody knows.
/// </summary>
public sealed record ClaudeLoginResponse(
    [property: JsonPropertyName("loginId")] string LoginId,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("joined")] bool Joined = false,
    [property: JsonPropertyName("email")] string? Email = null);

/// <summary>How a sign-in ended (<see cref="ClaudeLoginOutcomes"/>); <paramref name="Email"/> is who the folder is signed in as now.</summary>
public sealed record ClaudeLoginResult(
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("email")] string? Email);

public static class ClaudeLoginOutcomes
{
    /// <summary>The folder is signed in as the account asked for: read back from Claude Code, never assumed.</summary>
    public const string Verified = "verified";
    /// <summary>A sign-in finished, as someone else: the browser profile was signed in as that account.</summary>
    public const string WrongAccount = "wrong-account";
    /// <summary>Given up before Authorize; the folder is as it was.</summary>
    public const string Abandoned = "abandoned";
    /// <summary>Nobody pressed Authorize in time; the folder is as it was.</summary>
    public const string TimedOut = "timed-out";
    /// <summary>Claude Code's sign-in ended with an error; the folder is as it was.</summary>
    public const string Failed = "failed";
}

public sealed record ClaudeResumeResult(
    [property: JsonPropertyName("processId")] string ProcessId,
    [property: JsonPropertyName("sent")] bool Sent,
    [property: JsonPropertyName("reason")] string? Reason);

/// <summary>
/// Why a host refuses, by the <c>reason</c> in the error's data. The words are here for both ends: the window says its own for the
/// reason a host names, and never a host's text.
/// </summary>
public static class ClaudeAccountReasons
{
    public static readonly IReadOnlyDictionary<string, string> Words = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["window-only"] = "Only the BeagleTerm window can do that",
        ["bad-request"] = "The request is not valid",
        ["unknown-folder"] = "That is not a Claude folder of this host",
        ["unknown-chat"] = "That Claude chat is not running on this host",
        ["busy"] = "Another account is being signed in to that folder",
        ["no-claude"] = "Claude Code is not installed on this host",
        ["no-bctl"] = "This host's BeagleTerm is missing its bctl tool",
        ["not-started"] = "Claude Code's sign-in could not be started",
        ["no-link"] = "Claude Code gave no sign-in link",
        ["failed"] = "Claude Code's sign-in did not start",
        ["unknown-login"] = "That sign-in is over",
    };
}

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeagleTerm.App;
using BeagleTerm.Utilities;

namespace BeagleTerm.Pty.Transport;

/// <summary>A credential question: its sentence, and whether the dialog offers to remember the answer.</summary>
internal readonly record struct CredentialQuestion(string Prompt, bool OfferRemember);

/// <summary>A credential answer: the value, and whether the person ticked "Remember this password".</summary>
internal readonly record struct CredentialAnswer(string Value, bool Remember);

/// <summary>
/// Remembered SSH login passwords: the one owner of where one is kept and what it is called.
/// <para>
/// A password is remembered only when the person ticks "Remember this password" on the login
/// prompt (off by default, per question), and only after the login it was typed for succeeds. It is
/// a BeagleTerm secret in the local daemon's vault (never a file, never <c>~/.ssh</c>), named
/// <see cref="SecretName"/>, delivered on request only, and scoped to the LOGIN —
/// <c>host:ssh-login:user@host:port</c>. That identity is never a session server's connection key,
/// so the vault never lends it to the host as an environment variable; it is read back only by
/// <c>secret.credential</c>, which gives a value for an explicit scope and refuses a terminal.
/// Settings &gt; Secrets lists it, and deleting it there forgets it.
/// </para>
/// </summary>
internal static class SshLoginPasswords
{
    /// <summary>The local daemon's bridge, where the vault is. Null (tests, a remote window): nothing is remembered or offered.</summary>
    internal static Func<CancellationToken, Task<ISessionBridge>>? Vault { get; set; }

    internal const string ScopePrefix = "ssh-login:";
    private const string NamePrefix = "SSH_PASSWORD_";

    /// <summary>The login identity a remembered password is scoped to: <c>ssh-login:user@host:port</c>.</summary>
    public static string LoginKey(string connectionKey) => ScopePrefix + connectionKey;

    /// <summary>The vault scope: <c>host:ssh-login:user@host:port</c>.</summary>
    public static string Scope(string connectionKey) => "host:" + LoginKey(connectionKey);

    /// <summary>
    /// <c>SSH_PASSWORD_USER_HOST_PORT_1A2B3C</c>: readable in Settings &gt; Secrets, a valid secret
    /// name whatever the host is spelled with, and distinct for keys that read alike once
    /// punctuation is folded (the digest of the exact key).
    /// </summary>
    public static string SecretName(string connectionKey)
    {
        var folded = new StringBuilder();
        foreach (var ch in connectionKey.ToUpperInvariant())
            folded.Append(ch is (>= 'A' and <= 'Z') or (>= '0' and <= '9') ? ch : '_');
        var readable = folded.ToString().Trim('_');
        if (readable.Length > 90) readable = readable[..90];
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connectionKey.ToLowerInvariant())))[..6];
        return $"{NamePrefix}{readable}_{digest}";
    }

    /// <summary>The login prompt's sentence. One place, so the dialog and the tests read the same words.</summary>
    public static string PromptFor(string display, bool savedPasswordRefused) => savedPasswordRefused
        ? $"The saved password for {display} was not accepted. Password for {display}:"
        : $"Password for {display}:";

    /// <summary>A connect's session over the vault, or null when nothing can be remembered.</summary>
    public static SshLoginPasswordSession? SessionFor(string? connectionKey) =>
        connectionKey is { Length: > 0 } && Vault is { } vault ? new SshLoginPasswordSession(connectionKey, vault) : null;
}

/// <summary>
/// One connect's use of a remembered password: read it for the first attempt, hold the person's
/// "remember" until the login succeeds, then save it. Nothing here throws into the connect: a vault
/// that cannot be read means the person is asked, as before; one that cannot be written is logged.
/// </summary>
internal sealed class SshLoginPasswordSession(string connectionKey, Func<CancellationToken, Task<ISessionBridge>> vault)
{
    private string? _pending;

    public string ConnectionKey { get; } = connectionKey;

    /// <summary>True once a saved password was handed to the server: a second prompt means it was refused.</summary>
    public bool SavedPasswordTried { get; private set; }

    /// <summary>The saved password for this login, or null (none, or the vault could not be asked).</summary>
    public async Task<string?> RecallAsync(CancellationToken ct)
    {
        try
        {
            var bridge = await vault(ct).ConfigureAwait(false);
            var reply = await bridge.SendRequestAsync("secret.credential", new
            {
                name = SshLoginPasswords.SecretName(ConnectionKey),
                keys = new[] { SshLoginPasswords.LoginKey(ConnectionKey) },
            }, ct).ConfigureAwait(false);
            if (reply.Error is { } error)
            {
                DiagnosticLog.Log($"[SshLoginPasswords] no saved password for {ConnectionKey}: {error.Code}");
                return null;
            }
            var value = reply.Result is { ValueKind: JsonValueKind.Object } r
                && r.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
            if (value is not null) SavedPasswordTried = true;
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[SshLoginPasswords] could not read a saved password for {ConnectionKey}: {ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>The person answered the prompt. Only the LAST answer counts: it is the one the login took.</summary>
    public void Answered(CredentialAnswer answer) => _pending = answer.Remember ? answer.Value : null;

    /// <summary>Whether a "remember" is waiting on the login (tests).</summary>
    internal bool HasPending => _pending is not null;

    /// <summary>The login succeeded: save the password the person asked to remember, if any.</summary>
    public async Task CommitAsync(CancellationToken ct)
    {
        var value = Interlocked.Exchange(ref _pending, null);
        if (value is null) return;
        var name = SshLoginPasswords.SecretName(ConnectionKey);
        try
        {
            var bridge = await vault(ct).ConfigureAwait(false);
            var reply = await bridge.SendRequestAsync("secret.put", new
            {
                name,
                value,
                description = $"SSH login password for {ConnectionKey}, remembered at its login prompt",
                delivery = "on-request",
                scopes = new[] { SshLoginPasswords.Scope(ConnectionKey) },
            }, ct).ConfigureAwait(false);
            DiagnosticLog.Log(reply.Error is { } error
                ? $"[SshLoginPasswords] could not remember the password for {ConnectionKey}: {error.Code}"
                : $"[SshLoginPasswords] remembered the password for {ConnectionKey} as {name}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            DiagnosticLog.Log($"[SshLoginPasswords] could not remember the password for {ConnectionKey}: {ex.GetType().Name}");
        }
    }

    /// <summary>The login failed or was abandoned: nothing typed for it is kept.</summary>
    public void Discard() => _pending = null;
}

using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.AiUsage;
using BeagleTerm.SessionServer.Capabilities.ProjectWork;
using BeagleTerm.Terminal;
using Account = BeagleTerm.Capabilities.AccountOutlook;

namespace BeagleTerm.SessionServer.Capabilities.AccountOutlook;

/// <summary>
/// <c>accounts.outlook</c>: what each AI account has left, from <c>ai-usage --json</c>. A reading asks every provider, so there
/// is one for everyone who asks, made only when somebody does and at most every <see cref="AccountOutlookRules.Fresh"/>; after
/// one that failed or that a provider turned away the next waits longer. An account once seen stays, with its last figures.
/// </summary>
internal sealed class AccountOutlookRpcHandler : CapabilityHandler
{
    /// <param name="Failed">The latest try gave nothing: the accounts are those of an earlier one.</param>
    private sealed record Held(DateTimeOffset TriedAt, int Failures, bool Failed, IReadOnlyList<Account> Accounts, IReadOnlyDictionary<string, AccountUse> Uses);

    private readonly AiUsageCli _cli;
    private readonly TimeProvider _time;
    private readonly SharedRead<Held> _read;
    /// <summary>The last answer. Written only by the shared read, which runs one at a time.</summary>
    private Held? _last;

    public override string CapabilityId => CapabilityIds.AccountOutlook;

    public AccountOutlookRpcHandler(AiUsageCli? cli = null, TimeProvider? time = null)
    {
        _cli = cli ?? new AiUsageCli();
        _time = time ?? TimeProvider.System;
        _read = new SharedRead<Held>(_ => ReadAsync(), IsFresh);
        Register(AccountOutlookCapabilityMethods.Outlook, RpcWork.Plumbing, HandleOutlook);
    }

    /// <summary>A clock that was set back makes no reading fresh.</summary>
    private bool IsFresh(Held h) => _time.GetUtcNow() - h.TriedAt is var age && age >= TimeSpan.Zero && age < AccountOutlookRules.PauseAfter(h.Failures);

    private async Task<Held> ReadAsync()
    {
        AccountReading? reading = null;
        try { reading = AccountOutlookRules.Parse(await _cli.AccountsAsync(AccountOutlookRules.Fresh, CancellationToken.None).ConfigureAwait(false)); }
        // It counts as a try, so the providers are left alone after it. Its message may quote what was read.
        catch (Exception ex) { ServerLog.Log($"accounts outlook: reading failed ({ex.GetType().Name})"); }
        var before = _last;
        var failures = reading is { TurnedAway: false } ? 0 : (before?.Failures ?? 0) + 1;
        IReadOnlyList<Account> known = before?.Accounts ?? [];
        return _last = new Held(_time.GetUtcNow(), failures, reading is null,
            reading is null ? known : AccountOutlookRules.Keep(known, reading.Accounts), reading?.Uses ?? before?.Uses ?? new Dictionary<string, AccountUse>());
    }

    private async Task HandleOutlook(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        client.TryDeclareWindow(request);
        if (request.IsNotification) return;
        try
        {
            await client.WriteResponseAsync(request.Id, await OutlookAsync(ct).ConfigureAwait(false), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RpcErrorScrub.WriteInternalErrorAsync(client, request.Id, AccountOutlookCapabilityMethods.Outlook, ex, ct);
        }
    }

    /// <summary>Whether <paramref name="provider"/>'s accounts on this host run out before one of them refills (<see cref="AccountOutlookRules.ShortageOf"/>).</summary>
    internal async Task<AccountShortage?> ShortageAsync(string provider, CancellationToken ct)
    {
        var accounts = (await OutlookAsync(ct).ConfigureAwait(false)).Accounts;
        return _last is { } held ? AccountOutlookRules.ShortageOf(accounts, held.Uses, provider, _time.GetUtcNow().ToUnixTimeMilliseconds()) : null;
    }

    internal async Task<AccountOutlookResponse> OutlookAsync(CancellationToken ct)
    {
        AccountOutlookResponse Answer(bool available, IReadOnlyList<Account> accounts, string? text) =>
            new(_time.GetUtcNow().ToUnixTimeMilliseconds(), SessionServer.InstanceId, available, accounts, text);

        // It can be away for a moment while it is being updated; what was read before still stands then.
        var installed = _cli.Installed;
        if (!installed && _last is not { Accounts.Count: > 0 }) return Answer(false, [], "Nothing on this computer can read what AI accounts have left (ai-usage is not installed)");
        var held = installed ? await _read.GetAsync(refresh: false, ct).ConfigureAwait(false) : _last!;
        var now = _time.GetUtcNow();
        var oldBefore = held.Failed || !installed ? long.MaxValue : (now - AccountOutlookRules.OldAfter(held.Failures)).ToUnixTimeMilliseconds();
        var accounts = AccountOutlookRules.Shown(held.Accounts, now.ToUnixTimeMilliseconds(), oldBefore);
        return Answer(true, accounts, accounts.Count > 0 ? null
            : held.Failed ? "What the AI accounts have left could not be read; it is tried again in a few minutes" : "No AI account is signed in");
    }
}

using System.Text.Json.Nodes;
using BeagleTerm.Secrets;
using BeagleTerm.SessionServer.Secrets;

namespace BeagleTerm.Statewalk;

/// <summary>
/// models/secret-lend-race.kdl: SecretRpcHandler over a real vault that holds one secret, and two windows that change the vault.
///
/// Bindings: changes… = secret.put of another secret; deletes… = secret.delete. Each parks at <c>secret.lending</c>,
/// with what the vault said in hand, or waits before it; changeLent… and deleteLent = the rest of that request, and the one that
/// waited goes on to the same point.
/// Observed: the vault's list, what a new terminal's environment is made of, and where the two requests are.
/// </summary>
sealed class SecretLendDriver(string directory) : IScenarioDriver
{
    public const string Fixture = "a-secret-held-here";
    private const string Key = "SW_DELETED", Point = "secret.lending";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly SeamControl _seams = new();
    private readonly SecretLeaseCache _here = new();
    private readonly Peer _window = new(), _other = new();
    private readonly Dictionary<string, Flight> _requests = new(StringComparer.Ordinal);
    /// <summary>Whether the vault held the secret when the other window's change read it.</summary>
    private bool? _readOld;
    private SecretVault _vault = null!;
    private SecretRpcHandler _secrets = null!;

    private bool InVault => _vault.List().Any(s => s.Name == Key);

    public async Task<Reply?> StartAsync()
    {
        Directory.CreateDirectory(directory);
        _vault = SecretVault.Open(directory, new OwnerOnlyFileKeyProtector());
        _secrets = new SecretRpcHandler(_vault, _here);
        if (Rpc.Refusal(await Rpc.CallAsync(_secrets, _window, "secret.put", Secret(Key))) is { } refused) return refused;
        foreach (var who in (string[])["change", "delete"]) _seams.Arm(who, Point);
        return null;
    }

    private static JsonObject Secret(string name) =>
        new() { ["name"] = name, ["value"] = "not-a-secret", ["scopes"] = new JsonArray("local") };

    public void Dispose() => _seams.Dispose();

    public async Task<Reply> PerformAsync(Request r)
    {
        switch (r.Action)
        {
            case "changes" or "changesBehind" or "changesAfter":
                _requests["change"] = Flight.Send("change", _secrets, _other, "secret.put", Secret("SW_OTHER"));
                break;
            case "deletes" or "deletesBehind":
                _requests["delete"] = Flight.Send("delete", _secrets, _window, "secret.delete", new JsonObject { ["name"] = Key });
                break;
            case "changeLent" or "changeLentNew" or "deleteLent":
                var who = r.Action == "deleteLent" ? "delete" : "change";
                if (!_seams.Go(who)) return Reply.Fault($"the {who} had nothing in hand");
                await _requests[who].Reply.WaitAsync(Bound);
                break;
            default: return Reply.Unsupported($"no binding for {r.Machine}.{r.Action}");
        }
        // Who has nobody to wait for comes to the point however slow the machine is; what is not there after all is observed.
        var comes = r.Action switch
        {
            "changes" or "changesAfter" => "change",
            "deletes" => "delete",
            "deleteLent" => "change",
            "changeLent" or "changeLentNew" => "delete",
            _ => null,
        };
        if (comes is not null && _requests.TryGetValue(comes, out var next) && !next.Reply.IsCompleted) await _seams.UntilParkedAsync(comes, Point);
        // Each request is at the point, answered, or waits for the other's lending.
        foreach (var (who, request) in _requests) await _seams.SettleAsync(who, request.Reply);
        // What it read is the vault as it stood when it came to the point: no other request ran in that step.
        if (_seams.ParkedAt("change") is not null) _readOld ??= InVault;
        return Reply.Done();
    }

    public Task<Reply> ObserveAsync(string machine, string instance) => Task.FromResult(machine switch
    {
        "Vault" => Reply.Ok(InVault ? "Holds" : "Without"),
        "Here" => Reply.Ok(_here.AutoEnvironment().ContainsKey(Key) ? "Holds" : "Without"),
        "Change" => Where(instance, _readOld == true ? "HasOld" : "HasNew"),
        "Delete" => Where(instance, "InHand"),
        _ => Reply.Unsupported($"no observation for {machine}"),
    });

    private Reply Where(string who, string inHand) => Reply.Ok(
        !_requests.TryGetValue(who, out var request) ? "Idle"
        : _seams.ParkedAt(who) is not null ? inHand
        : request.Outcome switch { null => "Waits", "" => "Done", var other => $"Other({other})" });
}

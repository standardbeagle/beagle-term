using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Secrets;

/// <summary>
/// <c>secret.setDelivery</c> — <c>bctl secret delivery on-request NAME...</c>: how secrets the vault already
/// holds reach new terminals. The value is neither asked for nor touched.
/// </summary>
/// <remarks>
/// With a vault it is done at once, unless a terminal asks. For a terminal, and without a vault, it is a request to the
/// user, like <c>secret.store</c> and over the same question: every local window is told <c>secret.deliveryRequested</c>
/// (names and the delivery), the one the user approves in takes it, changes the vault on its computer and
/// answers. All of the names change, or none: a name the vault lacks refuses the whole request. With
/// <c>forHost</c> (the window, acting for a host) only secrets that host may use take part.
/// </remarks>
internal sealed partial class SecretRpcHandler
{
    private async Task HandleSetDelivery(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var names = StringList(request, "names")?.Distinct(StringComparer.Ordinal).ToList();
        if (names is not { Count: > 0 and <= MaxStoreItems } || names.Any(n => !SecretRules.IsValidName(n)))
        {
            await BadAsync(client, request, $"names is required: 1 to {MaxStoreItems} secret names", ct);
            return;
        }
        if (request.GetStringParam("delivery") is not { } delivery || !SecretDelivery.IsValid(delivery))
        {
            await BadAsync(client, request, SecretDelivery.Choices, ct);
            return;
        }

        if (_vault is { } vault && !AsksUser(client, request))
        {
            var (changed, unchanged, missing) = vault.SetDelivery(names, delivery, request.GetStringParam("forHost"));
            if (missing.Count > 0)
            {
                await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "Not in the vault; nothing was changed",
                    new { reason = "not-found", names = missing }, ct);
                return;
            }
            if (changed.Count > 0) VaultChanged();
            await client.ReplyAsync(request, new { changed, unchanged, via = "vault" }, ct);
            return;
        }

        await AskWindowsAsync(client, request, new PendingStore(new { names, delivery }, "changed", client.Id, _vault is not null),
            "secret.deliveryRequested", id => new { storeId = id, processId = CallerIdentity.Of(client, request).ProcessId, names, delivery },
            new AskWords("approve the change", "change the delivery", "nothing was changed"),
            (done, answer) => new { changed = done, unchanged = answer.TryGetProperty("unchanged", out var u) ? u : default(JsonElement?), via = "window" }, ct);
    }
}

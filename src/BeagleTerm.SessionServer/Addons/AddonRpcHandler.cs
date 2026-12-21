using System.Text.Json;
using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// <c>addon.*</c>: the wire of <see cref="AddonSupervisor"/> — Settings > Add-ons (through the window's relay),
/// <c>bctl addon list|add|remove|enable|disable|restart</c>, from any host's terminal to that host's daemon.
///
/// <para>
/// Any authenticated client may list, turn an add-on on or off, restart it, add or remove one: an agent can already run
/// any command as the user, and the requirement is that agents can do what Settings does. What an agent must not do is
/// add one unseen, since an add-on starts again with every server: an add or replace from any caller that is not the
/// window (a terminal, or a client that presented no identity at all) is said in the Inbox, naming the command.
/// </para>
/// </summary>
internal sealed class AddonRpcHandler : RpcHandlerBase
{
    private readonly AddonSupervisor? _addons;
    private readonly Action<string, string>? _addedUnseen;

    /// <param name="addons">Null on a test daemon that runs none: every method says so.</param>
    /// <param name="addedUnseen">Told (name, command line) when anything but the window adds or replaces an add-on.</param>
    public AddonRpcHandler(AddonSupervisor? addons, Action<string, string>? addedUnseen = null)
    {
        _addons = addons;
        _addedUnseen = addedUnseen;
        // Literal names: bctl's capability test reads the daemon's source for them.
        Register("addon.list", RpcWork.Plumbing, HandleListAsync);
        Register("addon.add", RpcWork.Plumbing, HandleAddAsync);
        Register("addon.remove", RpcWork.Plumbing, HandleRemoveAsync);
        Register("addon.enable", RpcWork.Plumbing, (c, r, ct) => HandleEnableAsync(c, r, true, ct));
        Register("addon.disable", RpcWork.Plumbing, (c, r, ct) => HandleEnableAsync(c, r, false, ct));
        Register("addon.restart", RpcWork.Plumbing, HandleRestartAsync);
    }

    internal static readonly string[] Methods = ["addon.list", "addon.add", "addon.remove", "addon.enable", "addon.disable", "addon.restart"];

    private async Task<bool> UnsupportedAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (_addons is not null) return false;
        await client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, "This session server runs no add-ons",
            new { reason = "unsupported" }, ct);
        return true;
    }

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var (addons, problems) = await _addons!.ListAsync(ct).ConfigureAwait(false);
        await client.ReplyAsync(request, new
        {
            addons = addons.Select(a => a.Wire()).ToArray(),
            problems,
            path = _addons.ConfigPath,
            host = Posts.PostRpcHandler.HostName(),
        }, ct);
    }

    private async Task HandleAddAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var name = request.GetStringParam("name");
        var command = request.GetStringParam("command");
        if (!AddonEntry.IsValidName(name))
        {
            await RefuseAsync(client, request, "bad-name", "An add-on's name is 1-48 letters, digits, '.', '_' or '-'", ct);
            return;
        }
        if (string.IsNullOrWhiteSpace(command) || command.Length > 1024 || command.Any(char.IsControl))
        {
            await RefuseAsync(client, request, "bad-command", "An add-on needs a command (one line, at most 1024 characters)", ct);
            return;
        }
        var args = new List<string>();
        if (request.GetParam("args") is { ValueKind: JsonValueKind.Array } arr)
            foreach (var a in arr.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.String || a.GetString() is not { Length: <= 1024 } s || s.Any(c => c is '\n' or '\r'))
                {
                    await RefuseAsync(client, request, "bad-args", "Each argument is a string of at most 1024 characters, one line", ct);
                    return;
                }
                args.Add(s);
            }
        if (args.Count > AddonEntry.MaxArgs)
        {
            await RefuseAsync(client, request, "bad-args", $"At most {AddonEntry.MaxArgs} arguments", ct);
            return;
        }
        var host = request.GetStringParam("host") is { Length: > 0 and <= 255 } h && !h.Any(char.IsControl) ? h : AddonEntry.LocalHost;
        var enabled = request.GetParam("enabled") is not { ValueKind: JsonValueKind.False };
        var service = request.GetParam("service") is not { ValueKind: JsonValueKind.False };
        // The booking's own bounds (LaunchBooking.Service): a floor it would drop is refused here, never stored and ignored.
        var cores = AddonEntry.DefaultCores;
        if (request.GetParam("cores") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } c)
        {
            if (c.ValueKind != JsonValueKind.Number || !c.TryGetDouble(out cores) || !AddonEntry.CoresInBounds(cores))
            {
                await RefuseAsync(client, request, "bad-booking", $"An add-on's cores is {AddonEntry.CoresBounds}", ct);
                return;
            }
        }
        var mem = AddonEntry.DefaultMemoryMb;
        if (request.GetParam("mem") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } m)
        {
            if (m.ValueKind != JsonValueKind.Number || !m.TryGetInt32(out mem) || !AddonEntry.MemoryInBounds(mem))
            {
                await RefuseAsync(client, request, "bad-booking", $"An add-on's mem is {AddonEntry.MemoryBounds}", ct);
                return;
            }
        }
        var replace = request.GetParam("replace") is { ValueKind: JsonValueKind.True };
        var entry = new AddonEntry(name!, command, args, host, enabled, service, cores, mem);
        try
        {
            var view = await _addons!.AddAsync(entry, replace, ct).ConfigureAwait(false);
            if (!FromTheWindow(client, request)) _addedUnseen?.Invoke(entry.Name, entry.CommandLine);
            await client.ReplyAsync(request, new { addon = view.Wire() }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private async Task HandleRemoveAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        try
        {
            await _addons!.RemoveAsync(name, ct).ConfigureAwait(false);
            await client.ReplyAsync(request, new { removed = name }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private async Task HandleEnableAsync(ServerClient client, JsonRpcRequest request, bool enabled, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        try
        {
            var view = await _addons!.SetEnabledAsync(name, enabled, ct).ConfigureAwait(false);
            await client.ReplyAsync(request, new { addon = view.Wire() }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private async Task HandleRestartAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        try
        {
            var view = await _addons!.RestartAsync(name, ct).ConfigureAwait(false);
            await client.ReplyAsync(request, new { addon = view.Wire() }, ct);
        }
        catch (AddonRefusal r) { await RefuseAsync(client, request, r.Reason, r.Message, ct); }
    }

    private static async Task<string?> NameAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        var name = request.GetStringParam("name");
        if (AddonEntry.IsValidName(name)) return name;
        await RefuseAsync(client, request, "bad-name", "Name the add-on (1-48 letters, digits, '.', '_' or '-')", ct);
        return null;
    }

    private static Task RefuseAsync(ServerClient client, JsonRpcRequest request, string reason, string message, CancellationToken ct) =>
        client.ReplyErrorAsync(request, JsonRpcProtocol.InvalidParams, message, new { reason }, ct);

    /// <summary>
    /// Only the window (the user, in Settings) adds unseen; everyone else is said: a terminal, and a client that presented
    /// no identity at all, which is no evidence of the user.
    /// </summary>
    private static bool FromTheWindow(ServerClient client, JsonRpcRequest request) => CallerIdentity.Of(client, request).IsWindow;
}

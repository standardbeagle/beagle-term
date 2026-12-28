using BeagleTerm.Terminal;

namespace BeagleTerm.SessionServer.Addons;

/// <summary>
/// <c>service.*</c>: this host's services (docs/features/services.md), the long-running programs of <c>services.kdl</c>, kept
/// running by the add-ons' supervisor. Who may change them is as for add-ons (<see cref="AddonRpcHandler"/>), with one more
/// case: a terminal may declare a service that an outside supervisor starts again without asking the user, because nothing
/// runs by it here, and says with <c>service.attach</c> which terminal it runs in now.
/// </summary>
internal sealed class ServiceRpcHandler : SupervisedRpcHandler
{
    public ServiceRpcHandler(AddonSupervisor? services, HookedSources? sources = null)
        : base(services, sources, SupervisedKind.Service)
    {
        Register("service.list", RpcWork.Plumbing, HandleListAsync);
        Register("service.add", RpcWork.Plumbing, HandleAddAsync);
        Register("service.remove", RpcWork.Plumbing, HandleRemoveAsync);
        Register("service.start", RpcWork.Plumbing, (c, r, ct) => HandleEnableAsync(c, r, true, ct));
        Register("service.stop", RpcWork.Plumbing, (c, r, ct) => HandleEnableAsync(c, r, false, ct));
        Register("service.restart", RpcWork.Plumbing, HandleRestartAsync);
        Register("service.attach", RpcWork.Plumbing, HandleAttachAsync);
    }

    /// <summary>A terminal's change waits for the user, so a live upgrade has it asked again rather than wait with it.</summary>
    internal override LiveUpgrade.HandoverRule? HandoverRuleOf(JsonRpcRequest request) =>
        request.Method is "service.add" or "service.remove" or "service.start" or "service.stop"
            && request.GetStringParam(ProcessTokens.Param) is not null ? LiveUpgrade.HandoverRule.AskAgain : null;

    protected override object Reply(AddonView view) => new { service = Wire(view) };

    /// <summary>Who starts it again: nobody, for a program that only stays on (<see cref="HookedSources.Undeclared"/>).</summary>
    private const string NobodyWord = "nobody";

    private static object Wire(AddonView v) => Wire(v, v.Entry?.Outside == true ? AddonConfigFile.OutsideWord : "beagleterm");

    private static object Wire(AddonView v, string supervisedBy) => new
    {
        name = v.Name, command = v.Command, cwd = v.Entry?.Cwd, host = v.Host, enabled = v.Enabled, booking = v.Service,
        restart = v.Entry?.Restart, supervisedBy,
        // The user's stop has a word of its own: a service is stopped, an add-on is turned off.
        state = v.State == AddonStates.Disabled ? "stopped" : v.State,
        processId = v.ProcessId, startedAt = v.StartedAt, restarted = v.Restarted, retryAt = v.RetryAt, lastError = v.LastError, lastErrorAt = v.LastErrorAt,
        lastOutput = v.LastOutput, recentCrashes = v.RecentCrashes, says = v.Says is { } s ? new { state = s.State, kind = s.Kind, title = s.Title, msg = s.Msg, at = s.UpdatedAt } : null,
        // The rules as declared, and how that stands: on, next-start or needs-tman.
        recycle = v.Entry?.Recycle?.Shown(),
        recycling = v.Recycling is not { } y ? null : new
        {
            state = y.State, count = y.Run?.Recycles ?? 0,
            last = y.Run?.LastRecycle is { } l ? new { at = l.At, reason = l.Reason, memBeforeMb = l.MemBeforeMb, memAfterMb = l.MemAfterMb } : null,
            leak = y.Run?.Leak is { } k ? new { at = k.At, reason = k.Reason, mbPerHour = k.MbPerHour } : null,
        },
        about = v.Entry?.About, addedBy = v.Entry?.AddedBy, secrets = v.Entry?.Secrets,
    };

    private async Task HandleListAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct)) return;
        var (services, problems) = await _addons!.ListAsync(ct).ConfigureAwait(false);
        // Every request, and a client's row, goes by the name: one that is taken gets its terminal's id behind it.
        var names = services.Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var undeclared = _sources.Undeclared().Select(v => names.Add(v.Name) ? v : v with { Name = $"{v.Name} ({v.ProcessId})" });
        await client.ReplyAsync(request, new
        {
            // Those without an entry last: they are listed, and nothing here starts them again.
            services = services.Select(Wire).Concat(undeclared.Select(v => Wire(v, NobodyWord))).ToArray(),
            problems,
            path = _addons.ConfigPath,
            host = Posts.PostRpcHandler.HostName(),
        }, ct);
    }

    /// <summary>
    /// <c>service.attach {name, terminal?}</c>: the terminal an outside supervisor runs the service in now — the caller's own,
    /// one it started (<see cref="HookedSources.IsStartedBy"/>), or any that the user's window names.
    /// </summary>
    private async Task HandleAttachAsync(ServerClient client, JsonRpcRequest request, CancellationToken ct)
    {
        if (await UnsupportedAsync(client, request, ct) || await NameAsync(client, request, ct) is not { } name) return;
        client.TryDeclareWindow(request);
        var caller = CallerIdentity.Of(client, request);
        if (caller.ProcessId is null && !caller.IsLocalWindow)
        {
            await RefuseAsync(client, request, CallerIdentity.NoIdentity.Reason, CallerIdentity.NoIdentity.Message, ct);
            return;
        }
        var named = TerminalReference.Read(request.GetParam("terminal"), _sources.LocateTerminal);
        if (named.Error is not null || (named.Terminal?.ProcessId ?? caller.ProcessId) is not { } target)
        {
            await RefuseAsync(client, request, named.Reason ?? "bad-request", named.Error ?? "Name the terminal it runs in", ct);
            return;
        }
        if (caller.ProcessId is { } self && self != target && !_sources.IsStartedBy(target, self))
        {
            await RefuseAsync(client, request, "not-yours", "A terminal names itself, or one it started", ct);
            return;
        }
        if (await _addons!.EntryOfAsync(name, ct).ConfigureAwait(false) is not { } entry)
        {
            await RefuseAsync(client, request, "not-found", $"No service named '{name}'", ct);
            return;
        }
        if (!entry.Outside || !_addons.RunsHere(entry))
        {
            await RefuseAsync(client, request, "not-outside", $"Service '{name}' is not one that an outside supervisor runs on this host", ct);
            return;
        }
        if (!_sources.MarkOutside(target, SupervisedKind.OutsideTag(entry.Name)))
        {
            await RefuseAsync(client, request, "no-terminal", "That terminal does not run, or has no room for another tag", ct);
            return;
        }
        var view = (await _addons.ListAsync(ct).ConfigureAwait(false)).Addons
            .FirstOrDefault(v => string.Equals(v.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
        if (view is null) await RefuseAsync(client, request, "not-found", $"No service named '{name}'", ct);
        else await client.ReplyAsync(request, Reply(view), ct);
    }
}

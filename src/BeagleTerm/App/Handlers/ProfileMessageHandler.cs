using System.Text.Json;
using BeagleTerm.App.RemoteAccess;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles profile:*, desktop:save/restore, and history:* messages for the
/// SQLite-backed session store. Exposes connection profile CRUD, desktop
/// layout persistence, and connection history to the frontend.
///
/// <para>
/// Every reply — success and error alike — echoes the request ids via
/// <see cref="RequestIds"/>. Without that, <c>profile:error</c> was a broadcast: the frontend
/// could not tell whose request had failed, so a delete rolled itself back on any unrelated
/// profile error, and two concurrent <c>profile:detect-wsl</c> calls resolved with each other's
/// answers. The ids are additive on the wire, so listeners that still subscribe broadly are
/// unaffected.
/// </para>
/// </summary>
internal sealed class ProfileMessageHandler : IMessageHandler
{
    private readonly MessageSender _sender;
    private readonly ConnectionProfileService _profileService;
    private readonly SessionStore _store;
    private readonly RememberedHosts? _remembered;

    /// <param name="remembered">What the web host is told of hosts with desktops of their own; null where it is not kept (the web host itself).</param>
    public ProfileMessageHandler(
        MessageSender sender,
        ConnectionProfileService profileService,
        SessionStore store,
        RememberedHosts? remembered = null)
    {
        _sender = sender;
        _profileService = profileService;
        _store = store;
        _remembered = remembered;
    }

    // Profiles and connection history are sessions.db I/O: off the read thread, in arrival order (SerialChain).
    private readonly SerialChain _chain = new();

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("profile:list", p => _chain.Enqueue(() => HandleProfileList(p)));
        register("profile:get", p => _chain.Enqueue(() => HandleProfileGet(p)));
        register("profile:create", p => _chain.Enqueue(() => HandleProfileCreate(p)));
        register("profile:update", p => _chain.Enqueue(() => HandleProfileUpdate(p)));
        register("profile:delete", p => _chain.Enqueue(() => HandleProfileDelete(p)));
        register("profile:pin", p => _chain.Enqueue(() => HandleProfilePin(p)));
        register("profile:import-ssh", p => _chain.Enqueue(() => HandleProfileImportSsh(p)));
        register("profile:detect-wsl", HandleDetectWslAsync);
        // Off the transport's read thread: `docker ps` waits up to 5s, and with Docker Desktop's WSL backend down it
        // does — every message behind it (keystrokes, heartbeats) waited too.
        register("profile:detect-docker", p => Task.Run(() => HandleDetectDocker(p)));
        register("profile:connect", HandleProfileConnect);

        // desktop:* layout persistence moved to LayoutHandler / LayoutService
        // (authoritative backend ownership of desktop layout).

        register("history:recent", p => _chain.Enqueue(() => HandleHistoryRecent(p)));
        register("history:clear", p => _chain.Enqueue(() => HandleHistoryClear(p)));
        register("history:add", p => _chain.Enqueue(() => HandleHistoryAdd(p)));
    }

    // -- Profile CRUD ---------------------------------------------------------

    private void HandleProfileList(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var profiles = _profileService.GetAll();
            _sender.ReplyAs("profile:list:result", ids, ProfileWire.ListFields(profiles));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileList failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleProfileGet(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.ReplyErrorAs("profile:error", ids, "profile:get requires an id");
            return;
        }

        try
        {
            var profile = _profileService.Get(id);
            if (profile is null)
            {
                _sender.ReplyErrorAs("profile:error", ids, $"Profile '{id}' not found");
                return;
            }

            _sender.ReplyAs("profile:get:result", ids, new Dictionary<string, object?> { ["profile"] = ProfileWire.Of(profile) });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileGet failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleProfileCreate(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var profile = DeserializeProfile(payload, "profile");
            if (profile is null)
            {
                _sender.ReplyErrorAs("profile:error", ids, "profile:create requires a profile object");
                return;
            }

            var created = _profileService.Create(profile);
            _sender.ReplyAs("profile:created", ids, new Dictionary<string, object?> { ["profile"] = ProfileWire.Of(created) });
        }
        catch (ArgumentException ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileCreate failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileCreate failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// <c>profile:pin {id, alwaysShow}</c>: lists the profile's host in the rail always, or stops.
    /// Its own message because an imported profile refuses <c>profile:update</c>, and pinning one is
    /// exactly what a user with an SSH config wants. Answered with <c>profile:updated</c>.
    /// </summary>
    private void HandleProfilePin(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        if (string.IsNullOrEmpty(id)
            || !payload.TryGetProperty("alwaysShow", out var showEl)
            || showEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            _sender.ReplyErrorAs("profile:error", ids, "profile:pin requires an id and alwaysShow");
            return;
        }
        try
        {
            var updated = _profileService.SetAlwaysShow(id, showEl.GetBoolean());
            _sender.ReplyAs("profile:updated", ids, new Dictionary<string, object?> { ["profile"] = ProfileWire.Of(updated) });
        }
        catch (KeyNotFoundException ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfilePin failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, "Profile not found");
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfilePin failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleProfileUpdate(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.ReplyErrorAs("profile:error", ids, "profile:update requires an id");
            return;
        }

        try
        {
            var profile = DeserializeProfile(payload, "profile");
            if (profile is null)
            {
                _sender.ReplyErrorAs("profile:error", ids, "profile:update requires a profile object");
                return;
            }

            var withId = profile with { Id = id };
            var updated = _profileService.Update(withId);
            _sender.ReplyAs("profile:updated", ids, new Dictionary<string, object?> { ["profile"] = ProfileWire.Of(updated) });
        }
        catch (KeyNotFoundException ex)
        {
            // The id is the client's own; the fact that nothing matches it is the whole message.
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileUpdate failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, "Profile not found");
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileUpdate failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
        catch (ArgumentException ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileUpdate failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileUpdate failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleProfileDelete(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.ReplyErrorAs("profile:error", ids, "profile:delete requires an id");
            return;
        }

        try
        {
            var before = _profileService.Get(id);
            var deleted = _profileService.Delete(id);
            if (!deleted)
            {
                _sender.ReplyErrorAs("profile:error", ids, $"Profile '{id}' not found");
                return;
            }

            ForgetWithoutProfile(before is null ? [] : [before], _profileService.GetAll());
            _sender.ReplyAs("profile:deleted", ids, new Dictionary<string, object?> { ["id"] = id });
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileDelete failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileDelete failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>The profile is already gone, so a failure here is logged and does not report the delete as failed.</summary>
    private void ForgetWithoutProfile(IReadOnlyList<ConnectionProfile> before, IReadOnlyList<ConnectionProfile> after)
    {
        try { _remembered?.ForgetWithoutProfile(before, after); }
        catch (Exception ex) { DiagnosticLog.Log($"[ProfileMessageHandler] forgetting a deleted profile's host failed: {ex}"); }
    }

    private void HandleProfileImportSsh(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var before = _profileService.GetAll();
            _profileService.SyncSshConfigProfiles();
            var profiles = _profileService.GetAll();
            ForgetWithoutProfile(before, profiles);
            _sender.ReplyAs("profile:list:result", ids, ProfileWire.ListFields(profiles));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileImportSsh failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleDetectWslAsync(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            // WslHealth answers (bounded, shared, cached), and says WHY a list is empty: a hung or missing WSL used
            // to come back as "no distros", indistinguishable from a working WSL with none installed.
            var health = await BeagleTerm.Utilities.WslHealth.GetAsync(force: true);
            _sender.ReplyAs("profile:wsl:result", ids, new Dictionary<string, object?>
            {
                ["distros"] = health.Distros,
                ["wslState"] = health.Wire,
                ["wslMessage"] = health.UserMessage,
            });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleDetectWslAsync failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleDetectDocker(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var containers = ConnectionProfileService.DetectDockerContainers();
            _sender.ReplyAs("profile:docker:result", ids, new Dictionary<string, object?> { ["containers"] = containers });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleDetectDocker failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private async Task HandleProfileConnect(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        var desktopId = payload.TryGetProperty("desktopId", out var dEl) ? dEl.GetString() : null;
        // `into: console`: the window adds the machine to the current desktop's console instead of opening a tab
        // (docs/features/cli.md, Decision 7). Echoed so the window's tab-opening subscription can tell the two apart.
        var intoConsole = payload.TryGetProperty("into", out var intoEl) && intoEl.ValueKind == JsonValueKind.String
            && intoEl.GetString() == "console";

        if (string.IsNullOrEmpty(id))
        {
            _sender.ReplyErrorAs("profile:error", ids, "profile:connect requires an id");
            return;
        }

        try
        {
            var profile = _profileService.Get(id);
            if (profile is null)
            {
                _sender.ReplyErrorAs("profile:error", ids, $"Profile '{id}' not found");
                return;
            }

            // Validates the profile (throws on one that cannot connect) and names its URI.
            var sourceUri = BuildSourceUri(profile);

            _store.AddHistoryEntry(new ConnectionHistoryEntry
            {
                ConnectionProfileId = profile.Id,
                SourceKind = profile.TransportKind,
                SourceUri = sourceUri,
                UsedAt = DateTime.UtcNow,
            });
            _remembered?.Opened(profile);

            var reply = new Dictionary<string, object?>
            {
                ["profileId"] = profile.Id,
                ["name"] = profile.Name,
                ["transportKind"] = profile.TransportKind,
                ["host"] = sourceUri,
                ["desktopId"] = desktopId,
            };
            if (intoConsole) reply["into"] = "console";
            _sender.ReplyAs("profile:connecting", ids, reply);
        }
        catch (ArgumentException ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileConnect failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleProfileConnect failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    // -- Connection History ----------------------------------------------------

    /// <summary>
    /// What a Recent row says: an ssh config alias, <c>user@host</c> or the host
    /// (<see cref="WorkspaceTransportConfig.ShortLabel"/>), a WSL distro's name. Never the raw URI;
    /// null when the entry names no host (the row then says its kind).
    /// </summary>
    internal static string? RecentLabel(string? sourceUri, string? sshConfigPath = null)
    {
        if (string.IsNullOrWhiteSpace(sourceUri)) return null;
        try
        {
            var config = sshConfigPath is null ? TransportConfig.Parse(sourceUri) : TransportConfig.Parse(sourceUri, sshConfigPath);
            return config switch
            {
                WorkspaceTransportConfig ws => ws.ShortLabel,
                WslTransportConfig wsl => wsl.Distro is { Length: > 0 } d ? $"WSL {d}" : "WSL",
                { } other => other.HostLabel,
                null => null,
            };
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void HandleHistoryRecent(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var limit = payload.TryGetProperty("limit", out var limEl) ? limEl.GetInt32() : 50;
            var entries = _store.GetRecentHistory(limit).Select(e => new
            {
                e.Id,
                e.ConnectionProfileId,
                e.SourceKind,
                e.SourceUri,
                e.Cwd,
                e.Command,
                e.UsedAt,
                Label = RecentLabel(e.SourceUri),
            }).ToList();
            _sender.ReplyAs("history:recent:result", ids, new Dictionary<string, object?> { ["entries"] = entries });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleHistoryRecent failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    /// <summary>
    /// Records a connect made from a typed host (the picker's Host box) once it has connected, so
    /// it comes back under Recent and can be saved by name. A profile connect is recorded by
    /// <c>profile:connect</c>; this is the only other writer, and it takes only a URI the
    /// transport can parse — the kind is read from the parse, never from the client.
    /// </summary>
    private void HandleHistoryAdd(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        var uri = payload.TryGetProperty("sourceUri", out var uriEl) && uriEl.ValueKind == JsonValueKind.String
            ? uriEl.GetString()
            : null;
        TransportConfig? config;
        try
        {
            config = uri is { Length: > 0 and <= 1024 } ? TransportConfig.Parse(uri) : null;
        }
        catch (ArgumentException)
        {
            config = null;
        }
        if (uri is null || config is null || config.Kind is not ("workspace" or "wsl"))
        {
            _sender.ReplyErrorAs("profile:error", ids, "history:add needs a workspace:// or wsl:// URI");
            return;
        }

        try
        {
            _store.AddHistoryEntry(new ConnectionHistoryEntry
            {
                SourceKind = config.Kind,
                SourceUri = uri,
                UsedAt = DateTime.UtcNow,
            });
            if (config.ConnectionKey is { } key) _remembered?.Opened(key);
            _sender.ReplyAs("history:added", ids, new Dictionary<string, object?> { ["success"] = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleHistoryAdd failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleHistoryClear(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            if (_remembered is { } remembered) remembered.ClearWithHistory();
            else _store.ClearHistory();
            _sender.ReplyAs("history:cleared", ids, new Dictionary<string, object?> { ["success"] = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleHistoryClear failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    // -- Helpers --------------------------------------------------------------

    /// <summary>
    /// Deserializes a ConnectionProfile from a nested property of the payload.
    /// Returns null if the property is missing or cannot be deserialized.
    /// </summary>
    internal static ConnectionProfile? DeserializeProfile(JsonElement payload, string propertyName)
    {
        if (!payload.TryGetProperty(propertyName, out var profileEl))
            return null;

        var id = profileEl.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        var name = profileEl.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
        var transportKind = profileEl.TryGetProperty("transportKind", out var tkEl) ? tkEl.GetString() ?? "" : "";

        return new ConnectionProfile
        {
            Id = id,
            Name = name,
            TransportKind = transportKind,
            Hostname = profileEl.TryGetProperty("hostname", out var hnEl) ? hnEl.GetString() : null,
            Port = profileEl.TryGetProperty("port", out var portEl) ? portEl.GetInt32() : 22,
            Username = profileEl.TryGetProperty("username", out var unEl) ? unEl.GetString() : null,
            Distro = profileEl.TryGetProperty("distro", out var dEl) ? dEl.GetString() : null,
            Container = profileEl.TryGetProperty("container", out var cEl) ? cEl.GetString() : null,
            AuthMethod = profileEl.TryGetProperty("authMethod", out var amEl) ? amEl.GetString() : null,
            IdentityFiles = profileEl.TryGetProperty("identityFiles", out var ifEl) ? ifEl.GetString() : null,
            // Read so the service can refuse it by name. Dropping it here is what turned a
            // profile that named only an alias into "Hostname is required for SSH profiles".
            SshConfigHost = profileEl.TryGetProperty("sshConfigHost", out var schEl) && schEl.ValueKind == JsonValueKind.String
                ? schEl.GetString() : null,
            Color = profileEl.TryGetProperty("color", out var clEl) ? clEl.GetString() : null,
            Icon = profileEl.TryGetProperty("icon", out var icEl) ? icEl.GetString() : null,
            SortOrder = profileEl.TryGetProperty("sortOrder", out var soEl) ? soEl.GetInt32() : 0,
            AlwaysShow = profileEl.TryGetProperty("alwaysShow", out var asEl) && asEl.ValueKind == JsonValueKind.True,
        };
    }

    /// <summary>
    /// The URI a profile connects through: its transport config's own
    /// (<see cref="TransportConfig.Uri"/>), null for local. This was a second, hand-written
    /// mapping beside <see cref="TransportConfigProfileFactory.FromProfile"/>, whose result the
    /// connect computed and threw away; the two disagreed on the scheme, and this one spelled a
    /// profile with no username as <c>workspace://@host:22</c>, an EMPTY user that neither the
    /// SSH config nor the current account then filled in.
    /// </summary>
    internal static string? BuildSourceUri(ConnectionProfile profile)
        => TransportConfigProfileFactory.FromProfile(profile)?.Uri;
}

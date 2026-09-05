using System.Text.Json;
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

    public ProfileMessageHandler(
        MessageSender sender,
        ConnectionProfileService profileService,
        SessionStore store)
    {
        _sender = sender;
        _profileService = profileService;
        _store = store;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register)
    {
        register("profile:list", p => { HandleProfileList(p); return Task.CompletedTask; });
        register("profile:get", p => { HandleProfileGet(p); return Task.CompletedTask; });
        register("profile:create", p => { HandleProfileCreate(p); return Task.CompletedTask; });
        register("profile:update", p => { HandleProfileUpdate(p); return Task.CompletedTask; });
        register("profile:delete", p => { HandleProfileDelete(p); return Task.CompletedTask; });
        register("profile:import-ssh", p => { HandleProfileImportSsh(p); return Task.CompletedTask; });
        register("profile:detect-wsl", HandleDetectWslAsync);
        register("profile:detect-docker", p => { HandleDetectDocker(p); return Task.CompletedTask; });
        register("profile:connect", HandleProfileConnect);

        // desktop:* layout persistence moved to LayoutHandler / LayoutService
        // (authoritative backend ownership of desktop layout).

        register("history:recent", p => { HandleHistoryRecent(p); return Task.CompletedTask; });
        register("history:clear", p => { HandleHistoryClear(p); return Task.CompletedTask; });
    }

    // -- Profile CRUD ---------------------------------------------------------

    private void HandleProfileList(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var profiles = _profileService.GetAll();
            var grouped = profiles
                .GroupBy(p => p.TransportKind, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList());

            _sender.ReplyAs("profile:list:result", ids, new Dictionary<string, object?> { ["profiles"] = profiles, ["grouped"] = grouped });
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

            _sender.ReplyAs("profile:get:result", ids, new Dictionary<string, object?> { ["profile"] = profile });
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
            _sender.ReplyAs("profile:created", ids, new Dictionary<string, object?> { ["profile"] = created });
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
            _sender.ReplyAs("profile:updated", ids, new Dictionary<string, object?> { ["profile"] = updated });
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
            var deleted = _profileService.Delete(id);
            if (!deleted)
            {
                _sender.ReplyErrorAs("profile:error", ids, $"Profile '{id}' not found");
                return;
            }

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

    private void HandleProfileImportSsh(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            _profileService.SyncSshConfigProfiles();
            var profiles = _profileService.GetAll();
            var grouped = profiles
                .GroupBy(p => p.TransportKind, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList());

            _sender.ReplyAs("profile:list:result", ids, new Dictionary<string, object?> { ["profiles"] = profiles, ["grouped"] = grouped });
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
            var distros = await ConnectionProfileService.DetectWslDistrosAsync();
            _sender.ReplyAs("profile:wsl:result", ids, new Dictionary<string, object?> { ["distros"] = distros });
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

            var transport = TransportConfigProfileFactory.FromProfile(profile);

            _store.AddHistoryEntry(new ConnectionHistoryEntry
            {
                ConnectionProfileId = profile.Id,
                SourceKind = profile.TransportKind,
                SourceUri = BuildSourceUri(profile),
                UsedAt = DateTime.UtcNow,
            });

            _sender.ReplyAs("profile:connecting", ids, new Dictionary<string, object?>
            {
                ["profileId"] = profile.Id,
                ["name"] = profile.Name,
                ["transportKind"] = profile.TransportKind,
                ["host"] = BuildSourceUri(profile),
                ["desktopId"] = desktopId,
            });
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

    private void HandleHistoryRecent(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            var limit = payload.TryGetProperty("limit", out var limEl) ? limEl.GetInt32() : 50;
            var entries = _store.GetRecentHistory(limit);
            _sender.ReplyAs("history:recent:result", ids, new Dictionary<string, object?> { ["entries"] = entries });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Log($"[ProfileMessageHandler] HandleHistoryRecent failed: {ex}");
            _sender.ReplyErrorAs("profile:error", ids, ErrorSanitizer.ForClient(ex));
        }
    }

    private void HandleHistoryClear(JsonElement payload)
    {
        var ids = RequestIds.From(payload);
        try
        {
            _store.ClearHistory();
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
            Color = profileEl.TryGetProperty("color", out var clEl) ? clEl.GetString() : null,
            Icon = profileEl.TryGetProperty("icon", out var icEl) ? icEl.GetString() : null,
            SortOrder = profileEl.TryGetProperty("sortOrder", out var soEl) ? soEl.GetInt32() : 0,
        };
    }

    /// <summary>
    /// Builds a source URI string from a connection profile for history tracking.
    /// </summary>
    internal static string? BuildSourceUri(ConnectionProfile profile)
    {
        return profile.TransportKind.ToLowerInvariant() switch
        {
            "ssh" => $"workspace://{profile.Username ?? ""}@{profile.Hostname}:{profile.Port}",
            // "wsl://" with no name, NOT "wsl://default": null means "whichever distro is the
            // default", and wsl.exe expresses that by omitting -d entirely. The literal string
            // "default" is not a distribution name, so it reached wsl.exe as `-d default` and came
            // back "There is no distribution with the supplied name" — about a distro the user had
            // never named. TransportConfig.Parse maps an empty name to Distro = null, which is the
            // representation the transport already understands.
            "wsl" => profile.Distro is { Length: > 0 } distro ? $"wsl://{distro}" : "wsl://",
            "docker" => $"docker://{profile.Container}",
            "local" => null,
            _ => null,
        };
    }
}

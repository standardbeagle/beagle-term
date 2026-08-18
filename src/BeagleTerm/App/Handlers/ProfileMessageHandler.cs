using System.Text.Json;
using BeagleTerm.Pty.Transport;
using BeagleTerm.Store;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// Handles profile:*, desktop:save/restore, and history:* messages for the
/// SQLite-backed session store. Exposes connection profile CRUD, desktop
/// layout persistence, and connection history to the frontend.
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
        register("profile:list", p => { HandleProfileList(); return Task.CompletedTask; });
        register("profile:get", p => { HandleProfileGet(p); return Task.CompletedTask; });
        register("profile:create", p => { HandleProfileCreate(p); return Task.CompletedTask; });
        register("profile:update", p => { HandleProfileUpdate(p); return Task.CompletedTask; });
        register("profile:delete", p => { HandleProfileDelete(p); return Task.CompletedTask; });
        register("profile:import-ssh", p => { HandleProfileImportSsh(); return Task.CompletedTask; });
        register("profile:detect-wsl", _ => HandleDetectWslAsync());
        register("profile:detect-docker", p => { HandleDetectDocker(); return Task.CompletedTask; });
        register("profile:connect", HandleProfileConnect);

        // desktop:* layout persistence moved to LayoutHandler / LayoutService
        // (authoritative backend ownership of desktop layout).

        register("history:recent", p => { HandleHistoryRecent(p); return Task.CompletedTask; });
        register("history:clear", p => { HandleHistoryClear(); return Task.CompletedTask; });
    }

    // -- Profile CRUD ---------------------------------------------------------

    private void HandleProfileList()
    {
        try
        {
            var profiles = _profileService.GetAll();
            var grouped = profiles
                .GroupBy(p => p.TransportKind, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList());

            _sender.Send("profile:list:result", new { profiles, grouped });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleProfileGet(JsonElement payload)
    {
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.Send("profile:error", new { error = "profile:get requires an id" });
            return;
        }

        try
        {
            var profile = _profileService.Get(id);
            if (profile is null)
            {
                _sender.Send("profile:error", new { error = $"Profile '{id}' not found" });
                return;
            }

            _sender.Send("profile:get:result", new { profile });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleProfileCreate(JsonElement payload)
    {
        try
        {
            var profile = DeserializeProfile(payload, "profile");
            if (profile is null)
            {
                _sender.Send("profile:error", new { error = "profile:create requires a profile object" });
                return;
            }

            var created = _profileService.Create(profile);
            _sender.Send("profile:created", new { profile = created });
        }
        catch (ArgumentException ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleProfileUpdate(JsonElement payload)
    {
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.Send("profile:error", new { error = "profile:update requires an id" });
            return;
        }

        try
        {
            var profile = DeserializeProfile(payload, "profile");
            if (profile is null)
            {
                _sender.Send("profile:error", new { error = "profile:update requires a profile object" });
                return;
            }

            var withId = profile with { Id = id };
            var updated = _profileService.Update(withId);
            _sender.Send("profile:updated", new { profile = updated });
        }
        catch (KeyNotFoundException ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
        catch (InvalidOperationException ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleProfileDelete(JsonElement payload)
    {
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.Send("profile:error", new { error = "profile:delete requires an id" });
            return;
        }

        try
        {
            var deleted = _profileService.Delete(id);
            if (!deleted)
            {
                _sender.Send("profile:error", new { error = $"Profile '{id}' not found" });
                return;
            }

            _sender.Send("profile:deleted", new { id });
        }
        catch (InvalidOperationException ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleProfileImportSsh()
    {
        try
        {
            _profileService.SyncSshConfigProfiles();
            var profiles = _profileService.GetAll();
            var grouped = profiles
                .GroupBy(p => p.TransportKind, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList());

            _sender.Send("profile:list:result", new { profiles, grouped });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private async Task HandleDetectWslAsync()
    {
        try
        {
            var distros = await ConnectionProfileService.DetectWslDistrosAsync();
            _sender.Send("profile:wsl:result", new { distros });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleDetectDocker()
    {
        try
        {
            var containers = ConnectionProfileService.DetectDockerContainers();
            _sender.Send("profile:docker:result", new { containers });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private async Task HandleProfileConnect(JsonElement payload)
    {
        var id = payload.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        var desktopId = payload.TryGetProperty("desktopId", out var dEl) ? dEl.GetString() : null;

        if (string.IsNullOrEmpty(id))
        {
            _sender.Send("profile:error", new { error = "profile:connect requires an id" });
            return;
        }

        try
        {
            var profile = _profileService.Get(id);
            if (profile is null)
            {
                _sender.Send("profile:error", new { error = $"Profile '{id}' not found" });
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

            _sender.Send("profile:connecting", new
            {
                profileId = profile.Id,
                name = profile.Name,
                transportKind = profile.TransportKind,
                host = BuildSourceUri(profile),
                desktopId,
            });
        }
        catch (ArgumentException ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    // -- Connection History ----------------------------------------------------

    private void HandleHistoryRecent(JsonElement payload)
    {
        try
        {
            var limit = payload.TryGetProperty("limit", out var limEl) ? limEl.GetInt32() : 50;
            var entries = _store.GetRecentHistory(limit);
            _sender.Send("history:recent:result", new { entries });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
        }
    }

    private void HandleHistoryClear()
    {
        try
        {
            _store.ClearHistory();
            _sender.Send("history:cleared", new { success = true });
        }
        catch (Exception ex)
        {
            _sender.Send("profile:error", new { error = ex.Message });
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

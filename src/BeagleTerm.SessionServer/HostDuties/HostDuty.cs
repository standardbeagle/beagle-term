using System.Text.Json;
using System.Text.Json.Nodes;
using BeagleTerm.Utilities;

namespace BeagleTerm.SessionServer.HostDuties;

/// <summary>off: never looks. report: looks and reports, changes nothing by itself. auto: also does what its rules prove.</summary>
internal enum HostDutyMode { Off, Report, Auto }

/// <summary>
/// The lifecycle of a host duty: work the session server does by itself, again and again, for the host it runs on
/// (<see cref="Leftovers.LeftoverWatch"/> is one). It owns the mode with its environment pin, the settings file, and the
/// periodic pass, which never overlaps another one and is not made by a server whose terminals are in motion (<see cref="Settled"/>). What the
/// duty looks for, what it does and what it says stay with the duty.
/// </summary>
internal sealed class HostDuty : IDisposable
{
    private readonly string _name;
    private readonly string? _settingsPath;
    private readonly TimeProvider _time;
    private readonly Func<bool> _settled;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _alone = new(1, 1);
    private HostDutyMode _mode;
    private HostDutyMode? _savedMode;
    private CancellationTokenSource? _loop;

    /// <param name="name">The duty's word in the server log.</param>
    /// <param name="envMode">What the environment says the mode is; a valid one pins it.</param>
    /// <param name="settingsPath">Where the mode and the duty's own settings are kept; null keeps them in memory only.</param>
    public HostDuty(string name, HostDutyMode defaultMode, string? envMode = null, string? settingsPath = null,
        TimeProvider? time = null, Func<bool>? settled = null)
    {
        _name = name;
        _settingsPath = settingsPath;
        _time = time ?? TimeProvider.System;
        _settled = settled ?? (static () => true);
        Saved = ReadSaved(settingsPath);
        _savedMode = Saved.TryGetProperty("mode", out var saved) && saved.ValueKind == JsonValueKind.String ? ParseMode(saved.GetString()) : null;
        var pinned = ParseMode(envMode);
        PinnedByEnvironment = pinned is not null;
        _mode = pinned ?? _savedMode ?? defaultMode;
    }

    /// <summary>The settings file as it was when this server started: an object, empty when there is none or it cannot be read.</summary>
    public JsonElement Saved { get; }

    /// <summary>Adds the duty's own settings to what <see cref="SaveAsync"/> writes beside the mode.</summary>
    public Action<JsonObject>? AddSettings { get; init; }

    /// <summary>Set when the environment fixes the mode: <see cref="SetModeAsync"/> then refuses.</summary>
    public bool PinnedByEnvironment { get; }

    public HostDutyMode Mode { get { lock (_gate) return _mode; } }

    /// <summary>The periodic pass has been started: this is the real daemon, not an in-process test daemon.</summary>
    public bool Started { get { lock (_gate) return _loop is not null; } }

    /// <summary>
    /// This server knows which terminals of its host run: it has taken over all it was to take over, and hands none on. While it
    /// does not, "not one of mine" proves nothing, so a duty that judges by the terminals asks this again AFTER it read them.
    /// </summary>
    public bool Settled => _settled();

    internal static HostDutyMode? ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "off" or "0" or "false" => HostDutyMode.Off,
        "report" => HostDutyMode.Report,
        "auto" or "on" or "1" or "true" => HostDutyMode.Auto,
        _ => null,
    };

    internal static string Wire(HostDutyMode mode) => mode.ToString().ToLowerInvariant();

    /// <summary>Changes the mode and saves it for this instance. False when the environment pins it.</summary>
    public async Task<bool> SetModeAsync(HostDutyMode mode, CancellationToken ct = default)
    {
        if (PinnedByEnvironment) return false;
        lock (_gate) { _mode = mode; _savedMode = mode; }
        Log($"mode set to {Wire(mode)}");
        if (!await SaveAsync(ct).ConfigureAwait(false)) Log("the mode was not saved; it holds until the server restarts");
        return true;
    }

    /// <summary>Writes the mode a person chose (absent: the default) and the duty's own settings.</summary>
    public async Task<bool> SaveAsync(CancellationToken ct = default)
    {
        if (_settingsPath is not { } path) return true;
        var settings = new JsonObject();
        lock (_gate)
            if (_savedMode is { } mode) settings["mode"] = Wire(mode);
        AddSettings?.Invoke(settings);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await AtomicFile.WriteAllTextAsync(path, settings.ToJsonString(), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"settings were not saved ({ex.GetType().Name})");
            return false;
        }
    }

    private static JsonElement ReadSaved(string? path)
    {
        if (path is not null && File.Exists(path))
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc.RootElement.Clone();
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return JsonSerializer.SerializeToElement(new JsonObject());
    }

    /// <summary>Starts the periodic pass on a background loop. The real daemon only: never an in-process test daemon.</summary>
    public void Start(TimeSpan interval, Func<CancellationToken, Task> pass)
    {
        CancellationToken token;
        lock (_gate)
        {
            if (_loop is not null) return;
            _loop = new CancellationTokenSource();
            token = _loop.Token;
        }
        _ = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(interval, _time);
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (!await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) return;
                    if (Mode != HostDutyMode.Off && Settled) await pass(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { Log($"sweep failed: {ex.GetType().Name}: {ex.Message}"); }
            }
        }, CancellationToken.None);
    }

    /// <summary>Runs one pass while no other pass of this duty runs, whoever asked for it.</summary>
    public async Task<T> AloneAsync<T>(Func<Task<T>> pass, CancellationToken ct)
    {
        await _alone.WaitAsync(ct).ConfigureAwait(false);
        try { return await pass().ConfigureAwait(false); }
        finally { _alone.Release(); }
    }

    private void Log(string text) => ServerLog.Log($"{_name}: {text}", _name);

    public void Dispose()
    {
        CancellationTokenSource? loop;
        lock (_gate) { loop = _loop; _loop = null; }
        loop?.Cancel();
        loop?.Dispose();
    }
}

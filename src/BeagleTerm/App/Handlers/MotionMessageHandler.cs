using System.Text.Json;
using BeagleTerm.Motion;
using BeagleTerm.Utilities;

namespace BeagleTerm.App.Handlers;

/// <summary>
/// The window's motion tier (<see cref="MotionTierDecider"/>). The page says its two facts — the user's Motion setting
/// and <c>prefers-reduced-motion</c> — with <c>motion:input {preference, reducedMotion}</c>, on start and whenever they
/// change; this samples the machine's (<see cref="MotionFactSource"/>) every <see cref="SampleEvery"/>, decides, and
/// sends <c>motion:tier {tier, reasons}</c> when the answer changes (and in answer to every input). The page sets
/// <c>data-motion</c> from it and decides nothing.
///
/// <para>Nothing is sampled until a page has spoken, so a router with no window costs nothing.</para>
/// </summary>
internal sealed class MotionMessageHandler : IMessageHandler, IDisposable
{
    internal const string InputMethod = "motion:input";
    internal const string TierMessage = "motion:tier";
    internal static readonly TimeSpan SampleEvery = TimeSpan.FromSeconds(5);

    private readonly MessageSender _sender;
    private readonly Func<DateTime, MotionFacts> _facts;
    private readonly TimeProvider _time;
    private readonly MotionTierDecider _decider = new();
    private readonly object _lock = new();
    private MotionPageFacts _page = new();
    private ITimer? _timer;
    private string? _lastSent;
    private bool _disposed;

    public MotionMessageHandler(MessageSender sender, Func<DateTime, MotionFacts>? facts = null, TimeProvider? time = null)
    {
        _sender = sender;
        _facts = facts ?? MotionFactSource.Shared.Sample;
        _time = time ?? TimeProvider.System;
    }

    public void Register(Action<string, Func<JsonElement, Task>> register) => register(InputMethod, HandleInputAsync);

    internal Task HandleInputAsync(JsonElement payload)
    {
        var preference = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("preference", out var p) && p.ValueKind == JsonValueKind.String
            ? MotionTierWire.ParsePreference(p.GetString()) : MotionPreference.Auto;
        var reduced = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("reducedMotion", out var r) && r.ValueKind == JsonValueKind.True;
        lock (_lock)
        {
            if (_disposed) return Task.CompletedTask;
            _page = new MotionPageFacts(preference, reduced);
            _timer ??= _time.CreateTimer(CallbackGuard.ForTimer("motion sample", m => DiagnosticLog.Log(m), () => Tick(force: false), _time), null, SampleEvery, SampleEvery);
        }
        Tick(force: true);
        return Task.CompletedTask;
    }

    /// <summary>One sample and decision; sends when the answer moved, or always when <paramref name="force"/>.</summary>
    internal void Tick(bool force)
    {
        string? frame = null;
        Dictionary<string, object?>? payload = null;
        lock (_lock)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow().UtcDateTime;
            MotionFacts facts;
            try { facts = _facts(now); }
            catch (Exception ex)
            {
                DiagnosticLog.Log($"[motion] sample failed: {ex.GetType().Name}");
                facts = MotionFacts.None;
            }
            var tier = _decider.Decide(facts, _page, now);
            var reasons = _decider.Reasons.Where(r => r != "settling").ToArray();
            frame = MotionTierWire.Name(tier) + "|" + string.Join(",", reasons);
            if (!force && frame == _lastSent) return;
            if (frame != _lastSent)
                DiagnosticLog.Log($"[motion] tier {MotionTierWire.Name(tier)}{(reasons.Length > 0 ? $" ({string.Join(", ", reasons)})" : "")}");
            _lastSent = frame;
            payload = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["tier"] = MotionTierWire.Name(tier),
                ["reasons"] = reasons,
            };
        }
        _sender.Send(TierMessage, payload);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }
}

using System.Text.Json;

namespace BeagleTerm.Acp;

/// <summary>
/// An ACP agent's settings (model, mode, thinking level, approval preset ...) as the agent reports
/// them, and how each one is changed. Pure: no connection, so every rule here is testable from the
/// JSON an agent actually sent.
///
/// <para>
/// ACP has three ways to report a setting, of different ages, and agents mix them:
/// </para>
/// <list type="bullet">
///   <item><c>configOptions</c> (stable, preferred): selects and booleans, set with
///   <c>session/set_config_option</c>. Copilot CLI, agy, opencode and codex-acp all send these
///   (probed 2026-12-12), including model, mode and thinking level.</item>
///   <item><c>modes</c> (older; the spec says it will be removed): <c>currentModeId</c> +
///   <c>availableModes</c>, set with <c>session/set_mode</c>, changed by the agent with a
///   <c>current_mode_update</c>.</item>
///   <item><c>models</c> (unstable): <c>currentModelId</c> + <c>availableModels</c>, set with
///   <c>session/set_model</c>.</item>
/// </list>
/// <para>
/// The spec's rule is that a client that understands <c>configOptions</c> uses them and ignores the
/// rest; agents send both while the old ones are being retired, and keep them in step. That is
/// followed per category: a <c>modes</c> block becomes a setting only when no config option has
/// category <c>mode</c>, a <c>models</c> block only when none has category <c>model</c>. So an agent
/// that reports its mode only the old way still gets a mode picker, and one that reports it both
/// ways gets one picker, not two that drift.
/// </para>
/// </summary>
public static class AcpSessionSettings
{
    /// <summary>The id given to a setting built from the <c>modes</c> block.</summary>
    public const string SessionModeId = "session-mode";

    /// <summary>The id given to a setting built from the <c>models</c> block.</summary>
    public const string SessionModelId = "session-model";

    /// <summary>
    /// What this client tells the agent at <c>initialize</c> under <c>session</c>: it renders boolean
    /// config options (an agent must not send one to a client that did not say so — codex-acp's
    /// "fast mode" toggle is one, and was invisible before), and it shows compaction
    /// (<c>compaction_update</c>, which an agent sends only to a client that asked for it).
    /// </summary>
    public static object ClientCapability => new
    {
        configOptions = new { boolean = new { } },
        compaction = new { },
    };

    /// <summary>
    /// The settings in a <c>session/new</c> or <c>session/load</c> result: its <c>configOptions</c>,
    /// plus a <c>modes</c> or <c>models</c> block where no config option covers that category.
    /// </summary>
    public static IReadOnlyList<AcpConfigOption> FromSessionResult(JsonElement result)
    {
        var options = ParseConfigOptions(result).ToList();
        if (result.ValueKind != JsonValueKind.Object) return options;

        if (!HasCategory(options, "mode") && ParseModes(result) is { } mode)
            options.Add(mode);
        if (!HasCategory(options, "model") && ParseModels(result) is { } model)
            options.Add(model);
        return options;
    }

    /// <summary>
    /// The settings after a <c>config_option_update</c> (or a <c>session/set_config_option</c> result,
    /// which carries the full list too). Settings that came from <c>modes</c> / <c>models</c> are kept
    /// unless the new list now covers their category: the update speaks for config options only.
    /// Null when the source carries no <c>configOptions</c> list at all.
    /// </summary>
    public static IReadOnlyList<AcpConfigOption>? AfterConfigUpdate(
        IReadOnlyList<AcpConfigOption> current, JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object
            || !source.TryGetProperty("configOptions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return null;

        var updated = ParseConfigOptions(source).ToList();
        foreach (var legacy in current.Where(o => o.Source != AcpSettingSource.ConfigOption))
        {
            if (!HasCategory(updated, legacy.Category)) updated.Add(legacy);
        }
        return updated;
    }

    /// <summary>
    /// The settings after a <c>current_mode_update</c>, or null when it changes nothing shown (no
    /// <c>modes</c>-sourced setting: then the agent's <c>config_option_update</c> carries the change).
    /// </summary>
    public static IReadOnlyList<AcpConfigOption>? AfterModeUpdate(
        IReadOnlyList<AcpConfigOption> current, JsonElement update)
    {
        var modeId = GetString(update, "currentModeId") ?? GetString(update, "modeId");
        if (modeId is null) return null;
        return WithCurrentValue(current, AcpSettingSource.SessionMode, modeId);
    }

    /// <summary>
    /// The settings once the agent accepted <paramref name="value"/> for a setting changed by
    /// <c>session/set_mode</c> or <c>session/set_model</c>, whose results carry no state: the
    /// accepted request IS the confirmation.
    /// </summary>
    public static IReadOnlyList<AcpConfigOption>? AfterAccepted(
        IReadOnlyList<AcpConfigOption> current, string optionId, string value)
    {
        var option = current.FirstOrDefault(o => o.Id == optionId);
        if (option is null || option.Source == AcpSettingSource.ConfigOption) return null;
        return WithCurrentValue(current, option.Source, value);
    }

    /// <summary>
    /// The request that changes one setting: <c>session/set_config_option</c> for a config option
    /// (with <c>type: "boolean"</c> and a JSON boolean for a boolean one, as the spec requires),
    /// <c>session/set_mode</c> / <c>session/set_model</c> for the older blocks. The client sends every
    /// value as text; a boolean that is not <c>true</c>/<c>false</c> is refused here rather than sent.
    /// </summary>
    public static (string Method, object Params) SetRequest(
        IReadOnlyList<AcpConfigOption> current, string agentSessionId, string optionId, string value)
    {
        var option = current.FirstOrDefault(o => o.Id == optionId);
        switch (option?.Source)
        {
            case AcpSettingSource.SessionMode:
                return ("session/set_mode", new { sessionId = agentSessionId, modeId = value });
            case AcpSettingSource.SessionModel:
                return ("session/set_model", new { sessionId = agentSessionId, modelId = value });
        }

        if (option?.Type == "boolean")
        {
            if (!bool.TryParse(value, out var flag))
                throw new AcpUserFacingException($"'{optionId}' is an on/off setting; '{value}' is neither.");
            return ("session/set_config_option",
                new { sessionId = agentSessionId, configId = optionId, type = "boolean", value = flag });
        }

        // An option this session never reported is still sent as asked: the agent stays the judge,
        // and its refusal names the problem better than a guess here would.
        return ("session/set_config_option", new { sessionId = agentSessionId, configId = optionId, value });
    }

    /// <summary>
    /// Reads a <c>configOptions</c> array. Unknown shapes yield what could be read rather than
    /// throwing: a malformed block must not take down an otherwise working session, and agents that
    /// report no options are legitimate. Grouped select values (<c>{group, name, options}</c>) are
    /// flattened, each value keeping its group's name.
    /// </summary>
    public static IReadOnlyList<AcpConfigOption> ParseConfigOptions(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object
            || !source.TryGetProperty("configOptions", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];

        var result = new List<AcpConfigOption>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            if (GetString(el, "id") is not { Length: > 0 } id) continue;

            var choices = new List<AcpConfigOptionChoice>();
            if (el.TryGetProperty("options", out var optArr) && optArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var opt in optArr.EnumerateArray())
                {
                    if (opt.ValueKind != JsonValueKind.Object) continue;
                    if (opt.TryGetProperty("options", out var grouped) && grouped.ValueKind == JsonValueKind.Array)
                    {
                        var groupName = GetString(opt, "name") ?? GetString(opt, "group");
                        foreach (var inner in grouped.EnumerateArray())
                        {
                            if (ParseChoice(inner, groupName) is { } c) choices.Add(c);
                        }
                        continue;
                    }
                    if (ParseChoice(opt, null) is { } choice) choices.Add(choice);
                }
            }

            result.Add(new AcpConfigOption
            {
                Id = id,
                Name = GetString(el, "name"),
                Description = GetString(el, "description"),
                Category = GetString(el, "category"),
                Type = GetString(el, "type"),
                // A boolean or number is still a value; JSON text renders it ("true", "false", "3").
                CurrentValue = el.TryGetProperty("currentValue", out var curEl)
                    ? curEl.ValueKind switch
                    {
                        JsonValueKind.String => curEl.GetString(),
                        JsonValueKind.Null or JsonValueKind.Undefined => null,
                        _ => curEl.GetRawText(),
                    }
                    : null,
                Options = choices,
            });
        }
        return result;
    }

    private static AcpConfigOptionChoice? ParseChoice(JsonElement opt, string? group)
    {
        if (opt.ValueKind != JsonValueKind.Object) return null;
        if (GetString(opt, "value") is not { } value) return null;
        return new AcpConfigOptionChoice
        {
            Value = value,
            Name = GetString(opt, "name"),
            Description = GetString(opt, "description"),
            Group = group,
        };
    }

    private static AcpConfigOption? ParseModes(JsonElement result)
    {
        if (!result.TryGetProperty("modes", out var modes) || modes.ValueKind != JsonValueKind.Object) return null;
        var choices = ReadChoices(modes, "availableModes", "id");
        if (choices.Count == 0) return null;
        return new AcpConfigOption
        {
            Id = SessionModeId,
            Name = "Mode",
            Category = "mode",
            Type = "select",
            CurrentValue = GetString(modes, "currentModeId"),
            Options = choices,
            Source = AcpSettingSource.SessionMode,
        };
    }

    private static AcpConfigOption? ParseModels(JsonElement result)
    {
        if (!result.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object) return null;
        var choices = ReadChoices(models, "availableModels", "modelId");
        if (choices.Count == 0) return null;
        return new AcpConfigOption
        {
            Id = SessionModelId,
            Name = "Model",
            Category = "model",
            Type = "select",
            CurrentValue = GetString(models, "currentModelId"),
            Options = choices,
            Source = AcpSettingSource.SessionModel,
        };
    }

    private static List<AcpConfigOptionChoice> ReadChoices(JsonElement block, string listName, string idName)
    {
        var choices = new List<AcpConfigOptionChoice>();
        if (!block.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array) return choices;
        foreach (var item in list.EnumerateArray())
        {
            if (GetString(item, idName) is not { Length: > 0 } value) continue;
            choices.Add(new AcpConfigOptionChoice
            {
                Value = value,
                Name = GetString(item, "name"),
                Description = GetString(item, "description"),
            });
        }
        return choices;
    }

    private static IReadOnlyList<AcpConfigOption>? WithCurrentValue(
        IReadOnlyList<AcpConfigOption> current, AcpSettingSource source, string value)
    {
        var changed = false;
        var next = current.Select(o =>
        {
            if (o.Source != source || o.CurrentValue == value) return o;
            changed = true;
            return o with { CurrentValue = value };
        }).ToList();
        return changed ? next : null;
    }

    private static bool HasCategory(IEnumerable<AcpConfigOption> options, string? category)
        => category is not null && options.Any(o => o.Source == AcpSettingSource.ConfigOption && o.Category == category);

    private static string? GetString(JsonElement el, string prop)
        => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}

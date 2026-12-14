using System.Text.Json;
using BeagleTerm.Acp;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>
/// An agent's settings as it reports them, and the request that changes each one. The JSON is
/// trimmed from what the built-in agents sent on 2026-12-12 (copilot --acp, agy acp, opencode acp,
/// codex-acp): all four report model, mode and thinking level as config options, and two of them
/// also send the older <c>modes</c> / <c>models</c> blocks beside them.
/// </summary>
public class AcpSessionSettingsTests
{
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void ConfigOptions_ThatCoverModeAndModel_HideTheOlderBlocks()
    {
        // agy: model/mode as config options AND as modes/models. One picker each, never two.
        var result = Json("""
        {"sessionId":"s","models":{"currentModelId":"g-high","availableModels":[{"modelId":"g-high","name":"G (High)"}]},
         "modes":{"currentModeId":"default","availableModes":[{"id":"default","name":"Default"},{"id":"plan","name":"Plan"}]},
         "configOptions":[
           {"id":"model","name":"Model","category":"model","type":"select","currentValue":"g","options":[{"value":"g","name":"G"}]},
           {"id":"mode","name":"Mode","category":"mode","type":"select","currentValue":"default","options":[{"value":"default","name":"Default"},{"value":"plan","name":"Plan"}]}]}
        """);

        var settings = AcpSessionSettings.FromSessionResult(result);

        Assert.Equal(["model", "mode"], settings.Select(s => s.Id));
        Assert.All(settings, s => Assert.Equal(AcpSettingSource.ConfigOption, s.Source));
    }

    [Fact]
    public void ModesAndModels_WithoutConfigOptions_BecomeSettings()
    {
        var result = Json("""
        {"sessionId":"s",
         "modes":{"currentModeId":"agent","availableModes":[{"id":"agent","name":"Agent"},{"id":"ask","name":"Ask","description":"Read only"}]},
         "models":{"currentModelId":"m1","availableModels":[{"modelId":"m1","name":"One"},{"modelId":"m2"}]}}
        """);

        var settings = AcpSessionSettings.FromSessionResult(result);

        var mode = Assert.Single(settings, s => s.Category == "mode");
        Assert.Equal(AcpSessionSettings.SessionModeId, mode.Id);
        Assert.Equal("agent", mode.CurrentValue);
        Assert.Equal(AcpSettingSource.SessionMode, mode.Source);
        Assert.Equal("Read only", mode.Options[1].Description);

        var model = Assert.Single(settings, s => s.Category == "model");
        Assert.Equal("m1", model.CurrentValue);
        Assert.Equal(["m1", "m2"], model.Options.Select(o => o.Value));
    }

    [Fact]
    public void BooleanOption_IsReadAsText_AndSetAsABoolean()
    {
        // codex-acp's fast mode, sent only to a client that advertised boolean support.
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"configOptions":[{"id":"fast-mode","name":"Fast mode","category":"model_config","type":"boolean","currentValue":false}]}
        """));

        Assert.Equal("false", Assert.Single(settings).CurrentValue);

        var (method, parameters) = AcpSessionSettings.SetRequest(settings, "agent-s", "fast-mode", "true");
        Assert.Equal("session/set_config_option", method);
        Assert.Equal("""{"sessionId":"agent-s","configId":"fast-mode","type":"boolean","value":true}""",
            JsonSerializer.Serialize(parameters));
    }

    [Fact]
    public void BooleanOption_RefusesAValueThatIsNotOnOrOff()
    {
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"configOptions":[{"id":"fast","type":"boolean","currentValue":true}]}
        """));

        Assert.Throws<AcpUserFacingException>(() => AcpSessionSettings.SetRequest(settings, "a", "fast", "maybe"));
    }

    [Fact]
    public void GroupedValues_AreFlattenedWithTheirGroupName()
    {
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"configOptions":[{"id":"model","type":"select","currentValue":"a/1","options":[
          {"group":"a","name":"Provider A","options":[{"value":"a/1","name":"One"},{"value":"a/2"}]},
          {"group":"b","name":"Provider B","options":[{"value":"b/1"}]}]}]}
        """));

        var choices = Assert.Single(settings).Options;
        Assert.Equal(["a/1", "a/2", "b/1"], choices.Select(c => c.Value));
        Assert.Equal(["Provider A", "Provider A", "Provider B"], choices.Select(c => c.Group));
    }

    [Fact]
    public void SetRequest_UsesTheMethodTheSettingCameFrom()
    {
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"modes":{"currentModeId":"a","availableModes":[{"id":"a","name":"A"},{"id":"b","name":"B"}]},
         "models":{"currentModelId":"m","availableModels":[{"modelId":"m"},{"modelId":"n"}]},
         "configOptions":[{"id":"effort","category":"thought_level","type":"select","currentValue":"low","options":[{"value":"low"}]}]}
        """));

        Assert.Equal("""{"sessionId":"x","modeId":"b"}""",
            Serialize(AcpSessionSettings.SetRequest(settings, "x", AcpSessionSettings.SessionModeId, "b"), "session/set_mode"));
        Assert.Equal("""{"sessionId":"x","modelId":"n"}""",
            Serialize(AcpSessionSettings.SetRequest(settings, "x", AcpSessionSettings.SessionModelId, "n"), "session/set_model"));
        Assert.Equal("""{"sessionId":"x","configId":"effort","value":"high"}""",
            Serialize(AcpSessionSettings.SetRequest(settings, "x", "effort", "high"), "session/set_config_option"));
    }

    private static string Serialize((string Method, object Params) request, string expectedMethod)
    {
        Assert.Equal(expectedMethod, request.Method);
        return JsonSerializer.Serialize(request.Params);
    }

    [Fact]
    public void AcceptedModeChange_UpdatesTheSetting_ConfigOptionsWaitForTheAgent()
    {
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"modes":{"currentModeId":"a","availableModes":[{"id":"a"},{"id":"b"}]},
         "configOptions":[{"id":"model","category":"model","type":"select","currentValue":"m","options":[{"value":"m"}]}]}
        """));

        var after = AcpSessionSettings.AfterAccepted(settings, AcpSessionSettings.SessionModeId, "b");
        Assert.Equal("b", Assert.Single(after!, s => s.Id == AcpSessionSettings.SessionModeId).CurrentValue);

        // A config option's set reply carries the agent's own list; nothing is assumed from the request.
        Assert.Null(AcpSessionSettings.AfterAccepted(settings, "model", "other"));
    }

    [Fact]
    public void CurrentModeUpdate_MovesAModesSetting_AndIgnoresAConfigOptionMode()
    {
        var legacy = AcpSessionSettings.FromSessionResult(Json("""
        {"modes":{"currentModeId":"a","availableModes":[{"id":"a"},{"id":"plan"}]}}
        """));
        var moved = AcpSessionSettings.AfterModeUpdate(legacy, Json("""{"sessionUpdate":"current_mode_update","currentModeId":"plan"}"""));
        Assert.Equal("plan", Assert.Single(moved!).CurrentValue);

        var modern = AcpSessionSettings.FromSessionResult(Json("""
        {"configOptions":[{"id":"mode","category":"mode","type":"select","currentValue":"a","options":[{"value":"a"}]}]}
        """));
        Assert.Null(AcpSessionSettings.AfterModeUpdate(modern, Json("""{"currentModeId":"plan"}""")));
    }

    [Fact]
    public void ConfigUpdate_KeepsOlderSettingsItDoesNotCover()
    {
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"modes":{"currentModeId":"a","availableModes":[{"id":"a"}]},
         "configOptions":[{"id":"model","category":"model","type":"select","currentValue":"m","options":[{"value":"m"},{"value":"n"}]}]}
        """));

        var after = AcpSessionSettings.AfterConfigUpdate(settings, Json("""
        {"sessionUpdate":"config_option_update","configOptions":[{"id":"model","category":"model","type":"select","currentValue":"n","options":[{"value":"m"},{"value":"n"}]}]}
        """));

        Assert.NotNull(after);
        Assert.Equal("n", after!.Single(s => s.Id == "model").CurrentValue);
        Assert.Contains(after, s => s.Id == AcpSessionSettings.SessionModeId);

        // A reply with no configOptions at all says nothing about them.
        Assert.Null(AcpSessionSettings.AfterConfigUpdate(settings, Json("{}")));
    }

    [Fact]
    public void MalformedBlocks_YieldWhatCouldBeRead()
    {
        var settings = AcpSessionSettings.FromSessionResult(Json("""
        {"configOptions":[42,{"name":"no id"},{"id":"ok","type":"select","options":[1,{"name":"no value"},{"value":"v"}]}],
         "modes":"nonsense","models":{"availableModels":"nope"}}
        """));

        var only = Assert.Single(settings);
        Assert.Equal("ok", only.Id);
        Assert.Equal(["v"], only.Options.Select(o => o.Value));
    }

    [Fact]
    public void ClientCapability_AdvertisesBooleanSettingsAndCompaction()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(AcpSessionSettings.ClientCapability);
        Assert.Equal("{\"configOptions\":{\"boolean\":{}},\"compaction\":{}}", json);
    }
}

using BeagleTerm.Acp;
using BeagleTerm.SessionServer;
using BeagleTerm.Tests.Helpers;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeagleTerm.Tests.AcpCommand;

/// <summary>What an ACP agent said it takes, kept for a picker that is shown before it runs again.</summary>
public sealed class AcpAgentSettingsTests
{
    private static AcpConfigOption Option(string category, params string[] values) =>
        new() { Id = category + "-id", Name = category, Category = category, CurrentValue = "", Options = [.. values.Select(v => new AcpConfigOptionChoice { Value = v, Name = v })] };

    [Fact]
    public void ItsModelsAndEfforts_AreKept_AndAgentsThatSaidNothingTakeNothingBack()
    {
        var dir = Path.Combine(TestTemp.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "acp-agents.db");
        var said = AcpAgentSettings.From([Option("mode", "plan"), Option("model", "a", "a", "bad\nname", new string('x', 200), "b"), Option("thought_level", "low")]);
        Assert.Equal(["a", "b"], said.Models);
        Assert.Equal(["low"], said.Efforts);
        Assert.Equal("model-id", AcpAgentSettings.IdOf([Option("model", "a")], AcpAgentSettings.ModelCategory));

        var store = new AcpLastAgentStore(path);
        Assert.Empty(store.SettingsOf("codex").Models);
        store.RecordSettings("codex", said);
        store.RecordSettings("codex", AcpAgentSettings.From(null));

        var later = new AcpLastAgentStore(path);
        Assert.Equal(["a", "b"], later.SettingsOf("codex").Models);
        Assert.Equal(["low"], later.SettingsOf("codex").Efforts);
    }

    [Fact]
    public void SettingsThatCannotBeRead_TakeNothingElseWithThem()
    {
        var dir = Path.Combine(TestTemp.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "acp-agents.db");
        var store = new AcpLastAgentStore(path);
        store.Record("key:web", "codex");
        store.RecordSettings("codex", new(["a"], []));
        store.RecordSettings("agy", new(["b"], []));
        using (var db = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var damage = db.CreateCommand();
            damage.CommandText = "UPDATE agent_settings SET settings = '{' WHERE agent_id = 'codex'";
            Assert.Equal(1, damage.ExecuteNonQuery());
        }

        var later = new AcpLastAgentStore(path);
        Assert.True(later.IsPersistent);
        Assert.Equal("codex", later.Get("key:web"));
        Assert.Empty(later.SettingsOf("codex").Models);
        Assert.Equal(["b"], later.SettingsOf("agy").Models);
    }
}

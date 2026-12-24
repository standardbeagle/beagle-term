using System.Text.Json;
using BeagleTerm.SessionServer;
using Xunit;

namespace BeagleTerm.Tests.Sessions;

/// <summary>
/// An idle pool thread of the daemon and of its relays sleeps at once instead of spinning first. The runtime reads it
/// from the runtimeconfig.json built beside the daemon, so that file is what is looked at: a misspelt name is ignored in silence.
/// </summary>
public sealed class DaemonPoolSettingsTests
{
    [Fact]
    public void TheBuiltRuntimeConfig_TellsIdlePoolThreadsNotToSpin()
    {
        var config = Path.ChangeExtension(typeof(ServerClient).Assembly.Location, ".runtimeconfig.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(config));
        var value = doc.RootElement.GetProperty("runtimeOptions").GetProperty("configProperties")
            .GetProperty("System.Threading.ThreadPool.UnfairSemaphoreSpinLimit");
        Assert.Equal(0, value.GetInt32());
    }
}

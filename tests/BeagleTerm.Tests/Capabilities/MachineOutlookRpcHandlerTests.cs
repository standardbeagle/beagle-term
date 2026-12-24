using System.Text;
using System.Text.Json;
using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer;
using BeagleTerm.SessionServer.Capabilities.MachineOutlook;
using BeagleTerm.Terminal;
using BeagleTerm.Tests.Helpers;
using Xunit;

namespace BeagleTerm.Tests.Capabilities;

/// <summary><c>machines.outlook</c> answers for any computer: what schedules here says what it knows, else the computer measures itself.</summary>
public sealed class MachineOutlookRpcHandlerTests
{
    private sealed class Source(MachineOutlookReading? reading) : IMachineOutlookSource
    {
        public MachineOutlookReading? Read() => reading;
    }

    private static async Task<JsonElement> Ask(MachineOutlookRpcHandler handler)
    {
        var output = new MemoryStream();
        await using var client = new ServerClient(new StreamReader(new MemoryStream()), new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true });
        await handler.HandleAsync("machines.outlook", client, new JsonRpcRequest(1, "machines.outlook", null), CancellationToken.None).WaitAsync(TestTimeouts.Hang);
        return JsonDocument.Parse(output.ToArray()).RootElement.GetProperty("result").Clone();
    }

    private static HostResourcesResponse Laptop(double? used) => new("laptop", "linux", null, 8, 16384, used, 6144, 5, [], null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithNothingThatSchedules_ItIsThisComputer(bool registered)
    {
        var result = await Ask(new MachineOutlookRpcHandler { Source = registered ? new Source(null) : null, Measure = _ => Task.FromResult(Laptop(1.5)) });
        Assert.False(result.GetProperty("schedules").GetBoolean());
        var machine = Assert.Single(result.GetProperty("machines").EnumerateArray());
        Assert.Equal(("laptop", "ok", 8d, 6.5, 10240L), (machine.GetProperty("name").GetString(), machine.GetProperty("state").GetString(),
            machine.GetProperty("cores").GetDouble(), machine.GetProperty("freeCores").GetDouble(), machine.GetProperty("freeMemMb").GetInt64()));
    }

    [Fact]
    public async Task WhatCouldNotBeMeasured_IsLeftOut_NotZero()
    {
        var result = await Ask(new MachineOutlookRpcHandler { Measure = _ => Task.FromResult(Laptop(null)) });
        Assert.False(result.GetProperty("machines")[0].TryGetProperty("freeCores", out _));
    }

    [Fact]
    public async Task ASource_AnswersInItsPlace()
    {
        var machine = new OutlookMachine("big", OutlookMachineStates.Away, "asleep", null, 32, null, null, null, [new OutlookRun("r", "waiting", "suite")], 1, []);
        var result = await Ask(new MachineOutlookRpcHandler { Source = new Source(new([machine], "note")), Measure = _ => throw new InvalidOperationException("not asked") });
        Assert.True(result.GetProperty("schedules").GetBoolean());
        Assert.Equal("note", result.GetProperty("text").GetString());
        Assert.Equal("suite", result.GetProperty("machines")[0].GetProperty("runs")[0].GetProperty("label").GetString());
    }
}

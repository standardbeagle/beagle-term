using System.Globalization;
using System.Text.Json;
using BeagleTerm.SessionServer.Fleet;
using Xunit;

namespace BeagleTerm.Tests.Fleet;

/// <summary>
/// When a run is expected to end or start (<see cref="FleetEstimates"/>): only from its own history, never invented — a
/// run with no prediction, too few runs behind it, or an unknown run ahead in line gets no estimate.
/// </summary>
public sealed class FleetEstimatesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T12:00:00Z", CultureInfo.InvariantCulture);

    private static FleetAllocationWire Run(string id, string state, int? position = null, double? wall = null, int? runs = null, int admittedMinutesAgo = 0) =>
        new(id, "build-a", "default", "test", state, null, null, new Dictionary<string, string>(),
            null, null, null, null, 2, 2048, null, null, null,
            Now.AddMinutes(-admittedMinutesAgo - 1).ToUnixTimeMilliseconds(),
            state == "waiting" ? null : Now.AddMinutes(-admittedMinutesAgo).ToUnixTimeMilliseconds(), position,
            Hold: false, Service: false, Exclusive: false, "tman", PredictedWallSeconds: wall, PredictedRuns: runs);

    private static long At(int minutes) => Now.AddMinutes(minutes).ToUnixTimeMilliseconds();

    [Fact]
    public void ARunningRun_EndsAtItsAdmissionPlusItsUsualLength()
    {
        var out_ = FleetEstimates.Apply([Run("r", "running", wall: 11 * 60, runs: 32, admittedMinutesAgo: 9)], Now);
        Assert.Equal(At(2), out_[0].EstimatedEndAt);
    }

    [Fact]
    public void NoHistory_OrTooLittle_OrPastItsUsualLength_GivesNoEstimate()
    {
        var out_ = FleetEstimates.Apply([
            Run("none", "running"),
            Run("few", "running", wall: 600, runs: FleetEstimates.MinRuns - 1),
            Run("over", "running", wall: 60, runs: 10, admittedMinutesAgo: 5),
        ], Now);
        Assert.All(out_, a => Assert.Null(a.EstimatedEndAt));
    }

    [Fact]
    public void TmansOwnEnd_IsTakenOnlyWhileTheRunsHistorySpeaks()
    {
        // tman gives a run with no history, or past its usual length, its own age again as the rest: an end that never comes nearer.
        var out_ = FleetEstimates.Apply([
            Run("known", "running", wall: 600, runs: 10, admittedMinutesAgo: 1) with { EstimatedEndAt = At(3) },
            Run("none", "running", admittedMinutesAgo: 5) with { EstimatedEndAt = At(5) },
            Run("few", "running", wall: 600, runs: FleetEstimates.MinRuns - 1, admittedMinutesAgo: 5) with { EstimatedEndAt = At(5) },
            Run("over", "running", wall: 60, runs: 10, admittedMinutesAgo: 5) with { EstimatedEndAt = At(5) },
        ], Now);
        Assert.Equal(At(3), out_.Single(a => a.Id == "known").EstimatedEndAt);
        Assert.All(out_.Where(a => a.Id != "known"), a => Assert.Null(a.EstimatedEndAt));
        Assert.Null(out_.Single(a => a.Id == "few").PredictedWallSeconds);
        Assert.Equal(60, out_.Single(a => a.Id == "over").PredictedWallSeconds);
    }

    [Fact]
    public void AWaitingRun_StartsWhenThePthAdmittedRunEnds()
    {
        var out_ = FleetEstimates.Apply([
            Run("a", "running", wall: 600, runs: 10, admittedMinutesAgo: 5),   // ends in 5m
            Run("b", "running", wall: 1200, runs: 10, admittedMinutesAgo: 5),  // ends in 15m
            Run("w1", "waiting", position: 1),
            Run("w2", "waiting", position: 2),
            Run("w3", "waiting", position: 3),
        ], Now);
        Assert.Equal(At(5), out_.Single(a => a.Id == "w1").EstimatedStartAt);
        Assert.Equal(At(15), out_.Single(a => a.Id == "w2").EstimatedStartAt);
        Assert.Null(out_.Single(a => a.Id == "w3").EstimatedStartAt); // more ahead than runs to end
    }

    [Fact]
    public void AnAdmittedRunWithNoHistory_LeavesTheQueueWithNoStartEstimate()
    {
        var out_ = FleetEstimates.Apply([
            Run("a", "running", wall: 600, runs: 10, admittedMinutesAgo: 5),
            Run("unknown", "running"),
            Run("w1", "waiting", position: 1),
        ], Now);
        Assert.Null(out_.Single(a => a.Id == "w1").EstimatedStartAt);
    }

    [Fact]
    public void TmansPrediction_IsRead_AndANonsenseOneIsNot()
    {
        using var ok = JsonDocument.Parse("""{"predicted":{"wallSeconds":660,"runs":32,"source":"key"}}""");
        Assert.Equal((660.0, 32), TmanJson.Predicted(ok.RootElement));
        using var none = JsonDocument.Parse("""{"predicted":null}""");
        Assert.Null(TmanJson.Predicted(none.RootElement));
        using var zero = JsonDocument.Parse("""{"predicted":{"wallSeconds":0,"runs":3}}""");
        Assert.Null(TmanJson.Predicted(zero.RootElement));
    }
}

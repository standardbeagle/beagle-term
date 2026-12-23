using System.Text;

namespace BeagleTerm.SessionServer.Backlog;

/// <summary>
/// One measured run: how long an item held its slot, from its start until its agent was done (or its terminal ended by
/// itself). What the user prompts afterwards is not the item's.
/// </summary>
/// <param name="WaitedSeconds">How much of it the agent waited for the user; null when this daemon did not see all of it.</param>
internal sealed record BacklogRun(string ItemId, string Project, string Agent, DateTime StartedAt, DateTime EndedAt, double? WaitedSeconds = null)
{
    public double HeldSeconds => (EndedAt - StartedAt).TotalSeconds;
}

/// <summary>What the plan is computed from: the queue as it is, never a view of one project (the others take places too).</summary>
/// <param name="Holding">The items that hold a slot now (<c>BacklogService.HoldsSlot</c>).</param>
internal sealed record BacklogPlanInput(IReadOnlyList<BacklogItem> Items, IReadOnlySet<string> Holding, BacklogPause Pause,
    IReadOnlyDictionary<string, DateTime> LastStart, int MaxRunning, IReadOnlyList<BacklogRun> Runs, DateTime Now);

/// <summary>A time as a range: half of the simulated queues got there by <see cref="HalfBy"/>, 8 in 10 by <see cref="MostBy"/>. Null: too few did.</summary>
internal sealed record BacklogRange(DateTime? HalfBy, DateTime? MostBy);

/// <summary>What runs like an item's took (<see cref="BacklogPlan.MinRuns"/> or more), waiting for the user included.</summary>
/// <param name="Scope"><c>project</c>: the project's own runs; <c>host</c>: every project's here, since it has too few of its own.</param>
/// <param name="WaitedHalfSeconds">Half of them waited no longer than this for the user, of those whose wait is known.</param>
internal sealed record BacklogUsual(string Scope, int Runs, double HalfSeconds, double MostSeconds, double? WaitedHalfSeconds);

/// <param name="Place">Which of the queued ones it is to start, from 1; null for one that runs or is paused.</param>
/// <param name="Unknown">Why a time is missing (<see cref="BacklogUnknowns"/>); null when none is.</param>
internal sealed record BacklogPlanned(BacklogItem Item, int? Place, BacklogRange Starts, BacklogRange Ends, string? Unknown);

internal static class BacklogUnknowns
{
    public const string Paused = "paused";
    /// <summary>Fewer than <see cref="BacklogPlan.MinRuns"/> measured runs on this host.</summary>
    public const string NoBasis = "no-basis";
    /// <summary>It runs longer than every measured run like it.</summary>
    public const string LongerThanMeasured = "longer-than-measured";
    /// <summary>No place is seen to come free for it: what is ahead has no measured end.</summary>
    public const string NoPlace = "no-place";
}

/// <summary>
/// When the queue's items are likely to start and end (DESIGN.md §9.1): the queue played through
/// <see cref="Trials"/> times with the order rule it really starts by (<see cref="BacklogOrder.Sequence"/>) and, for each
/// item, the length of a run measured here, drawn at random. Never a made-up length: an item with no measured run like it
/// has no end, and holds its place for good. Pure; reads nothing and changes nothing.
/// </summary>
internal static class BacklogPlan
{
    internal const int Trials = 400;
    internal const int MinRuns = 3;

    public static IReadOnlyList<BacklogPlanned> Of(BacklogPlanInput input)
    {
        var now = input.Now;
        var samples = new Samples(input.Runs);
        var holding = input.Items.Where(i => input.Holding.Contains(i.Id))
            .OrderBy(i => i.StartedAt ?? now).ThenBy(i => i.Id, StringComparer.Ordinal).ToList();
        var sequence = BacklogOrder.Sequence(input.Items, input.Pause, input.LastStart, now, input.MaxRunning - holding.Count);

        // A running item is compared with the runs that took longer than it has already; the others say nothing about it.
        var left = holding.Select(i =>
        {
            var age = (now - (i.StartedAt ?? now)).TotalSeconds;
            return samples.For(i.Project).Where(s => s > age).Select(s => s - age).ToArray();
        }).ToList();
        var lengths = sequence.Select(i => samples.For(i.Project)).ToList();
        var seeds = holding.Concat(sequence).Select(i => SeedOf(i.Id)).ToArray();
        var earliest = sequence.Select(i => i.NotBefore is { } nb && nb > now ? (nb - now).TotalSeconds : 0).ToArray();

        var holdEnds = NewTimes(holding.Count);
        var starts = NewTimes(sequence.Count);
        var ends = NewTimes(sequence.Count);
        for (var trial = 0; trial < Trials; trial++)
        {
            var free = new PriorityQueue<double, double>();
            for (var n = holding.Count; n < input.MaxRunning; n++) free.Enqueue(0, 0);
            for (var h = 0; h < holding.Count; h++)
            {
                var end = Draw(left[h], seeds[h], trial);
                holdEnds[h][trial] = end;
                free.Enqueue(end, end);
            }
            // A cap lowered under what runs: as many must end before a place is free as are over it.
            for (var over = holding.Count - input.MaxRunning; over > 0; over--) free.Dequeue();
            for (var q = 0; q < sequence.Count; q++)
            {
                var start = Math.Max(free.Dequeue(), earliest[q]);
                var end = start + Draw(lengths[q], seeds[holding.Count + q], trial);
                starts[q][trial] = start;
                ends[q][trial] = end;
                free.Enqueue(end, end);
            }
        }

        var planned = new List<BacklogPlanned>(input.Items.Count);
        for (var h = 0; h < holding.Count; h++)
        {
            var ending = Range(holdEnds[h], now);
            planned.Add(new BacklogPlanned(holding[h], null, new BacklogRange(null, null), ending, ending.MostBy is not null ? null
                : samples.For(holding[h].Project).Length == 0 ? BacklogUnknowns.NoBasis : BacklogUnknowns.LongerThanMeasured));
        }
        for (var q = 0; q < sequence.Count; q++)
        {
            var (starting, ending) = (Range(starts[q], now), Range(ends[q], now));
            planned.Add(new BacklogPlanned(sequence[q], q + 1, starting, ending, starting.MostBy is null ? BacklogUnknowns.NoPlace
                : ending.MostBy is not null ? null
                : lengths[q].Length == 0 ? BacklogUnknowns.NoBasis : BacklogUnknowns.NoPlace));
        }
        var none = new BacklogRange(null, null);
        planned.AddRange(BacklogOrder.WithinProject(input.Items.Where(i => i.State == BacklogStates.Queued && input.Pause.Blocks(i.Project)))
            .Select(i => new BacklogPlanned(i, null, none, none, BacklogUnknowns.Paused)));
        return planned;
    }

    /// <summary>What runs of this project took, or null when too few were measured, here or anywhere on the host.</summary>
    public static BacklogUsual? UsualOf(IReadOnlyList<BacklogRun> runs, string project)
    {
        var own = runs.Where(r => r.Project == project).ToList();
        var like = own.Count >= MinRuns ? own : runs.Count >= MinRuns ? runs : [];
        if (like.Count == 0) return null;
        var held = like.Select(r => r.HeldSeconds).Order().ToArray();
        var waited = like.Where(r => r.WaitedSeconds is not null).Select(r => r.WaitedSeconds!.Value).Order().ToArray();
        return new BacklogUsual(ReferenceEquals(like, own) ? "project" : "host", held.Length, At(held, 0.5), At(held, 0.8),
            waited.Length >= MinRuns ? At(waited, 0.5) : null);
    }

    private sealed class Samples(IReadOnlyList<BacklogRun> runs)
    {
        private readonly double[] _all = runs.Count >= MinRuns ? runs.Select(r => r.HeldSeconds).ToArray() : [];
        private readonly Dictionary<string, double[]> _own = runs.GroupBy(r => r.Project, StringComparer.Ordinal)
            .Where(g => g.Count() >= MinRuns).ToDictionary(g => g.Key, g => g.Select(r => r.HeldSeconds).ToArray(), StringComparer.Ordinal);

        public double[] For(string project) => _own.GetValueOrDefault(project) ?? _all;
    }

    private static double[][] NewTimes(int items) => Enumerable.Range(0, items).Select(_ => new double[Trials]).ToArray();

    private static BacklogRange Range(double[] seconds, DateTime now)
    {
        var sorted = seconds.Order().ToArray();
        return new BacklogRange(Time(At(sorted, 0.5)), Time(At(sorted, 0.8)));
        DateTime? Time(double s) => double.IsFinite(s) ? now.AddSeconds(Math.Round(s)) : null;
    }

    private static double At(double[] sorted, double share) => sorted[(int)Math.Ceiling(share * sorted.Length) - 1];

    /// <summary>
    /// The same item in the same trial always draws the same run, whatever the order: two plans of one queue differ only by
    /// what was moved, never by luck.
    /// </summary>
    private static double Draw(double[] from, ulong seed, int trial)
    {
        if (from.Length == 0) return double.PositiveInfinity;
        var z = seed + (ulong)(trial + 1) * 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return from[(int)((z ^ (z >> 31)) % (ulong)from.Length)];
    }

    private static ulong SeedOf(string id)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in Encoding.UTF8.GetBytes(id)) hash = (hash ^ b) * 1099511628211UL;
        return hash;
    }
}

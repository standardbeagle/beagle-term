using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Backlog;

namespace BeagleTerm.SessionServer.Capabilities.ProjectWork;

/// <summary>What the user corrected, laid over what is proven.</summary>
internal static partial class WorkPieces
{
    internal const string TaskPart = "task:";
    private const string PullRequestPart = "pr:";

    /// <summary>The corrections of one project, against the pieces that were proven.</summary>
    private sealed class ByHand
    {
        private readonly Dictionary<string, Draft> _drafts;
        private readonly Func<string, Draft> _of;
        private readonly string? _shared;
        /// <summary>By part that can be moved, the piece its proof puts it in.</summary>
        private readonly Dictionary<string, string> _home = new(StringComparer.Ordinal);
        /// <summary>By part, the piece it is by itself.</summary>
        private readonly Dictionary<string, string> _own = new(StringComparer.Ordinal);
        /// <summary>By terminal, the item it was started for: the two are one part.</summary>
        private readonly Dictionary<string, string> _itemOf = new(StringComparer.Ordinal);
        /// <summary>By item that has ended, the piece its work went on in.</summary>
        private readonly Dictionary<string, string> _endedIn = new(StringComparer.Ordinal);
        private readonly Dictionary<string, WorkCorrection> _put = new(StringComparer.Ordinal);
        private readonly HashSet<(string Part, string Piece)> _taken = [];
        private readonly List<WorkCorrection> _all;

        public ByHand(Dictionary<string, Draft> drafts, Func<string, Draft> of, IReadOnlyList<WorkCorrection> corrections, string? shared)
        {
            (_drafts, _of, _shared) = (drafts, of, shared);
            _all = [.. corrections.OrderBy(c => c.At).ThenBy(c => c.Version, StringComparer.Ordinal)];
            if (_all.Count == 0) return;
            foreach (var item in drafts.Values.SelectMany(d => d.Items).Select(i => i.Item))
                if (item is { IsActive: true, ProcessId: { } pid }) _itemOf.TryAdd(GoalRules.Terminal + pid, GoalRules.Item + item.Id);
            foreach (var d in drafts.Values)
                foreach (var part in PartsOf(d))
                    if (_home.TryAdd(part, d.Id)) _own[part] = part;
            foreach (var d in drafts.Values)
                foreach (var (item, _) in d.Items)
                    if (!item.IsActive && !item.IsWaiting) _endedIn.TryAdd(GoalRules.Item + item.Id, d.Id);
            // An item whose terminal is here is known by that terminal, as it is without a branch.
            foreach (var at in drafts.Values.SelectMany(d => d.Terminals).Select(t => t.At).Where(t => !t.Elsewhere))
                if (_itemOf.TryGetValue(GoalRules.Terminal + at.Terminal.ProcessId, out var item)) _own[item] = GoalRules.Terminal + at.Terminal.ProcessId;
            foreach (var c in _all.Where(c => !IsTask(c)))
            {
                var (part, piece) = (Named(c.Part), Named(c.Piece));
                if (c.Belongs) _put[part] = c;
                else _taken.Add((part, piece));
            }
        }

        private static bool IsTask(WorkCorrection c) => c.Part.StartsWith(TaskPart, StringComparison.Ordinal);

        private string Named(string id) => _itemOf.GetValueOrDefault(id, id);

        /// <summary>What can be moved. A plain shell and an item that has ended are no work by themselves: they stay where the branch is.</summary>
        private IEnumerable<string> PartsOf(Draft d) =>
            d.PullRequests.Select(p => PullRequestPart + p.Number)
                .Concat(d.Items.Where(i => i.Item.IsActive || i.Item.IsWaiting).Select(i => GoalRules.Item + i.Item.Id))
                .Concat(d.Terminals.Where(IsWork).Select(t => Named(GoalRules.Terminal + t.At.Terminal.ProcessId))).Distinct(StringComparer.Ordinal);

        private bool IsWork((PlacedTerminal At, string By) t) => t.At.Terminal.Agent is not null || _itemOf.ContainsKey(GoalRules.Terminal + t.At.Terminal.ProcessId);

        /// <summary>The piece a part is in by its proof, or its own where the user took it out of that one.</summary>
        private string Proven(string part) => _taken.Contains((part, _home[part])) ? _own[part] : _home[part];

        /// <summary>The piece a part is in. Parts put to each other in a circle stay where they are proven to be.</summary>
        private string PieceOf(string part)
        {
            HashSet<string> passed = new(StringComparer.Ordinal);
            for (var at = part; passed.Add(at);)
            {
                if (!_put.TryGetValue(at, out var c)) return Proven(at);
                var to = Named(c.Piece);
                if (to.StartsWith(GoalRules.Branch, StringComparison.Ordinal)) return to == GoalRules.Branch + _shared ? Proven(at) : to;
                // What it was put with has ended; the work of an item may go on without it.
                if (!_home.ContainsKey(to)) return _endedIn.GetValueOrDefault(to) ?? Proven(at);
                at = to;
            }
            return Proven(part);
        }

        /// <summary>The piece an id means now; null where that work is not there.</summary>
        private string? Find(string piece)
        {
            var id = Named(piece);
            return _home.ContainsKey(id) ? PieceOf(id) : _drafts.ContainsKey(id) ? id : _endedIn.GetValueOrDefault(id);
        }

        /// <summary>Moves each part to its piece. A piece that has only shells and ended items left was that part, and goes.</summary>
        public void Move()
        {
            if (_put.Count + _taken.Count == 0) return;
            // Decided before anything moves: one move must not change where the next part goes.
            var moves = _home.Select(h => (Part: h.Key, From: h.Value, To: PieceOf(h.Key))).Where(m => m.From != m.To).ToList();
            foreach (var (part, from, to) in moves)
            {
                var (left, joined) = (_drafts[from], _of(to));
                Take(left.PullRequests, joined.PullRequests, p => PullRequestPart + p.Number == part, p => p);
                Take(left.Items, joined.Items, i => GoalRules.Item + i.Item.Id == part, i => (i.Item, WorkLinkProofs.User));
                Take(left.Terminals, joined.Terminals, t => Named(GoalRules.Terminal + t.At.Terminal.ProcessId) == part, t => (t.At, WorkLinkProofs.User));
            }
            foreach (var pr in moves.Where(m => m.Part.StartsWith(PullRequestPart, StringComparison.Ordinal))) _of(pr.To).ByUser.Add(pr.Part);
            foreach (var from in moves.Select(m => m.From).Distinct(StringComparer.Ordinal))
                if (_drafts.TryGetValue(from, out var left) && !PartsOf(left).Any()) _drafts.Remove(from);
        }

        private static void Take<T>(List<T> from, List<T> to, Predicate<T> which, Func<T, T> asPut)
        {
            to.AddRange(from.FindAll(which).Select(asPut));
            from.RemoveAll(which);
        }

        /// <summary>By piece, the tasks the user put there or took away; of two that disagree the later one holds. After <see cref="Move"/>.</summary>
        public Dictionary<string, Dictionary<string, bool>> Tasks()
        {
            Dictionary<string, Dictionary<string, bool>> by = new(StringComparer.Ordinal);
            foreach (var c in _all.Where(IsTask))
                if (Find(c.Piece) is { } piece && _drafts.ContainsKey(piece))
                    (by.TryGetValue(piece, out var its) ? its : by[piece] = new(StringComparer.Ordinal))[c.Part[TaskPart.Length..]] = c.Belongs;
            return by;
        }

        /// <summary>
        /// By piece, the corrections to show with it: on the piece they name and on the one the part is in. So one that cannot hold is
        /// shown too, and can be taken back.
        /// </summary>
        public ILookup<string, WorkCorrection> Shown() => _all
            .Where(c => IsTask(c) || (_home.ContainsKey(Named(c.Part)) && (!c.Belongs || _put[Named(c.Part)] == c)))
            .SelectMany(c => new[] { Find(c.Piece), IsTask(c) ? null : PieceOf(Named(c.Part)) }.OfType<string>().Distinct(StringComparer.Ordinal).Select(p => (Piece: p, Correction: c)))
            .ToLookup(s => s.Piece, s => s.Correction, StringComparer.Ordinal);
    }
}

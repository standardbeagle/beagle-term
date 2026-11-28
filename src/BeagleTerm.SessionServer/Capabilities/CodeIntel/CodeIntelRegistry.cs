using BeagleTerm.Capabilities;
using BeagleTerm.SessionServer.Capabilities.CodeIntel.Lci;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel;

/// <summary>
/// The providers this host offers, in selection order, and the one rule for choosing among them:
/// <b>the first provider that is available for the root and implements the operation (and the
/// search mode) answers</b>. A provider whose installed version turns out to lack the operation
/// answers <see cref="CodeIntelReasons.Unsupported"/> and the next one is tried; only when every
/// candidate declines does the caller see the decline.
///
/// <para>
/// Order is configurable with <see cref="OrderEnvVar"/> — a comma list of provider ids
/// (<c>lci,ctags</c>), which also filters: an id not listed is not used; <c>off</c> disables the
/// capability. Unset, the built-in order applies.
/// </para>
/// </summary>
public sealed class CodeIntelRegistry
{
    public const string OrderEnvVar = "BEAGLE_CODEINTEL_PROVIDERS";

    internal const string NoProviderHint =
        "No code-intelligence provider is installed on this host. Install lci (https://github.com/standardbeagle/lci) and make sure it is on PATH, or set BEAGLE_LCI_PATH.";
    internal const string DisabledHint =
        "Code intelligence is switched off on this host (BEAGLE_CODEINTEL_PROVIDERS).";
    internal const string UnsupportedHint = "No available code-intelligence provider offers this operation.";
    internal const string UnsupportedModeHint = "No available code-intelligence provider offers this search mode.";
    internal const string ProbeFailedHint = "The code-intelligence provider could not be checked on this host.";

    private static readonly Lazy<CodeIntelRegistry> Host = new(() =>
        new CodeIntelRegistry([new LciProvider()], Environment.GetEnvironmentVariable(OrderEnvVar)));

    private readonly bool _disabled;

    public CodeIntelRegistry(IEnumerable<ICodeIntelProvider> providers, string? order = null)
    {
        var all = providers.ToList();
        _disabled = order is not null && order.Trim() is "off" or "none" or "0";
        Providers = _disabled ? [] : Order(all, order);
    }

    /// <summary>The daemon's registry: every built-in provider, ordered by <see cref="OrderEnvVar"/>.</summary>
    public static CodeIntelRegistry ForHost => Host.Value;

    /// <summary>The providers in selection order.</summary>
    public IReadOnlyList<ICodeIntelProvider> Providers { get; }

    internal static IReadOnlyList<ICodeIntelProvider> Order(IReadOnlyList<ICodeIntelProvider> providers, string? order)
    {
        if (string.IsNullOrWhiteSpace(order)) return providers;
        var byId = providers.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var ordered = new List<ICodeIntelProvider>();
        foreach (var id in order.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (byId.TryGetValue(id, out var p) && !ordered.Contains(p)) ordered.Add(p);
        return ordered;
    }

    /// <summary>Every provider's descriptor with its verdict for <paramref name="root"/> (null: for the host).</summary>
    public async Task<IReadOnlyList<CodeIntelProviderDescriptor>> DescribeAsync(CodeRoot? root, CancellationToken ct)
    {
        var result = new List<CodeIntelProviderDescriptor>(Providers.Count);
        foreach (var p in Providers)
        {
            var probe = await SafeProbeAsync(p, root, ct).ConfigureAwait(false);
            result.Add(Describe(p, probe));
        }
        return result;
    }

    /// <summary>Whether any provider is usable on this host — the capability's advertised availability.</summary>
    public async Task<bool> AnyAvailableAsync(CancellationToken ct)
    {
        foreach (var p in Providers)
            if ((await SafeProbeAsync(p, null, ct).ConfigureAwait(false)).Available) return true;
        return false;
    }

    /// <summary><c>code.status</c>: the selected provider's index state, plus every provider's verdict.</summary>
    public async Task<CodeStatusResponse> StatusAsync(CodeRoot root, bool start, CancellationToken ct)
    {
        var (candidates, verdicts) = await CandidatesAsync(root, ct).ConfigureAwait(false);
        var descriptors = verdicts.Select(v => Describe(v.Provider, v.Probe)).ToList();
        if (candidates.Count == 0)
        {
            var (reason, hint) = NoCandidate(verdicts);
            return new CodeStatusResponse
            {
                Available = false, Reason = reason, Hint = hint, Root = root.Path, Providers = descriptors,
            };
        }

        var chosen = candidates[0];
        var status = await chosen.StatusAsync(root, start, ct).ConfigureAwait(false);
        return status with
        {
            Provider = chosen.Id,
            ProviderDisplayName = chosen.DisplayName,
            Root = root.Path,
            Operations = chosen.Operations,
            SearchModes = chosen.SearchModes,
            Providers = descriptors,
        };
    }

    /// <summary>
    /// Runs <paramref name="operation"/> on the first provider that can answer it (see the class
    /// remarks). The answer is stamped with the provider's id and the resolved root.
    /// </summary>
    public async Task<CodeIntelAnswer> RunAsync(CodeRoot root, string operation, string? searchMode,
        Func<ICodeIntelProvider, Task<CodeIntelAnswer>> run, CancellationToken ct)
    {
        var (candidates, verdicts) = await CandidatesAsync(root, ct).ConfigureAwait(false);
        if (candidates.Count == 0)
        {
            var (reason, hint) = NoCandidate(verdicts);
            return CodeIntelUnavailableAnswer.Of(reason, hint, root.Path);
        }

        var supporting = candidates
            .Where(p => p.Operations.Contains(operation)
                        && (searchMode is null || p.SearchModes.Contains(searchMode)))
            .ToList();
        if (supporting.Count == 0)
        {
            var modeIsTheGap = searchMode is not null && candidates.Any(p => p.Operations.Contains(operation));
            return modeIsTheGap
                ? CodeIntelUnavailableAnswer.Of(CodeIntelReasons.UnsupportedMode, UnsupportedModeHint, root.Path, candidates[0].Id)
                : CodeIntelUnavailableAnswer.Of(CodeIntelReasons.Unsupported, UnsupportedHint, root.Path, candidates[0].Id);
        }

        CodeIntelAnswer? firstDecline = null;
        foreach (var provider in supporting)
        {
            var answer = (await run(provider).ConfigureAwait(false)) with { Provider = provider.Id, Root = root.Path };
            if (answer.Available || answer.Reason is not (CodeIntelReasons.Unsupported or CodeIntelReasons.UnsupportedMode))
                return answer;
            firstDecline ??= answer;
        }
        return firstDecline!;
    }

    private async Task<(List<ICodeIntelProvider> Candidates, List<(ICodeIntelProvider Provider, CodeIntelProbe Probe)> Verdicts)>
        CandidatesAsync(CodeRoot root, CancellationToken ct)
    {
        var candidates = new List<ICodeIntelProvider>();
        var verdicts = new List<(ICodeIntelProvider, CodeIntelProbe)>();
        foreach (var p in Providers)
        {
            var probe = await SafeProbeAsync(p, root, ct).ConfigureAwait(false);
            verdicts.Add((p, probe));
            if (probe.Available) candidates.Add(p);
        }
        return (candidates, verdicts);
    }

    private (string Reason, string Hint) NoCandidate(List<(ICodeIntelProvider Provider, CodeIntelProbe Probe)> verdicts)
    {
        if (_disabled) return (CodeIntelReasons.NoProvider, DisabledHint);
        // The most specific verdict wins: "lci is installed but would not start" says more than
        // "nothing is installed".
        var specific = verdicts.FirstOrDefault(v => v.Probe.Reason is { } r && r != CodeIntelReasons.NoProvider);
        if (specific.Provider is not null)
            return (specific.Probe.Reason!, specific.Probe.Hint ?? ProbeFailedHint);
        var first = verdicts.FirstOrDefault();
        return (CodeIntelReasons.NoProvider, first.Probe?.Hint ?? NoProviderHint);
    }

    private static CodeIntelProviderDescriptor Describe(ICodeIntelProvider p, CodeIntelProbe probe)
        => new(p.Id, p.DisplayName, p.Operations, p.SearchModes, probe.Available, probe.Reason, probe.Hint);

    private static async Task<CodeIntelProbe> SafeProbeAsync(ICodeIntelProvider p, CodeRoot? root, CancellationToken ct)
    {
        try
        {
            var probe = await p.ProbeAsync(root, ct).ConfigureAwait(false);
            // A reason a provider made up is not on the wire's vocabulary: fold it into the generic one.
            return probe.Available || probe.Reason is { } r && CodeIntelReasons.AllowList.Contains(r)
                ? probe
                : probe with { Reason = CodeIntelReasons.ProviderUnavailable };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            RpcErrorScrub.LogFault($"code-intel probe {p.Id}", ex);
            return CodeIntelProbe.No(CodeIntelReasons.ProviderUnavailable, ProbeFailedHint);
        }
    }
}

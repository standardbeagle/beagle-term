using System.Text.Json;
using BeagleTerm.Capabilities;

namespace BeagleTerm.SessionServer.Capabilities.CodeIntel.Lci;

/// <summary>
/// lci's JSON → BeagleTerm's shapes. The only place lci's field names are spelled. Pure: every
/// method takes the parsed answer and the root, and tolerates a missing or mistyped field (an older
/// or newer lci) by leaving the value at its default rather than failing the answer. Paths are
/// re-expressed root-relative; a row whose path is outside the root is dropped.
/// </summary>
internal static class LciMapper
{
    public static CodeStatusResponse Status(JsonElement status, JsonElement? ping)
    {
        CodeIndexProgress? progress = null;
        if (Obj(status, "indexing_progress") is { } p)
        {
            var phase = Str(p, "phase") ?? "idle";
            if (Bool(status, "indexing_active") == true || phase != "idle")
                progress = new CodeIndexProgress(phase, Dbl(p, "percent_complete") ?? 0,
                    Long(p, "files_scanned") ?? 0, Long(p, "files_total") ?? 0);
        }
        return new CodeStatusResponse
        {
            Ready = Bool(status, "ready") ?? false,
            Files = Long(status, "file_count") ?? 0,
            Symbols = Long(status, "symbol_count") ?? 0,
            Indexing = progress,
            ApiVersion = Int(status, "api_version") ?? (ping is { } pg ? Int(pg, "api_version") : null),
            ProviderVersion = ping is { } pv ? Str(pv, "version") : null,
        };
    }

    /// <summary>The server's root as <c>/ping</c> reports it, or null for an lci too old to say.</summary>
    public static string? PingRoot(JsonElement ping) => Str(ping, "root");

    /// <summary><c>lci servers --json</c>: each running server's root and address.</summary>
    public static IReadOnlyList<(string Root, string Address)> Servers(JsonElement servers)
    {
        var list = new List<(string, string)>();
        if (servers.ValueKind != JsonValueKind.Array) return list;
        foreach (var s in servers.EnumerateArray())
        {
            if (Bool(s, "root_exists") == false) continue;
            if (Str(s, "root") is { Length: > 0 } root && Str(s, "address") is { Length: > 0 } address)
                list.Add((root, address));
        }
        return list;
    }

    /// <summary><c>/search</c> results, at most <paramref name="max"/>; the flag says more were returned.</summary>
    public static (IReadOnlyList<CodeSearchHit> Hits, bool Truncated) Search(JsonElement answer, CodeRoot root, int max)
    {
        var hits = new List<CodeSearchHit>();
        var seen = 0;
        foreach (var r in Rows(answer, "results"))
        {
            if (root.Relativize(Str(r, "path")) is not { } path) continue;
            seen++;
            if (hits.Count >= max) continue;
            CodeSearchContext? context = null;
            if (Obj(r, "context") is { } c)
            {
                context = new CodeSearchContext(Str(c, "block_name"), Str(c, "block_type"),
                    Int(c, "start_line") ?? 0, Int(c, "end_line") ?? 0, Strings(c, "lines"));
            }
            hits.Add(new CodeSearchHit(path, Int(r, "line") ?? 0, Int(r, "column") ?? 0,
                Str(r, "match") ?? "", Dbl(r, "score"), context));
        }
        return (hits, seen > hits.Count);
    }

    /// <summary>A symbol row of <c>/list-symbols</c> or <c>/browse-file</c>.</summary>
    public static CodeSymbol? Symbol(JsonElement s, CodeRoot root, string? fallbackPath = null)
    {
        var path = root.Relativize(Str(s, "file") ?? Str(s, "file_path")) ?? fallbackPath;
        if (path is null || Str(s, "name") is not { } name) return null;
        return new CodeSymbol(
            name,
            (Str(s, "type") ?? Str(s, "kind") ?? "symbol").ToLowerInvariant(),
            path,
            Int(s, "line") ?? 0,
            EndLine: Int(s, "end_line"),
            Container: Str(s, "receiver_type"),
            Signature: Str(s, "signature"),
            Exported: Bool(s, "is_exported"),
            Id: Str(s, "object_id"),
            IncomingRefs: Int(s, "incoming_refs"),
            OutgoingRefs: Int(s, "outgoing_refs"),
            Complexity: Int(s, "complexity"));
    }

    public static CodeSymbolsResponse Symbols(JsonElement answer, CodeRoot root)
    {
        var symbols = Rows(answer, "symbols").Select(s => Symbol(s, root)).OfType<CodeSymbol>().ToList();
        return new CodeSymbolsResponse
        {
            Symbols = symbols,
            Total = Int(answer, "total") ?? symbols.Count,
            Truncated = Bool(answer, "has_more") ?? false,
        };
    }

    public static CodeOutlineResponse Outline(JsonElement answer, CodeRoot root, string path)
    {
        var file = Obj(answer, "file");
        return new CodeOutlineResponse
        {
            Path = (file is { } f ? root.Relativize(Str(f, "path")) : null) ?? path,
            Language = file is { } fl ? Str(fl, "language") : null,
            Symbols = Rows(answer, "symbols").Select(s => Symbol(s, root, path)).OfType<CodeSymbol>().ToList(),
        };
    }

    public static CodeDefinitionResponse Definitions(JsonElement answer, CodeRoot root, string symbol, int max)
    {
        var defs = new List<CodeSymbol>();
        foreach (var d in Rows(answer, "definitions"))
        {
            if (defs.Count >= max) break;
            if (Symbol(d, root) is { } s) defs.Add(s);
        }
        return new CodeDefinitionResponse { Symbol = symbol, Definitions = defs };
    }

    public static CodeReferencesResponse References(JsonElement answer, CodeRoot root, string symbol, int max)
    {
        var refs = new List<CodeReference>();
        var seen = 0;
        foreach (var r in Rows(answer, "references"))
        {
            if (root.Relativize(Str(r, "file_path") ?? Str(r, "path") ?? Str(r, "file")) is not { } path) continue;
            seen++;
            if (refs.Count >= max) continue;
            refs.Add(new CodeReference(path, Int(r, "line") ?? 0, Int(r, "column") ?? 0, Str(r, "context")));
        }
        return new CodeReferencesResponse { Symbol = symbol, References = refs, Truncated = seen > refs.Count };
    }

    public static CodeSummaryResponse Summary(JsonElement answer, CodeRoot root, string? path)
    {
        var summary = new CodeSummaryResponse
        {
            // The subtree lci summarized (it normalizes; "." is the root), else what was asked.
            Path = root.Relativize(Str(answer, "path")) is { } answered ? NullIfRoot(answered) : path,
            Files = Long(answer, "files") ?? 0,
            Symbols = Long(answer, "symbols") ?? 0,
            Loc = Long(answer, "loc") ?? 0,
            EntryPointConfidence = Str(answer, "entryPointConfidence"),
            Languages = Rows(answer, "languages")
                .Where(l => Str(l, "name") is not null)
                .Select(l => new CodeLanguageStat(Str(l, "name")!, Long(l, "files") ?? 0, Long(l, "loc") ?? 0))
                .ToList(),
            EntryPoints = Rows(answer, "entryPoints")
                .Select(e => (Name: Str(e, "name"), Path: root.Relativize(Str(e, "path")), Line: Int(e, "line") ?? 0, Kind: Str(e, "kind")))
                .Where(e => e.Name is not null && e.Path is not null)
                .Select(e => new CodeEntryPoint(e.Name!, e.Path!, e.Line, e.Kind))
                .ToList(),
            Modules = Rows(answer, "modules")
                .Select(m => (Row: m, Path: root.Relativize(Str(m, "path"))))
                .Where(m => m.Path is not null)
                .Select(m => new CodeModuleSummary(m.Path!, Long(m.Row, "files") ?? 0, Long(m.Row, "symbols") ?? 0,
                    Long(m.Row, "loc") ?? 0, Str(m.Row, "summary"), Str(m.Row, "name"), NonEmpty(Str(m.Row, "language"))))
                .ToList(),
            Text = Str(answer, "text"),
        };
        return summary with { ModuleCount = Int(answer, "moduleCount") ?? summary.Modules.Count };
    }

    public static CodeModulesResponse Modules(JsonElement answer, CodeRoot root)
    {
        var nodes = new List<CodeModuleNode>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in Rows(answer, "nodes"))
        {
            var id = Str(n, "id") ?? (Long(n, "id") is { } numeric ? numeric.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            if (id is null || root.Relativize(Str(n, "path")) is not { } path) continue;
            if (!ids.Add(id)) continue;
            nodes.Add(new CodeModuleNode(id, path, Str(n, "name") ?? (path.Length == 0 ? "(root)" : path), NonEmpty(Str(n, "language")),
                Long(n, "files") ?? 0, Long(n, "symbols") ?? 0, Long(n, "loc") ?? 0));
        }

        var edges = new List<CodeModuleEdge>();
        foreach (var e in Rows(answer, "edges"))
        {
            var from = Id(e, "from");
            var to = Id(e, "to");
            // An edge to a node this answer dropped (outside the root) would dangle: drop it too.
            if (from is null || to is null || !ids.Contains(from) || !ids.Contains(to)) continue;
            edges.Add(new CodeModuleEdge(from, to, Str(e, "kind") ?? "import", Dbl(e, "weight") ?? 1));
        }
        return new CodeModulesResponse { Nodes = nodes, Edges = edges };
    }

    // ---- tolerant readers -------------------------------------------------------------------

    private static string? NonEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string? NullIfRoot(string p) => p.Length == 0 ? null : p;

    private static string? Id(JsonElement e, string name)
        => Str(e, name) ?? (Long(e, name) is { } n ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);

    internal static IEnumerable<JsonElement> Rows(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)
            : [];

    internal static JsonElement? Obj(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;

    internal static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    internal static bool? Bool(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    internal static int? Int(JsonElement e, string name)
        => Long(e, name) is { } l && l is >= int.MinValue and <= int.MaxValue ? (int)l : null;

    internal static long? Long(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number)
            return null;
        if (v.TryGetInt64(out var l)) return l;
        return v.TryGetDouble(out var d) && d is >= long.MinValue and <= long.MaxValue ? (long)d : null;
    }

    internal static double? Dbl(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    private static IReadOnlyList<string> Strings(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];
}

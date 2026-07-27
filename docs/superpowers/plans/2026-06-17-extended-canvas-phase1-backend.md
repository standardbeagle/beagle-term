# Extended Canvas — Phase 1 (Backend Foundation) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a backend-owned tile-tree layout model (canvases, splits, panes, dock, focus) to `LayoutService`, persist it as a JSON blob, and broadcast it in the layout snapshot — without changing any current behavior (a fresh desktop is still a single-pane stream).

**Architecture:** Extend the existing `LayoutService` (already the authoritative owner of desktop layout per the tmux rule). Each desktop gains a `DesktopLayout` value: three canvases (`left`/`center`/`right`), each a binary `TileNode` tree of split/pane nodes, plus a dock list and focus state. The model and all tree operations are **pure** (no I/O), unit-tested in isolation. Persistence reuses the existing SQLite store via a new `layout_json` column on the `desktops` table; the flat `desktop_processes` rows stay intact for backward compatibility. The snapshot record is extended additively (new nullable fields) so existing frontend consumers keep working.

**Tech Stack:** C# / .NET 10, `System.Text.Json` for tree serialization, Microsoft.Data.Sqlite, xUnit. All Phase 1 work is backend-only — no frontend changes.

**Spec:** `docs/superpowers/specs/2026-06-17-extended-canvas-per-desktop-design.md` (Sections 3, 3.2, 3.3, and the relevant parts of 4 & 9).

**Scope note:** This is the first of five per-phase plans. Phases 2–5 (frontend rendering, keybindings + slash commands, CLI scripting + feedback layer, remaining surface kinds) get their own plans, written when we reach them. Phase 1 ships working, testable software on its own: the model + persistence + snapshot, defaulting to current behavior.

---

## File Structure

**Create:**
- `src/BeagleTerm.Services/Layout/TileTree.cs` — the layout model: `DesktopLayout`, `CanvasLayout`, `TileNode` (abstract) → `SplitNode` / `PaneNode`, `SurfaceRef`, plus a `LayoutJson` static helper for `System.Text.Json` (de)serialization with the polymorphic node discriminator. Pure data + serialization only.
- `src/BeagleTerm.Services/Layout/TileTreeOps.cs` — pure functions over a `CanvasLayout`/`DesktopLayout`: `Split`, `RemovePane` (collapse parent into sibling), `MovePane`, `Resize`, `FocusDirection`, `FocusCycle`, `Zoom`/`Restore`, `Dock`/`Undock`. No I/O.
- `src/BeagleTerm.Services/Layout/LayoutPresets.cs` — pure functions building a `CanvasLayout` from an ordered surface list: `single`, `TwoCol`, `ThreeCol`, `Grid2x2`, `MainStack`. Plus `BuildDefault(streamSurfaceId)` returning the single-stream center canvas used for back-compat.
- `tests/BeagleTerm.Tests/Layout/TileTreeTests.cs`
- `tests/BeagleTerm.Tests/Layout/TileTreeOpsTests.cs`
- `tests/BeagleTerm.Tests/Layout/LayoutPresetsTests.cs`

**Modify:**
- `src/BeagleTerm.Services/Store/SessionStore.cs` — migration (4) adds `layout_json` column; new `SetDesktopLayoutJson(id, json)` / `GetDesktopLayoutJson(id)`.
- `src/BeagleTerm.Services/Layout/LayoutSnapshot.cs` — add nullable `Canvases`, `Dock`, `FocusedCanvasId` to `DesktopSnapshot` plus the canvas/node snapshot records.
- `src/BeagleTerm.Services/Layout/LayoutService.cs` — hold a `DesktopLayout` per desktop entry; ensure a default layout exists; persist/load `layout_json`; include layout in `SnapshotLocked()`.
- `tests/BeagleTerm.Tests/Store/SessionStoreTests.cs` — `layout_json` round-trip.
- `tests/BeagleTerm.Tests/Layout/LayoutServiceTests.cs` — default-layout snapshot + persistence round-trip + back-compat.

**Conventions to follow (read first):**
- `.claude/rules/single-source-of-truth.md`, `.claude/rules/tmux-architecture.md` — layout is backend-owned.
- `.claude/rules/message-naming.md` — any new wire fields use existing `desktop:layout` payload; no new messages in Phase 1.
- Existing test pattern: temp-file `SessionStore` (see `tests/BeagleTerm.Tests/Layout/LayoutServiceTests.cs:13-26`).

**Build/test commands:**
- Build (verify compile): `dotnet build src/BeagleTerm.Services/BeagleTerm.Services.csproj`
- Run a single test class: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~TileTreeTests"`
- Per `.claude` memory: prefer the **PowerShell tool** for `dotnet` build/test (ps-bash transport is flaky here).

---

## Task 1: Tile-tree model + JSON round-trip

**Files:**
- Create: `src/BeagleTerm.Services/Layout/TileTree.cs`
- Test: `tests/BeagleTerm.Tests/Layout/TileTreeTests.cs`

- [ ] **Step 1: Write the failing test**

```csharp
using Xunit;
using BeagleTerm.Layout;

namespace BeagleTerm.Tests.Layout;

public class TileTreeTests
{
    private static DesktopLayout Sample()
    {
        var stream = new PaneNode("p1", new SurfaceRef("s1", "stream", "exec1", "tiled", "center"));
        var pty = new PaneNode("p2", new SurfaceRef("s2", "pty", "sess1", "tiled", "center"));
        var split = new SplitNode("h", 0.6, stream, pty);
        var center = new CanvasLayout("center", split, "p1");
        return new DesktopLayout(
            new CanvasLayout("left", null, null),
            center,
            new CanvasLayout("right", null, null),
            new List<SurfaceRef>(),
            "center");
    }

    [Fact]
    public void Serialize_Then_Deserialize_RoundTrips()
    {
        var original = Sample();
        var json = LayoutJson.Serialize(original);
        var restored = LayoutJson.Deserialize(json);

        Assert.NotNull(restored);
        var split = Assert.IsType<SplitNode>(restored!.Center.Root);
        Assert.Equal("h", split.Orientation);
        Assert.Equal(0.6, split.Ratio, 3);
        var left = Assert.IsType<PaneNode>(split.First);
        Assert.Equal("stream", left.Surface.SurfaceKind);
        Assert.Equal("center", restored.FocusedCanvasId);
        Assert.Equal("p1", restored.Center.FocusedPaneId);
    }

    [Fact]
    public void Deserialize_NullOrEmpty_ReturnsNull()
    {
        Assert.Null(LayoutJson.Deserialize(null));
        Assert.Null(LayoutJson.Deserialize(""));
    }
}
```

- [ ] **Step 2: Run test to verify it fails**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~TileTreeTests"`
Expected: FAIL — `TileTree`/`LayoutJson` types do not exist (compile error).

- [ ] **Step 3: Write minimal implementation**

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeagleTerm.Layout;

/// <summary>A tileable surface reference (the leaf payload of the layout tree).</summary>
public sealed record SurfaceRef(
    string SurfaceId,
    string SurfaceKind,   // stream | pty | bgproc | job | aichat | viewer | widget
    string Ref,           // sessionId / processId / executionId / viewerId / chatId / streamId
    string State,         // tiled | full   (docked surfaces live in DesktopLayout.Dock)
    string HomeCanvasId); // left | center | right

/// <summary>Base type of a tile tree node. Discriminated by <see cref="Kind"/> in JSON.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SplitNode), "split")]
[JsonDerivedType(typeof(PaneNode), "pane")]
public abstract record TileNode;

/// <summary>An internal node: two children laid out side-by-side ('h') or stacked ('v').</summary>
public sealed record SplitNode(
    string Orientation,   // h | v
    double Ratio,         // 0..1, size of First
    TileNode First,
    TileNode Second) : TileNode;

/// <summary>A leaf node hosting one surface.</summary>
public sealed record PaneNode(
    string PaneId,
    SurfaceRef Surface) : TileNode;

/// <summary>One canvas (left/center/right) with its tile tree and focused pane.</summary>
public sealed record CanvasLayout(
    string Id,            // left | center | right
    TileNode? Root,       // null == empty canvas
    string? FocusedPaneId);

/// <summary>The full per-desktop layout: three canvases, a dock list, and focus.</summary>
public sealed record DesktopLayout(
    CanvasLayout Left,
    CanvasLayout Center,
    CanvasLayout Right,
    IReadOnlyList<SurfaceRef> Dock,
    string FocusedCanvasId);

/// <summary>(De)serialization for the per-desktop layout blob stored in SQLite.</summary>
public static class LayoutJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(DesktopLayout layout) => JsonSerializer.Serialize(layout, Options);

    public static DesktopLayout? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<DesktopLayout>(json!, Options); }
        catch (JsonException) { return null; }
    }
}
```

- [ ] **Step 4: Run test to verify it passes**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~TileTreeTests"`
Expected: PASS (2 tests).

- [ ] **Step 5: Commit**

```bash
git add src/BeagleTerm.Services/Layout/TileTree.cs tests/BeagleTerm.Tests/Layout/TileTreeTests.cs
git commit -m "feat(layout): tile-tree model + JSON round-trip"
```

---

## Task 2: Pure tree operations

**Files:**
- Create: `src/BeagleTerm.Services/Layout/TileTreeOps.cs`
- Test: `tests/BeagleTerm.Tests/Layout/TileTreeOpsTests.cs`

Operations needed (all return new immutable trees; never mutate):
`Split(canvas, paneId, orientation, newPane)`, `RemovePane(canvas, paneId)` (collapse parent split into surviving sibling), `Resize(canvas, paneId, delta)` (adjust nearest ancestor split ratio, clamp 0.1–0.9), `FocusCycle(canvas, dir)` (next/prev over panes in tree order), `Zoom(canvas, paneId)` / `Restore(canvas)` (mark a pane's surface `State="full"` / back to `"tiled"`). `FocusDirection` (spatial H/J/K/L) may be approximated by tree-order in Phase 1 and refined in Phase 2 rendering; document that.

- [ ] **Step 1: Write the failing tests**

```csharp
using Xunit;
using BeagleTerm.Layout;

namespace BeagleTerm.Tests.Layout;

public class TileTreeOpsTests
{
    private static SurfaceRef Surf(string id, string kind) => new(id, kind, id, "tiled", "center");
    private static CanvasLayout SinglePane() =>
        new("center", new PaneNode("p1", Surf("s1", "stream")), "p1");

    [Fact]
    public void Split_AddsSecondPane_UnderSplitNode()
    {
        var canvas = SinglePane();
        var result = TileTreeOps.Split(canvas, "p1", "h", new PaneNode("p2", Surf("s2", "pty")));

        var split = Assert.IsType<SplitNode>(result.Root);
        Assert.Equal("h", split.Orientation);
        Assert.Equal("p1", Assert.IsType<PaneNode>(split.First).PaneId);
        Assert.Equal("p2", Assert.IsType<PaneNode>(split.Second).PaneId);
        Assert.Equal("p2", result.FocusedPaneId); // focus follows the new pane
    }

    [Fact]
    public void RemovePane_CollapsesSplit_IntoSurvivingSibling()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "v", new PaneNode("p2", Surf("s2", "pty")));
        var result = TileTreeOps.RemovePane(canvas, "p2");

        var pane = Assert.IsType<PaneNode>(result.Root);
        Assert.Equal("p1", pane.PaneId);
        Assert.Equal("p1", result.FocusedPaneId);
    }

    [Fact]
    public void RemovePane_LastPane_LeavesEmptyCanvas()
    {
        var result = TileTreeOps.RemovePane(SinglePane(), "p1");
        Assert.Null(result.Root);
        Assert.Null(result.FocusedPaneId);
    }

    [Fact]
    public void Resize_ClampsRatio_Between_0p1_And_0p9()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "h", new PaneNode("p2", Surf("s2", "pty")));
        var grown = TileTreeOps.Resize(canvas, "p1", +5.0); // absurd delta
        var split = Assert.IsType<SplitNode>(grown.Root);
        Assert.True(split.Ratio <= 0.9);
    }

    [Fact]
    public void FocusCycle_MovesNext_AndWrapsAround()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "h", new PaneNode("p2", Surf("s2", "pty")));
        // focus currently p2 (the new pane). next wraps to p1.
        var next = TileTreeOps.FocusCycle(canvas, +1);
        Assert.Equal("p1", next.FocusedPaneId);
    }

    [Fact]
    public void Zoom_MarksSurfaceFull_Restore_MarksTiled()
    {
        var canvas = TileTreeOps.Split(SinglePane(), "p1", "h", new PaneNode("p2", Surf("s2", "pty")));
        var zoomed = TileTreeOps.Zoom(canvas, "p2");
        Assert.Contains(Panes(zoomed.Root), p => p.PaneId == "p2" && p.Surface.State == "full");

        var restored = TileTreeOps.Restore(zoomed);
        Assert.All(Panes(restored.Root), p => Assert.Equal("tiled", p.Surface.State));
    }

    private static IEnumerable<PaneNode> Panes(TileNode? n) => n switch
    {
        PaneNode p => new[] { p },
        SplitNode s => Panes(s.First).Concat(Panes(s.Second)),
        _ => Enumerable.Empty<PaneNode>(),
    };
}
```

- [ ] **Step 2: Run tests to verify they fail**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~TileTreeOpsTests"`
Expected: FAIL — `TileTreeOps` does not exist.

- [ ] **Step 3: Write minimal implementation**

```csharp
namespace BeagleTerm.Layout;

/// <summary>
/// Pure, immutable operations over a <see cref="CanvasLayout"/> tile tree.
/// Every method returns a new canvas; inputs are never mutated.
///
/// NOTE: <see cref="FocusCycle"/> walks panes in tree order. True spatial
/// direction (H/J/K/L) needs rendered geometry and is resolved in Phase 2;
/// Phase 1 ships tree-order cycling only.
/// </summary>
public static class TileTreeOps
{
    public static CanvasLayout Split(CanvasLayout canvas, string paneId, string orientation, PaneNode newPane)
    {
        if (canvas.Root is null)
            return canvas with { Root = newPane, FocusedPaneId = newPane.PaneId };

        var root = Replace(canvas.Root, paneId, existing =>
            new SplitNode(orientation, 0.5, existing, newPane));
        return canvas with { Root = root, FocusedPaneId = newPane.PaneId };
    }

    public static CanvasLayout RemovePane(CanvasLayout canvas, string paneId)
    {
        if (canvas.Root is null) return canvas;

        if (canvas.Root is PaneNode p && p.PaneId == paneId)
            return canvas with { Root = null, FocusedPaneId = null };

        var root = RemoveRec(canvas.Root, paneId);
        var focus = canvas.FocusedPaneId == paneId ? FirstPaneId(root) : canvas.FocusedPaneId;
        return canvas with { Root = root, FocusedPaneId = focus };
    }

    public static CanvasLayout Resize(CanvasLayout canvas, string paneId, double delta)
    {
        if (canvas.Root is null) return canvas;
        var root = ResizeRec(canvas.Root, paneId, delta, out _);
        return canvas with { Root = root };
    }

    public static CanvasLayout FocusCycle(CanvasLayout canvas, int dir)
    {
        var ids = PaneIds(canvas.Root).ToList();
        if (ids.Count == 0) return canvas;
        var cur = canvas.FocusedPaneId is null ? 0 : ids.IndexOf(canvas.FocusedPaneId);
        if (cur < 0) cur = 0;
        var next = ((cur + dir) % ids.Count + ids.Count) % ids.Count;
        return canvas with { FocusedPaneId = ids[next] };
    }

    public static CanvasLayout Zoom(CanvasLayout canvas, string paneId) =>
        canvas with { Root = SetState(canvas.Root, paneId, "full"), FocusedPaneId = paneId };

    public static CanvasLayout Restore(CanvasLayout canvas) =>
        canvas with { Root = SetStateAll(canvas.Root, "tiled") };

    // -- helpers --------------------------------------------------------------

    private static TileNode Replace(TileNode node, string paneId, Func<PaneNode, TileNode> f) => node switch
    {
        PaneNode p when p.PaneId == paneId => f(p),
        SplitNode s => s with { First = Replace(s.First, paneId, f), Second = Replace(s.Second, paneId, f) },
        _ => node,
    };

    private static TileNode RemoveRec(TileNode node, string paneId)
    {
        if (node is SplitNode s)
        {
            if (s.First is PaneNode fp && fp.PaneId == paneId) return s.Second;
            if (s.Second is PaneNode sp && sp.PaneId == paneId) return s.First;
            return s with { First = RemoveRec(s.First, paneId), Second = RemoveRec(s.Second, paneId) };
        }
        return node;
    }

    private static TileNode ResizeRec(TileNode node, string paneId, double delta, out bool found)
    {
        if (node is PaneNode p) { found = p.PaneId == paneId; return node; }
        var s = (SplitNode)node;
        var first = ResizeRec(s.First, paneId, delta, out var inFirst);
        if (inFirst)
        {
            found = true;
            return s with { First = first, Ratio = Math.Clamp(s.Ratio + delta, 0.1, 0.9) };
        }
        var second = ResizeRec(s.Second, paneId, delta, out var inSecond);
        if (inSecond)
        {
            found = true;
            return s with { Second = second, Ratio = Math.Clamp(s.Ratio - delta, 0.1, 0.9) };
        }
        found = false;
        return s with { First = first, Second = second };
    }

    private static TileNode? SetState(TileNode? node, string paneId, string state) => node switch
    {
        PaneNode p when p.PaneId == paneId => p with { Surface = p.Surface with { State = state } },
        SplitNode s => s with { First = SetState(s.First, paneId, state)!, Second = SetState(s.Second, paneId, state)! },
        _ => node,
    };

    private static TileNode? SetStateAll(TileNode? node, string state) => node switch
    {
        PaneNode p => p with { Surface = p.Surface with { State = state } },
        SplitNode s => s with { First = SetStateAll(s.First, state)!, Second = SetStateAll(s.Second, state)! },
        _ => node,
    };

    private static string? FirstPaneId(TileNode? n) => PaneIds(n).FirstOrDefault();

    private static IEnumerable<string> PaneIds(TileNode? n) => n switch
    {
        PaneNode p => new[] { p.PaneId },
        SplitNode s => PaneIds(s.First).Concat(PaneIds(s.Second)),
        _ => Enumerable.Empty<string>(),
    };
}
```

- [ ] **Step 4: Run tests to verify they pass**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~TileTreeOpsTests"`
Expected: PASS (6 tests).

- [ ] **Step 5: Commit**

```bash
git add src/BeagleTerm.Services/Layout/TileTreeOps.cs tests/BeagleTerm.Tests/Layout/TileTreeOpsTests.cs
git commit -m "feat(layout): pure tile-tree operations (split/remove/resize/focus/zoom)"
```

---

## Task 3: Layout presets

**Files:**
- Create: `src/BeagleTerm.Services/Layout/LayoutPresets.cs`
- Test: `tests/BeagleTerm.Tests/Layout/LayoutPresetsTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
using Xunit;
using BeagleTerm.Layout;

namespace BeagleTerm.Tests.Layout;

public class LayoutPresetsTests
{
    private static List<SurfaceRef> Surfaces(int n) =>
        Enumerable.Range(1, n).Select(i => new SurfaceRef($"s{i}", "pty", $"r{i}", "tiled", "center")).ToList();

    [Fact]
    public void BuildDefault_ProducesSinglePane_WithStreamSurface()
    {
        var canvas = LayoutPresets.BuildDefault("stream-surface-1");
        var pane = Assert.IsType<PaneNode>(canvas.Root);
        Assert.Equal("stream", pane.Surface.SurfaceKind);
        Assert.Equal("stream-surface-1", pane.Surface.SurfaceId);
        Assert.Equal(pane.PaneId, canvas.FocusedPaneId);
    }

    [Fact]
    public void Single_CollapsesToFirstSurface()
    {
        var canvas = LayoutPresets.Apply("single", Surfaces(3), "center");
        Assert.IsType<PaneNode>(canvas.Root);
    }

    [Fact]
    public void TwoCol_ProducesTwoHorizontalPanes()
    {
        var canvas = LayoutPresets.Apply("2-col", Surfaces(2), "center");
        var split = Assert.IsType<SplitNode>(canvas.Root);
        Assert.Equal("h", split.Orientation);
        Assert.IsType<PaneNode>(split.First);
        Assert.IsType<PaneNode>(split.Second);
    }

    [Fact]
    public void MainStack_FirstSurfaceIsMaster_RestStacked()
    {
        var canvas = LayoutPresets.Apply("main+stack", Surfaces(3), "center");
        var split = Assert.IsType<SplitNode>(canvas.Root);
        Assert.Equal("h", split.Orientation);
        // master is the first surface as a single pane
        Assert.Equal("s1", Assert.IsType<PaneNode>(split.First).Surface.SurfaceId);
        // stack side contains the remaining surfaces (nested v-splits)
        Assert.IsType<SplitNode>(split.Second);
    }

    [Fact]
    public void Apply_UnknownPreset_FallsBackToSingle()
    {
        var canvas = LayoutPresets.Apply("nonsense", Surfaces(2), "center");
        Assert.IsType<PaneNode>(canvas.Root);
    }

    [Fact]
    public void Apply_EmptySurfaces_ReturnsEmptyCanvas()
    {
        var canvas = LayoutPresets.Apply("2-col", new List<SurfaceRef>(), "center");
        Assert.Null(canvas.Root);
    }
}
```

- [ ] **Step 2: Run tests to verify they fail**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~LayoutPresetsTests"`
Expected: FAIL — `LayoutPresets` does not exist.

- [ ] **Step 3: Write minimal implementation**

```csharp
namespace BeagleTerm.Layout;

/// <summary>
/// Pure constructors that turn an ordered surface list into a <see cref="CanvasLayout"/>.
/// Presets are just named tree builders over the same model the renderer walks.
/// </summary>
public static class LayoutPresets
{
    private static int _counter;
    private static string NextPaneId() => $"pane-{System.Threading.Interlocked.Increment(ref _counter):x}";

    /// <summary>The back-compat default: one pane hosting the desktop's stream surface.</summary>
    public static CanvasLayout BuildDefault(string streamSurfaceId)
    {
        var surface = new SurfaceRef(streamSurfaceId, "stream", streamSurfaceId, "tiled", "center");
        var pane = new PaneNode(NextPaneId(), surface);
        return new CanvasLayout("center", pane, pane.PaneId);
    }

    public static CanvasLayout Apply(string preset, IReadOnlyList<SurfaceRef> surfaces, string canvasId)
    {
        if (surfaces.Count == 0) return new CanvasLayout(canvasId, null, null);

        TileNode root = preset switch
        {
            "single" => Pane(surfaces[0]),
            "2-col" => Row(surfaces.Take(2).ToList()),
            "3-col" => Row(surfaces.Take(3).ToList()),
            "2x2" => Grid(surfaces.Take(4).ToList()),
            "main+stack" => MainStack(surfaces),
            _ => Pane(surfaces[0]), // unknown → single
        };
        return new CanvasLayout(canvasId, root, FirstPaneId(root));
    }

    private static PaneNode Pane(SurfaceRef s) => new(NextPaneId(), s);

    private static TileNode Row(IReadOnlyList<SurfaceRef> s) => Chain(s, "h");
    private static TileNode Col(IReadOnlyList<SurfaceRef> s) => Chain(s, "v");

    /// <summary>Right-leaning chain of N panes joined by splits of the given orientation.</summary>
    private static TileNode Chain(IReadOnlyList<SurfaceRef> s, string orientation)
    {
        if (s.Count == 1) return Pane(s[0]);
        TileNode node = Pane(s[^1]);
        for (var i = s.Count - 2; i >= 0; i--)
            node = new SplitNode(orientation, 1.0 / (s.Count - i), Pane(s[i]), node);
        return node;
    }

    private static TileNode Grid(IReadOnlyList<SurfaceRef> s)
    {
        if (s.Count <= 2) return Row(s);
        var topRow = Row(s.Take(2).ToList());
        var bottomRow = Row(s.Skip(2).Take(2).ToList());
        return new SplitNode("v", 0.5, topRow, bottomRow);
    }

    private static TileNode MainStack(IReadOnlyList<SurfaceRef> s)
    {
        if (s.Count == 1) return Pane(s[0]);
        var master = Pane(s[0]);
        var stack = Col(s.Skip(1).ToList());
        return new SplitNode("h", 0.6, master, stack);
    }

    private static string? FirstPaneId(TileNode? n) => n switch
    {
        PaneNode p => p.PaneId,
        SplitNode sp => FirstPaneId(sp.First),
        _ => null,
    };
}
```

- [ ] **Step 4: Run tests to verify they pass**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~LayoutPresetsTests"`
Expected: PASS (6 tests).

- [ ] **Step 5: Commit**

```bash
git add src/BeagleTerm.Services/Layout/LayoutPresets.cs tests/BeagleTerm.Tests/Layout/LayoutPresetsTests.cs
git commit -m "feat(layout): named layout presets (single/2-col/3-col/2x2/main+stack)"
```

---

## Task 4: SessionStore `layout_json` column + accessors

**Files:**
- Modify: `src/BeagleTerm.Services/Store/SessionStore.cs` (Migrations array ~line 716; add accessor methods near the Desktops section ~line 137)
- Test: `tests/BeagleTerm.Tests/Store/SessionStoreTests.cs`

- [ ] **Step 1: Write the failing test**

Add to `SessionStoreTests.cs`:

```csharp
[Fact]
public void DesktopLayoutJson_RoundTrips()
{
    using var store = NewStore(); // follow the file's existing store-construction helper/pattern
    store.UpsertDesktop(new Desktop
    {
        Id = "d1", Name = "Desktop 1", SortOrder = 0, IsActive = true,
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    });

    Assert.Null(store.GetDesktopLayoutJson("d1")); // no layout yet

    store.SetDesktopLayoutJson("d1", "{\"hello\":\"world\"}");
    Assert.Equal("{\"hello\":\"world\"}", store.GetDesktopLayoutJson("d1"));
}

[Fact]
public void UpsertDesktop_DoesNotClobber_ExistingLayoutJson()
{
    using var store = NewStore();
    store.UpsertDesktop(new Desktop { Id = "d1", Name = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
    store.SetDesktopLayoutJson("d1", "{\"x\":1}");

    // a normal desktop upsert (rename) must leave layout_json intact
    store.UpsertDesktop(new Desktop { Id = "d1", Name = "B", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
    Assert.Equal("{\"x\":1}", store.GetDesktopLayoutJson("d1"));
}
```

> If `SessionStoreTests.cs` has no `NewStore()` helper, construct the store with the temp-file pattern from `LayoutServiceTests.cs:13-18` inside each test (and dispose it).

- [ ] **Step 2: Run tests to verify they fail**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~SessionStoreTests.DesktopLayoutJson_RoundTrips"`
Expected: FAIL — `GetDesktopLayoutJson`/`SetDesktopLayoutJson` do not exist.

- [ ] **Step 3: Add migration (4) and accessors**

In the `Migrations` array (after the `(3, ...)` entry), add:

```csharp
        (4, """
            ALTER TABLE desktops ADD COLUMN layout_json TEXT;
            """),
```

In the Desktops region (near `UpsertDesktop`), add:

```csharp
    /// <summary>
    /// Reads the per-desktop layout blob (canvases/trees/dock/focus) or null if
    /// the desktop has no saved layout yet. Stored separately from the flat
    /// desktop/process rows so a normal <see cref="UpsertDesktop"/> never touches it.
    /// </summary>
    public string? GetDesktopLayoutJson(string id)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT layout_json FROM desktops WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var ord = reader.GetOrdinal("layout_json");
        return reader.IsDBNull(ord) ? null : reader.GetString(ord);
    }

    public void SetDesktopLayoutJson(string id, string? json)
    {
        lock (_writeLock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE desktops SET layout_json = @json WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@json", (object?)json ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }
```

- [ ] **Step 4: Run tests to verify they pass**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~SessionStoreTests.DesktopLayoutJson"`
Expected: PASS. Also run the existing store schema tests to confirm migration ordering: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~Store"` → all PASS.

- [ ] **Step 5: Commit**

```bash
git add src/BeagleTerm.Services/Store/SessionStore.cs tests/BeagleTerm.Tests/Store/SessionStoreTests.cs
git commit -m "feat(store): layout_json column on desktops + accessors (migration 4)"
```

---

## Task 5: Extend `LayoutSnapshot` with canvas/dock/focus fields

**Files:**
- Modify: `src/BeagleTerm.Services/Layout/LayoutSnapshot.cs`

This is additive: existing `DesktopSnapshot` consumers must keep compiling. Add nullable fields at the END of the record and add snapshot DTOs that mirror the model but are JSON-wire-friendly (reuse the model records directly — they already serialize cleanly).

- [ ] **Step 1: Modify the snapshot record**

Append to `DesktopSnapshot` (new trailing params, nullable, default null):

```csharp
public sealed record DesktopSnapshot(
    string Id,
    string Name,
    int SortOrder,
    bool IsActive,
    string? ForegroundProcessId,
    DateTime CreatedAt,
    IReadOnlyList<ProcessSnapshot> Processes,
    DesktopLayout? Layout = null);   // NEW: canvases/trees/dock/focus; null during migration
```

> Rationale: rather than invent parallel snapshot DTOs, embed the already-serialization-friendly `DesktopLayout` model directly. The `desktop:layout` payload gains a `layout` object per desktop. Existing fields are unchanged and positional, so current call sites (which pass 7 args) still compile because `Layout` is optional.

- [ ] **Step 2: Verify it compiles**

PowerShell tool: `dotnet build src/BeagleTerm.Services/BeagleTerm.Services.csproj`
Expected: BUILD SUCCEEDED (no call sites broke; `Layout` is optional).

- [ ] **Step 3: Commit**

```bash
git add src/BeagleTerm.Services/Layout/LayoutSnapshot.cs
git commit -m "feat(layout): add optional Layout (canvases/dock/focus) to DesktopSnapshot"
```

---

## Task 6: Wire layout into `LayoutService` (default + persist + snapshot)

**Files:**
- Modify: `src/BeagleTerm.Services/Layout/LayoutService.cs`
- Test: `tests/BeagleTerm.Tests/Layout/LayoutServiceTests.cs`

Goal: every desktop has a `DesktopLayout`. If none is loaded from `layout_json`, synthesize the **default single-stream** layout so behavior is unchanged. Persist `layout_json` in `PersistLocked`; load it in `Load`; include it in `SnapshotLocked`.

- [ ] **Step 1: Write the failing tests**

Add to `LayoutServiceTests.cs`:

```csharp
[Fact]
public void GetLayout_DefaultDesktop_HasSingleStreamCanvas()
{
    var svc = new LayoutService(_store);
    var layout = svc.GetLayout().Desktops[0].Layout;

    Assert.NotNull(layout);
    var pane = Assert.IsType<PaneNode>(layout!.Center.Root);
    Assert.Equal("stream", pane.Surface.SurfaceKind);
    Assert.Null(layout.Left.Root);
    Assert.Null(layout.Right.Root);
    Assert.Equal("center", layout.FocusedCanvasId);
}

[Fact]
public void DesktopLayout_PersistsAndReloads()
{
    var svc = new LayoutService(_store);
    var desktopId = svc.GetLayout().Desktops[0].Id;
    var streamSurfaceId = svc.GetLayout().Desktops[0].Layout!.Center.Root is PaneNode p
        ? p.Surface.SurfaceId : "";

    // simulate restart: new service over the same store
    var svc2 = new LayoutService(_store);
    var reloaded = svc2.GetLayout().Desktops.Single(d => d.Id == desktopId).Layout;

    Assert.NotNull(reloaded);
    var pane = Assert.IsType<PaneNode>(reloaded!.Center.Root);
    Assert.Equal(streamSurfaceId, pane.Surface.SurfaceId); // same stream surface id survived
}

[Fact]
public void ExistingProcessBehavior_Unchanged()
{
    // back-compat guard: the flat process list still works exactly as before
    var svc = new LayoutService(_store);
    var d = svc.GetLayout().Desktops[0].Id;
    svc.AddProcess(d, Proc("proc-1", d, foreground: true));

    var snap = svc.GetLayout().Desktops.Single(x => x.Id == d);
    Assert.Single(snap.Processes);
    Assert.Equal("proc-1", snap.ForegroundProcessId);
}
```

- [ ] **Step 2: Run tests to verify they fail**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~LayoutServiceTests.GetLayout_DefaultDesktop_HasSingleStreamCanvas"`
Expected: FAIL — `DesktopSnapshot.Layout` is null (not yet populated).

- [ ] **Step 3: Implement**

In `DesktopEntry` add a mutable layout field:

```csharp
    private sealed class DesktopEntry
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public DateTime CreatedAt { get; init; }
        public string? ForegroundProcessId { get; set; }
        public List<DesktopProcess> Processes { get; } = new();
        public DesktopLayout? Layout { get; set; }   // NEW
    }
```

Add a helper that guarantees a layout:

```csharp
    /// <summary>
    /// Ensures the entry has a layout. Absent one (fresh desktop, or pre-migration
    /// desktop with no layout_json), synthesize the default single-stream canvas so
    /// the GUI renders exactly as it does today. The stream surface id is derived
    /// from the desktop id so it is stable across reloads.
    /// </summary>
    private static DesktopLayout EnsureLayout(DesktopEntry d)
    {
        if (d.Layout is not null) return d.Layout;
        var streamSurfaceId = $"stream-{d.Id}";
        d.Layout = new DesktopLayout(
            new CanvasLayout("left", null, null),
            LayoutPresets.BuildDefault(streamSurfaceId),
            new CanvasLayout("right", null, null),
            new List<SurfaceRef>(),
            "center");
        return d.Layout;
    }
```

In `Load()`, after building each `entry` and before `_desktops.Add(entry)`, load the blob:

```csharp
                entry.Layout = LayoutJson.Deserialize(_store.GetDesktopLayoutJson(d.Id));
```

In `SnapshotLocked()`, pass the layout (calling `EnsureLayout` so the snapshot is never missing one):

```csharp
            desktops.Add(new DesktopSnapshot(
                d.Id, d.Name, i, d.Id == _activeDesktopId,
                d.ForegroundProcessId, d.CreatedAt, procs,
                EnsureLayout(d)));
```

In `PersistLocked()`, after `_store.UpsertDesktop(...)` for each desktop, write the layout blob:

```csharp
            _store.SetDesktopLayoutJson(d.Id, LayoutJson.Serialize(EnsureLayout(d)));
```

Add `using BeagleTerm.Layout;`? (Already in namespace `BeagleTerm.Layout`, so the new types are in scope — no using needed.)

- [ ] **Step 4: Run tests to verify they pass**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~LayoutServiceTests"`
Expected: PASS — including the pre-existing LayoutService tests (back-compat).

- [ ] **Step 5: Run the full layout + store suites**

PowerShell tool: `dotnet test tests/BeagleTerm.Tests/ --filter "FullyQualifiedName~Layout|FullyQualifiedName~Store"`
Expected: PASS. (Note the known-flaky `ExecuteAsync_AddsToHistory` is unrelated and not in this filter.)

- [ ] **Step 6: Commit**

```bash
git add src/BeagleTerm.Services/Layout/LayoutService.cs tests/BeagleTerm.Tests/Layout/LayoutServiceTests.cs
git commit -m "feat(layout): default single-stream layout, persist+reload layout_json, in snapshot"
```

---

## Phase 1 Done — Definition of Done

- [ ] All new unit tests pass; pre-existing Layout + Store tests still pass.
- [ ] `dotnet build` of the solution succeeds.
- [ ] No frontend change; running the app shows a single-pane stream desktop exactly as before (the `layout` field is present in `desktop:layout` but unused by the current frontend).
- [ ] `layout_json` survives a simulated restart (covered by `DesktopLayout_PersistsAndReloads`).

---

## Roadmap — Phases 2–5 (separate plans, written when reached)

- **Phase 2 — Frontend rendering.** `CanvasStage.svelte`, `Canvas.svelte` (recursive split/pane renderer), `TileFrame.svelte`, a `PaneHost` mapping `surfaceKind` → existing renderers (stream → current `Terminal`/execution list, `pty` → `InlinePtyTerminal`). Reuse `onHide`/`onShow` + `ExecutionRenderState` so PTYs are never remounted on re-tile/canvas-switch (see `.claude/rules/no-dom-state.md`, `uniform-pty-behavior.md`). Stream + PTY surfaces first. E2E: PTY-survival across tiling.
- **Phase 3 — Keybindings + slash commands.** Add the Alt-layer tiling bindings to the `global` context in `keybindings.svelte.ts` (move `desktop:kill-all` to `Ctrl+Alt+Shift+K`); add `layout:*` message handlers in `LayoutHandler.cs`/`LayoutService.cs` wired to the Task 2/3 ops; parse `/layout /split /focus /panel /tile /resize` in `Terminal.svelte`. Remote ops run on remote resources per the tmux rule.
- **Phase 4 — CLI scripting + feedback layer.** `/layout save/load/apply/export/default`; verb-script vs JSON-tree apply; activation-ring theme slots (`intent-focus`, `intent-focus-canvas`) in `slots.ts` + `dark.ts`/`light.ts` + `global.css`; `Throbber.svelte`; click-to-focus toast extension of `NotificationToast`.
- **Phase 5 — Remaining surface kinds.** Viewers, object/data widgets, jobs as panes; AI-chat last (blocked on `LocalSessionBridge` per project memory — until then an AI-chat pane renders from GUI state but is placed by the backend tree).

### Carry-forward notes (from plan review — address in later phases, not Phase 1)
- **`ReplaceLayout` drops the tree.** `LayoutService.ReplaceLayout` rebuilds entries with `Layout=null`, so `EnsureLayout` synthesizes a fresh default and overwrites any saved tree on that path. Harmless in Phase 1 (no real trees), but Phase 2/3 must carry the layout through `ReplaceLayout` (extend `DesktopInput` with an optional layout) or stop using it for layout-bearing restores.
- **`GetLayout()` reloads on every read.** It calls `Load()` each time, re-deserializing `layout_json` and discarding unpersisted in-memory layout edits. Phase 3 `layout:*` mutators must `PersistLocked()` before the next read relies on the change (the existing mutators already do this).
- **Pane ids aren't stable across restart.** `LayoutPresets.NextPaneId` is a process-global counter; only `SurfaceId`s are stable. Phase 2 focus-by-`paneId` persistence needs deterministic/persisted pane ids (e.g. derive from surface id, or persist the generated ids — which Phase 1 already does inside `layout_json`, so reload preserves them; only *freshly synthesized* defaults get new ids).

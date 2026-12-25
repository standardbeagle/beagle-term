<script lang="ts">
  /**
   * Module Map panel: the project's module dependency graph, drawn as hand-rolled SVG over the
   * pure layered layout in `module-map-layout.ts` (no graph library: it would be the heaviest thing
   * on the page for a few dozen nodes).
   *
   * Nodes are sized by lines of code (or symbols), edges are imports (solid) and calls (dashed),
   * the kind filter is persisted with the panel, and wheel/drag zoom and pan. Clicking a module
   * selects it and shows its stats and one-line summary; "Summary" opens a Code Summary panel
   * scoped to it.
   */
  import { count } from '$lib/utils/formats.svelte';
  import { onMount } from 'svelte';
  import type { CodeEdgeKind, CodeIntelClient, CodeModuleNode } from '$lib/stores/code-intel.svelte';
  import { relativeToProject, scopeOf } from '$lib/stores/code-intel.svelte';
  import type { PanelArgs } from '$lib/stores/widget-panel-kinds.svelte';
  import { getConnectionKind, getHostname } from '$lib/utils/source';
  import { nextRead, type OnPanelData } from '$lib/utils/read-order';
  import { EDGE_KINDS, parseKinds, readModulesData } from './code-panels';
  import { fitView, layoutModuleMap, neighbourhood, zoomAt, type SizeMetric } from './module-map-layout';
  import CodeIntelEmpty from './CodeIntelEmpty.svelte';

  interface Props {
    data: Record<string, unknown>;
    client: CodeIntelClient;
    connected?: boolean;
    onData?: OnPanelData;
    onOpen?: (path: string, line?: number) => void;
    onSpawn?: (kind: string, args: PanelArgs | null) => void;
  }

  let { data, client, connected = true, onData, onSpawn }: Props = $props();

  const graph = $derived(readModulesData(data));
  const kinds = $derived(parseKinds(data.kinds));
  const root = $derived(client.target?.root ?? '');
  const host = $derived.by(() => {
    const sm = client.target?.sessionManagerId;
    return sm && getConnectionKind(sm) !== 'local' ? getHostname(sm) ?? null : null;
  });

  let sizeBy = $state<SizeMetric>('loc');
  const layout = $derived(graph ? layoutModuleMap(graph.nodes, graph.edges, { kinds, sizeBy }) : null);

  let selectedId = $state<string | null>(null);
  let hoverId = $state<string | null>(null);
  const focusId = $derived(hoverId ?? selectedId);
  const near = $derived(focusId !== null && layout ? neighbourhood(layout.edges, focusId) : null);
  const selected = $derived(layout?.modules.find((m) => m.id === selectedId) ?? null);

  let detail = $state<{ id: string; text: string | null; loading: boolean } | null>(null);

  let viewport: HTMLDivElement | undefined = $state();
  let view = $state({ x: 0, y: 0, k: 1 });
  let drag: { px: number; py: number; vx: number; vy: number; moved: boolean } | null = null;
  let destroyed = false;
  let fittedFor: object | null = null;

  function fit(): void {
    if (!layout || !viewport) return;
    view = fitView(layout.width, layout.height, viewport.clientWidth, viewport.clientHeight);
  }

  // Fit once per new layout; after that the view is the user's.
  $effect(() => {
    if (layout && viewport && fittedFor !== layout) {
      fittedFor = layout;
      fit();
    }
  });

  onMount(() => () => { destroyed = true; });

  function setKind(kind: CodeEdgeKind): void {
    const next = kinds.includes(kind) ? kinds.filter((k) => k !== kind) : [...kinds, kind];
    // Never none: an empty filter reads back as "all", which would make the toggle feel broken.
    if (next.length === 0) return;
    onData?.({ ...data, kinds: EDGE_KINDS.filter((k) => next.includes(k)).join(',') });
  }

  async function select(node: CodeModuleNode): Promise<void> {
    if (drag?.moved) return;
    selectedId = selectedId === node.id ? null : node.id;
    if (selectedId === null || !connected) { detail = null; return; }
    const id = node.id;
    detail = { id, text: null, loading: true };
    const outcome = await client.summary({ path: node.path }, { lane: 'module-detail' });
    if (destroyed || detail?.id !== id) return;
    if (!outcome.ok) { detail = { id, text: null, loading: false }; return; }
    const v = outcome.value;
    detail = { id, text: v.available ? (v.text || v.modules[0]?.summary || null) : (v.reason ?? null), loading: false };
  }

  async function reload(): Promise<void> {
    if (!connected) return;
    const asked = nextRead();
    const outcome = await client.modules({ depth: graph?.depth ?? undefined, path: graph?.path ?? undefined });
    if (destroyed || !outcome.ok) return;
    onData?.({ ...outcome.value, ...(graph?.depth ? { depth: graph.depth } : {}), ...(graph?.path ? { path: graph.path } : {}), ...(data.kinds ? { kinds: data.kinds } : {}) }, { asked });
  }

  function onWheel(e: WheelEvent): void {
    if (!viewport) return;
    e.preventDefault();
    const rect = viewport.getBoundingClientRect();
    view = zoomAt(view, e.clientX - rect.left, e.clientY - rect.top, e.deltaY < 0 ? 1.15 : 1 / 1.15);
  }

  function onPointerDown(e: PointerEvent): void {
    if (e.button !== 0) return;
    drag = { px: e.clientX, py: e.clientY, vx: view.x, vy: view.y, moved: false };
  }

  function onPointerMove(e: PointerEvent): void {
    if (!drag) return;
    const dx = e.clientX - drag.px;
    const dy = e.clientY - drag.py;
    if (!drag.moved && Math.hypot(dx, dy) < 4) return;
    if (!drag.moved) (e.currentTarget as Element).setPointerCapture?.(e.pointerId);
    drag.moved = true;
    view = { ...view, x: drag.vx + dx, y: drag.vy + dy };
  }

  function onPointerUp(): void {
    // Cleared after the click that ends a drag has been seen and ignored.
    const d = drag;
    setTimeout(() => { if (drag === d) drag = null; }, 0);
  }

  function zoomBy(factor: number): void {
    if (!viewport) return;
    view = zoomAt(view, viewport.clientWidth / 2, viewport.clientHeight / 2, factor);
  }

  const PALETTE = ['ansi-blue', 'ansi-green', 'ansi-magenta', 'ansi-yellow', 'ansi-cyan', 'ansi-red', 'ansi-bright-blue', 'ansi-bright-green'];
  function colorFor(language: string): string {
    let h = 0;
    for (const c of language || '?') h = (h * 31 + c.charCodeAt(0)) >>> 0;
    return `var(--${PALETTE[h % PALETTE.length]})`;
  }
  const strokeFor = (w: number) => Math.min(4, 0.8 + Math.log2(1 + w) * 0.6);
</script>

<div class="module-map">
  {#if !graph}
    <div class="placeholder" role="status">{connected ? 'Loading module map…' : 'No module map loaded.'}</div>
  {:else if !graph.available}
    <CodeIntelEmpty reason={graph.reason} hint={graph.hint} {host} onRetry={connected ? reload : undefined} />
  {:else if graph.nodes.length === 0}
    <div class="placeholder" role="status">No modules found in {relativeToProject(root, graph.path ?? root) || 'this project'}.</div>
  {:else if layout}
    <div class="toolbar">
      <div class="group" role="group" aria-label="Edge kinds">
        {#each EDGE_KINDS as kind (kind)}
          <button type="button" class="chip {kind}" class:on={kinds.includes(kind)} aria-pressed={kinds.includes(kind)} onclick={() => setKind(kind)}>
            <span class="swatch"></span>{kind === 'import' ? 'imports' : 'calls'}
          </button>
        {/each}
      </div>
      <label class="size">size
        <select bind:value={sizeBy}>
          <option value="loc">lines</option>
          <option value="symbols">symbols</option>
        </select>
      </label>
      <div class="group zoom">
        <button type="button" class="chip" aria-label="Zoom out" onclick={() => zoomBy(1 / 1.25)}>−</button>
        <button type="button" class="chip" aria-label="Zoom in" onclick={() => zoomBy(1.25)}>+</button>
        <button type="button" class="chip" onclick={fit}>fit</button>
      </div>
      {#if layout.omitted > 0}<span class="muted">{layout.omitted} smaller modules not shown</span>{/if}
    </div>

    <div
      class="viewport"
      bind:this={viewport}
      onwheel={onWheel}
      onpointerdown={onPointerDown}
      onpointermove={onPointerMove}
      onpointerup={onPointerUp}
      onpointercancel={onPointerUp}
      role="presentation"
    >
      <svg width="100%" height="100%" aria-label="Module dependency map">
        <defs>
          <marker id="mm-arrow" viewBox="0 0 8 8" refX="7" refY="4" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
            <path d="M0,0 L8,4 L0,8 z" class="arrow" />
          </marker>
        </defs>
        <g transform="translate({view.x},{view.y}) scale({view.k})">
          {#each layout.edges as e (e.from + '>' + e.to + ':' + e.kind)}
            <path
              d={e.d}
              class="edge {e.kind}"
              class:back={e.back}
              class:dim={near && !(near.has(e.from) && near.has(e.to) && (e.from === focusId || e.to === focusId))}
              stroke-width={strokeFor(e.weight)}
              marker-end="url(#mm-arrow)"
            />
          {/each}
          {#each layout.modules as m (m.id)}
            <g
              class="node"
              class:selected={m.id === selectedId}
              class:dim={near && !near.has(m.id)}
              transform="translate({m.x},{m.y})"
              role="button"
              tabindex="0"
              aria-label="{m.node.name}: {m.node.files} files, {m.node.loc} lines"
              onclick={() => select(m.node)}
              onkeydown={(e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); void select(m.node); } }}
              onpointerenter={() => { hoverId = m.id; }}
              onpointerleave={() => { if (hoverId === m.id) hoverId = null; }}
            >
              <circle r={m.r} style:fill={colorFor(m.node.language)} />
              <text y={m.r + 12} text-anchor="middle">{m.node.name}</text>
            </g>
          {/each}
        </g>
      </svg>
    </div>

    {#if selected}
      <aside class="detail" aria-live="polite">
        <div class="detail-head">
          <span class="name" title={selected.node.path}>{relativeToProject(root, selected.node.path) || selected.node.name}</span>
          {#if onSpawn}
            <button type="button" class="link" disabled={!connected} onclick={() => { const scope = scopeOf(selected.node.path); onSpawn('codeSummary', scope ? { path: scope } : null); }}>Summary</button>
          {/if}
          <button type="button" class="link" aria-label="Clear selection" onclick={() => { selectedId = null; detail = null; }}>✕</button>
        </div>
        <div class="muted">
          {selected.node.language || 'unknown'} · {selected.node.files} files · {selected.node.symbols} symbols · {count(selected.node.loc)} lines
        </div>
        {#if detail?.id === selected.id}
          {#if detail.loading}<div class="muted">Summarising…</div>
          {:else if detail.text}<p class="prose">{detail.text}</p>{/if}
        {/if}
      </aside>
    {/if}
  {/if}
</div>

<style>
  .module-map { display: flex; flex-direction: column; gap: 6px; font-size: 0.82rem; color: var(--text-primary); min-height: 0; }
  .placeholder { color: var(--text-muted); padding: 8px 0; }
  .toolbar { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
  .group { display: flex; gap: 4px; }
  .chip {
    font: inherit; font-size: 0.75rem; padding: 1px 8px; display: inline-flex; align-items: center; gap: 4px;
    border: 1px solid var(--border); border-radius: 999px; background: none; color: var(--text-muted); cursor: pointer;
  }
  .chip.on { background: var(--surface-selected); color: var(--text-primary); }
  .chip .swatch { width: 12px; height: 0; border-top: 2px solid var(--text-muted); }
  .chip.call .swatch { border-top-style: dashed; }
  .size { display: inline-flex; gap: 4px; align-items: center; color: var(--text-muted); font-size: 0.75rem; }
  .size select { font: inherit; background: var(--surface-raised); color: var(--text-primary); border: 1px solid var(--border); border-radius: 4px; }
  .muted { color: var(--text-muted); font-size: 0.75rem; }
  .viewport {
    height: 340px; border: 1px solid var(--border); border-radius: 4px; background: var(--surface-base);
    overflow: hidden; cursor: grab; touch-action: none;
  }
  .viewport:active { cursor: grabbing; }
  svg { display: block; }
  .edge { fill: none; stroke: var(--text-subtle); opacity: 0.7; }
  .edge.call { stroke-dasharray: 4 3; }
  .edge.back { stroke: var(--intent-warning); opacity: 0.55; }
  .edge.dim { opacity: 0.12; }
  .arrow { fill: var(--text-subtle); }
  .node { cursor: pointer; outline: none; }
  .node circle { stroke: var(--surface-base); stroke-width: 1.5; opacity: 0.9; }
  .node:hover circle, .node:focus-visible circle { stroke: var(--text-primary); }
  .node.selected circle { stroke: var(--accent); stroke-width: 3; }
  .node.dim { opacity: 0.25; }
  .node text { font-size: 10px; fill: var(--text-primary); pointer-events: none; }
  .detail { border-top: 1px solid var(--border); padding-top: 6px; display: flex; flex-direction: column; gap: 4px; }
  .detail-head { display: flex; align-items: center; gap: 8px; }
  .detail-head .name { font-family: var(--font-mono); font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
  .link { font: inherit; font-size: 0.75rem; background: none; border: none; padding: 0; color: var(--accent); cursor: pointer; }
  .link:disabled { color: var(--text-subtle); cursor: default; }
  .prose { margin: 0; white-space: pre-wrap; line-height: 1.4; }
</style>

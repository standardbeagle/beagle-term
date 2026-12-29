<script lang="ts">
  /**
   * The filter's results (spec v11 §5.2, §4.4): the current lens as one flat list, in position
   * order, under a "Matching “q”" section line — or the no-match state.
   *
   * A flat `role="tree"` of level-1 items (§5.3), so a screen reader hears the same kind of list
   * the lens is. Matched spans are underlined; a child carries its desktop as a breadcrumb.
   *
   * Keys are the rail's (§5.1): arrows, Home and End walk; ↑ on the first row goes back to the
   * field and `/` returns to it with its text selected; Enter opens and goes, Ctrl+Enter opens and
   * stays; Esc clears the filter and lands on the lens. Opening is `rail-open`, the tree's own.
   * Focus among the results is component state: the list is rebuilt on every keystroke and its
   * rows outlive nothing.
   */
  import { tick } from 'svelte';
  import { keybindingsStore, type RailAction } from '$lib/stores/keybindings.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { hostDesktopsStore } from '$lib/stores/host-desktops.svelte';
  import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { asksFirst, performHostAct } from '$lib/utils/connection-summary';
  import { RAIL_KEYS_ATTR, isTextEntry, recoverFocus } from '$lib/utils/rail-keys';
  import { openDesktop, openNode } from '$lib/utils/rail-open';
  import { workFocusOf } from '$lib/utils/rail-nodes';
  import {
    filterResultAccessibleName,
    markedPieces,
    type FilterResult,
    type MarkedText
  } from '$lib/utils/rail-filter';
  import ConsoleIcon from '../ConsoleIcon.svelte';
  import { consoleConnecting, consoleMachine } from '$lib/stores/console-identity';
  import type { DesktopProcess } from '$lib/types/desktop';
  import StateOrb from './StateOrb.svelte';
  import { ORB_OF } from './NodeRow.svelte';
  import RailIcon, { type RailIconName } from './rail-icons.svelte';

  interface Props {
    /** The list's id, which the field names in `aria-controls`. */
    id: string;
    results: FilterResult[];
    query: string;
    /** Back to the field (↑ on the first row, `/`). */
    onField: (select: boolean) => void;
    /** Esc: the filter is cleared and focus goes to the lens. */
    onClear: () => void;
    /** "Search everything in Go to…". */
    onGoto: (query: string) => void;
    onFocusWork?: (opts?: { executionId?: string }) => void;
    onDiagnose?: (uri: string) => void;
  }

  let { id, results, query, onField, onClear, onGoto, onFocusWork, onDiagnose }: Props = $props();

  let overlayManager: ReturnType<typeof getOverlayManager> | undefined;
  try {
    overlayManager = getOverlayManager();
  } catch {
    overlayManager = undefined;
  }

  let listEl: HTMLDivElement | undefined = $state();
  let focused = $state<string | null>(null);
  let focusInList = false;

  const keys = $derived(results.map((r) => r.key));
  const tabStop = $derived(focused && keys.includes(focused) ? focused : (keys[0] ?? null));

  // A focused row the next keystroke filtered out: focus moves to its neighbour in the new list,
  // never out of the list while the list has rows.
  let prevKeys: string[] = [];
  $effect(() => {
    const next = keys;
    const lost = focused;
    if (lost && !next.includes(lost)) {
      const to = recoverFocus(prevKeys, next, lost, () => true);
      focused = to;
      if (focusInList && to) void tick().then(() => rowEl(to)?.focus());
    }
    prevKeys = next;
  });

  function rowEl(key: string): HTMLElement | null {
    return listEl?.querySelector<HTMLElement>(`[data-row-key="${CSS.escape(key)}"]`) ?? null;
  }

  function focusKey(key: string | null) {
    if (!key) return;
    focused = key;
    rowEl(key)?.focus();
  }

  export function focusFirst(): boolean {
    const first = keys[0];
    if (!first) return false;
    focusKey(first);
    return true;
  }

  export function hasFocus(): boolean {
    return !!listEl && listEl.contains(document.activeElement);
  }

  /** Enter in the field: the first result, as if it were focused. False when there is none. */
  export function openFirst(go: boolean): boolean {
    const first = results[0];
    if (!first) return false;
    open(first, go);
    return true;
  }

  /**
   * Opening a result does what its row in the lens does. A desktop or a child opened to GO ends
   * the filter — the user found what they were looking for — and hands focus to the work. Acts
   * that leave the user in the rail (a host's reconnect, an attach or reattach still in flight)
   * keep the filter, so the row they acted on stays in view with its new state.
   */
  function open(r: FilterResult, go: boolean) {
    const t = r.target;
    switch (t.to) {
      case 'desktop':
        openDesktop(t.desktopId);
        break;
      case 'node':
        openNode(t.node.activate, overlayManager);
        break;
      case 'host-note': {
        // The desktop asks, with both answers.
        if (asksFirst(t.note)) { openDesktop(t.desktopId); break; }
        const primary = t.note.acts[0];
        if (primary && !primary.disabled) {
          performHostAct(primary.act, t.hostKey, {
            desktopId: t.desktopId,
            diagnose: (uri) => onDiagnose?.(uri),
            newDesktop: (uri) => hostDesktopsStore.createOn(uri)
          });
        }
        return;
      }
      case 'host-desktop':
        if (t.attachable) void hostDesktopsStore.attach(t.hostKey, t.desktopId);
        else if (t.stale) performHostAct('reconnect', t.hostKey);
        return;
      case 'closed':
        void desktopStore.reattachDesktop(t.desktopId);
        return;
    }
    if (go) {
      railStore.closeFilter();
      if (!(t.to === 'node' && t.node.activate.to === 'chat')) onFocusWork?.(workFocusOf(t.to === 'node' ? t.node.activate : null));
    } else {
      const key = r.key;
      void tick().then(() => rowEl(key)?.focus());
    }
  }

  function closeResult(r: FilterResult, e: KeyboardEvent) {
    if (r.target.to === 'desktop') {
      if (desktopStore.desktops.length > 1) desktopStore.closeDesktop(r.target.desktopId);
      return;
    }
    const keyName = e.key === 'Delete' ? 'Delete' : 'Ctrl+W';
    railStore.noteConsumedKey(keyName, `${keyName} closes a desktop. Focus a desktop row to do that.`);
  }

  function run(action: RailAction, r: FilterResult, e: KeyboardEvent) {
    const at = keys.indexOf(r.key);
    switch (action) {
      case 'rail:next': focusKey(keys[Math.min(keys.length - 1, at + 1)] ?? null); break;
      case 'rail:prev':
        if (at <= 0) onField(false);
        else focusKey(keys[at - 1]);
        break;
      case 'rail:first': focusKey(keys[0] ?? null); break;
      case 'rail:last': focusKey(keys.at(-1) ?? null); break;
      case 'rail:open': open(r, true); break;
      case 'rail:open-stay': open(r, false); break;
      case 'rail:toggle': open(r, true); break;
      case 'rail:close': closeResult(r, e); break;
      case 'rail:undo': railStore.undoLast(); break;
      case 'rail:leave': onClear(); break;
      case 'rail:filter': onField(true); break;
      // A flat list: nothing expands, nothing moves, nothing is renamed from a result.
      default: break;
    }
  }

  function onKeydown(e: KeyboardEvent) {
    const target = e.target as HTMLElement;
    if (e.isComposing || isTextEntry(target)) return;
    const action = keybindingsStore.matchRailAction(e);
    if (!action) return;
    const key = target.closest<HTMLElement>('[data-row-key]')?.dataset.rowKey;
    const r = key ? results.find((x) => x.key === key) : undefined;
    if (!r) return;
    e.preventDefault();
    e.stopPropagation();
    run(action, r, e);
  }

  function onFocusIn(e: FocusEvent) {
    focusInList = true;
    const key = (e.target as HTMLElement).closest<HTMLElement>('[data-row-key]')?.dataset.rowKey;
    if (key) focused = key;
  }

  function onFocusOut(e: FocusEvent) {
    const to = e.relatedTarget as Node | null;
    if (!to || !listEl?.contains(to)) focusInList = false;
  }

  /** The desktop's console, when the result is one: it says the machine its next command runs on. */
  function consoleOf(r: FilterResult): DesktopProcess | undefined {
    const n = r.target.to === 'node' ? r.target.node : null;
    return n?.kind === 'process' && n.console ? desktopStore.desktops.find((d) => d.id === n.desktopId)?.processes.find((p) => p.id === n.processId) : undefined;
  }

  function glyphOf(r: FilterResult): RailIconName {
    const t = r.target;
    if (t.to === 'node') {
      const n = t.node;
      return n.kind === 'agent' ? 'agent'
        : n.kind === 'task' ? 'task'
        : (n.kind === 'process' && n.tile) || (n.kind === 'terminal' && n.pty) ? 'tty'
        : 'shell';
    }
    if (t.to === 'host-note' || t.to === 'host-desktop') return 'ssh';
    return 'sessions';
  }
</script>

{#snippet marked(t: MarkedText)}
  {#each markedPieces(t) as piece, i (i)}{#if piece.hit}<u>{piece.text}</u>{:else}{piece.text}{/if}{/each}
{/snippet}

<div class="results" data-testid="rail-filter-results">
  <div class="sec" aria-hidden="true">
    <span class="sec-t">Matching “{query.trim()}”</span>
    <span class="n">{results.length}</span>
    <span class="line"></span>
  </div>

  {#if results.length === 0}
    <div class="estate" data-testid="rail-filter-empty">
      <b>Nothing matches “{query.trim()}”.</b>
      <span>Searched names, commands, hosts, branches and states.</span>
      <button type="button" class="lnk" onclick={() => onGoto(query.trim())}>Search everything in Go to…</button>
    </div>
  {:else}
    <!-- svelte-ignore a11y_interactive_supports_focus -->
    <div
      bind:this={listEl}
      {id}
      class="list"
      role="tree"
      aria-label={`Matching ${query.trim()}`}
      {...{ [RAIL_KEYS_ATTR]: '' }}
      onkeydown={onKeydown}
      onfocusin={onFocusIn}
      onfocusout={onFocusOut}
    >
      {#each results as r, i (r.key)}
        {@const orb = r.status ? ORB_OF[r.status] : null}
        {@const cli = consoleOf(r)}
        {@const machine = cli ? consoleMachine(cli)?.label : undefined}
        <!-- svelte-ignore a11y_click_events_have_key_events (the list owns the keys) -->
        <div
          class="row"
          class:two={r.meta.length > 0 || !!r.crumb || !!machine}
          role="treeitem"
          aria-level={1}
          aria-selected={false}
          aria-posinset={i + 1}
          aria-setsize={results.length}
          aria-label={machine ? `${machine}, ${filterResultAccessibleName(r)}` : filterResultAccessibleName(r)}
          tabindex={r.key === tabStop ? 0 : -1}
          data-row-key={r.key}
          data-target={r.target.to}
          onclick={() => { focused = r.key; open(r, true); }}
        >
          <span class="lead">
            {#if cli}
              <ConsoleIcon state={orb} connecting={consoleConnecting(cli)} />
            {:else if orb}
              <StateOrb state={orb} flow={orb === 'working'} halo={orb === 'needs'} />
            {:else}
              <span class="glyph"><RailIcon name={glyphOf(r)} /></span>
            {/if}
          </span>
          <span class="tx">
            <span class="t" class:mono={r.target.to === 'node'}>{@render marked(r.title)}</span>
            {#if r.meta.length > 0 || r.crumb || machine}
              <span class="m">
                {#if machine}<span class="ph">{machine}</span>{/if}
                {#each r.meta as m, j (j)}
                  <span class="ph" class:d={j > 0 || !!machine}>{@render marked(m)}</span>
                {/each}
                {#if r.crumb}<span class="ph crumb" class:d={r.meta.length > 0 || !!machine}>in {r.crumb}</span>{/if}
              </span>
            {/if}
          </span>
        </div>
      {/each}
    </div>
  {/if}
</div>

<style>
  .results {
    display: flex;
    flex-direction: column;
  }

  /* The section line (§7.2): sticky, so the count stays in view; 38px kept clear on the right. */
  .sec {
    position: sticky;
    top: 0;
    z-index: 2;
    display: flex;
    align-items: center;
    gap: 6px;
    min-height: 30px;
    padding: 10px 38px 4px 14px;
    box-sizing: border-box;
    background: var(--rail-bg);
    color: var(--text-muted);
    font-size: var(--fs-label);
    font-weight: 600;
    letter-spacing: 0.08em;
    text-transform: uppercase;
    white-space: nowrap;
  }

  .sec-t {
    overflow: hidden;
    text-overflow: ellipsis;
    min-width: 0;
  }

  .n {
    letter-spacing: 0;
    font-weight: 400;
  }

  .line {
    flex: 1;
    min-width: 8px;
    height: 1px;
    background: var(--border);
  }

  .estate {
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 6px;
    margin: 10px 14px;
    color: var(--text-muted);
    font-size: var(--fs-meta);
    overflow-wrap: anywhere;
  }

  .estate b {
    color: var(--text-primary);
    font-weight: 600;
  }

  .lnk {
    padding: 0;
    border: none;
    background: none;
    color: var(--accent);
    font: inherit;
    font-weight: 600;
    cursor: pointer;
    border-radius: 2px;
  }

  .lnk:hover {
    text-decoration: underline;
  }

  .lnk:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
  }

  .list {
    display: flex;
    flex-direction: column;
    padding: 0 0 0 8px;
  }

  .row {
    display: flex;
    align-items: flex-start;
    gap: 6px;
    min-height: 26px;
    margin: 0 6px 0 0;
    padding: 4px 6px;
    border-radius: 4px;
    cursor: pointer;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
    outline: none;
  }

  .row.two {
    min-height: 40px;
  }

  .row:hover {
    background: var(--rail-hover);
  }

  .row:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }

  .lead {
    flex: none;
    width: 14px;
    height: 18px;
    display: grid;
    place-items: center;
  }

  .glyph {
    display: grid;
    color: var(--text-muted);
  }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
  }

  .t,
  .m {
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  .t.mono {
    font-family: var(--font-mono, inherit);
  }

  .m {
    color: var(--text-subtle);
  }

  .ph.d::before {
    content: '·';
    padding: 0 4px;
  }

  u {
    text-decoration-thickness: 1px;
    text-underline-offset: 2px;
    color: var(--text-primary);
  }
</style>

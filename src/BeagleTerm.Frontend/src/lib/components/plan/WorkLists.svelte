<script lang="ts">
  /**
   * The backlog's items in their parts, as Next days and a project's page show them: running now, ready to run, entered with
   * the reason, and what has ended behind a link. Up and Down go through the page's move, which shows the effect first.
   */
  import { onMount } from 'svelte';
  import { count } from '$lib/utils/formats.svelte';
  import { moveChoices, moveByKey } from '$lib/utils/plan-days';
  import { shownOf } from '$lib/utils/plan-overview';
  import { plural } from '$lib/utils/plan-words';
  import type { PlanAxis } from '$lib/utils/plan-time';
  import { allRows, dropTarget, placeBeside, stepMove, type WorkPart, type WorkParts, type WorkRow as Row } from '$lib/utils/work-list';
  import { canRetry, hasTerminal, isWaiting } from '$lib/utils/backlog';
  import { createListFocus } from '$lib/utils/list-focus.svelte';
  import { registerNavView, stepIndex, type NavAnswer, type NavContext } from '$lib/stores/view-nav';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planAccess } from '$lib/stores/plan-access.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { workActs } from '$lib/stores/work-acts.svelte';
  import type { WorkMove } from '$lib/stores/work-move.svelte';
  import ContextMenu, { type ContextMenuItem } from '../ContextMenu.svelte';
  import SortableList from '../SortableList.svelte';
  import WorkRefused from './WorkRefused.svelte';
  import WorkRow from './WorkRow.svelte';

  interface Props {
    parts: WorkParts;
    now: number;
    axis?: PlanAxis | null;
    move: WorkMove;
    manyHosts: boolean;
    showProject?: boolean;
    /** The id of the item whose detail is open. */
    picked: string | null;
    onPick: (id: string | null) => void;
    /** Opens an item to change what was asked. With it, items that wait are also ordered and given a priority in their rows. */
    onEdit?: (id: string) => void;
  }
  let { parts, now, axis = null, move, manyHosts, showProject = true, picked, onPick, onEdit }: Props = $props();

  const MOST: Record<WorkPart, number> = { running: 20, ready: 15, queued: 15, entered: 15, finished: 10, failed: 10 };
  let whole = $state<WorkPart[]>([]);
  let ended = $state<'finished' | 'failed' | null>(null);
  const may = $derived({ start: planAccess.mayMove, manage: planAccess.mayManage });
  const drawn = (part: WorkPart) => shownOf(parts[part], whole.includes(part) || move.looking, MOST[part]);
  /** The rows on screen, which the keyboard and the commands go through. */
  const listed = $derived(allRows({
    running: drawn('running').shown, ready: drawn('ready').shown, queued: drawn('queued').shown, entered: drawn('entered').shown,
    finished: ended === 'finished' ? drawn('finished').shown : [], failed: ended === 'failed' ? drawn('failed').shown : []
  }));
  const detailOpen = $derived(allRows(parts).some((r) => r.item.id === picked));
  const lineOf = (r: Row) => projectPlanStore.lines.find((l) => l.hostKey === r.hostKey)?.plan.items ?? [];
  const open = (r: Row) => onPick(r.item.id);

  const HEADS: Array<{ part: WorkPart; title: string; note: (n: number) => string }> = [
    { part: 'running', title: 'Running now', note: (n) => plural(n, 'agent', 'agents') },
    { part: 'ready', title: 'Ready to run', note: (n) => `${count(n)}, any of these can start at any time, in any order` },
    { part: 'queued', title: 'In line', note: (n) => `${count(n)}, started first to last` },
    { part: 'entered', title: 'Entered', note: (n) => `${count(n)}, not ready yet, and why` }
  ];

  function stepOf(r: Row) {
    if (onEdit && may.manage && r.item.state === 'entered' && r.planned?.place == null) {
      const [up, down] = (['up', 'down'] as const).map((d) => placeBeside(backlogStore.itemsOn(r.hostKey), r, d));
      return up || down ? { up: up !== null, down: down !== null, go: (d: 'up' | 'down') => { const to = d === 'up' ? up : down; if (to) void workActs.reorder(r, to); } } : undefined;
    }
    if (r.planned?.place == null || (r.item.state !== 'ready' && r.item.state !== 'queued')) return undefined;
    const [up, down] = [stepMove(lineOf(r), r, 'up'), stepMove(lineOf(r), r, 'down')];
    return { up: up !== null, down: down !== null, go: (d: 'up' | 'down') => { const to = d === 'up' ? up : down; if (to) move.look(r.hostKey, to); } };
  }

  const canDrag = $derived(onEdit !== undefined && may.manage);
  function dropped(part: WorkPart, order: string[], key: string) {
    const r = parts[part].find((x) => x.key === key);
    const to = r && dropTarget(parts[part], r.key, order);
    if (!r || !to) return;
    // One with a place in line shows first what the move does.
    if (r.planned?.place != null) move.look(r.hostKey, { id: r.item.id, ...to });
    else void workActs.reorder(r, to);
  }

  // ---- the menu of a row on a narrow page -----------------------------------------------------------------------------
  let menu = $state<{ key: string; x: number; y: number; button: HTMLElement } | null>(null);
  const menuItems = $derived.by((): ContextMenuItem[] => {
    const r = listed.find((x) => x.key === menu?.key);
    if (!r) return [];
    const step = r.planned?.place == null ? stepOf(r) : undefined;
    return [
      ...(r.item.state === 'ready' && may.start && !r.item.planning?.startAsked ? [{ label: 'Start now', testId: 'menu-start', action: () => void workActs.start(r) }] : []),
      { label: r.item.planning ? 'See the plan' : 'See what was asked', testId: 'menu-open', action: () => open(r) },
      ...(onEdit && may.manage && isWaiting(r.item) ? [{ label: 'Edit', testId: 'menu-edit', action: () => onEdit(r.item.id) }] : []),
      ...(step?.up ? [{ label: 'Up', testId: 'menu-up', action: () => step.go('up') }] : []),
      ...(step?.down ? [{ label: 'Down', testId: 'menu-down', action: () => step.go('down') }] : []),
      ...(r.planned ? moveChoices(lineOf(r), r.planned) : []).map((c, i) => ({ label: c.label, testId: `move-${c.id}`, separatorBefore: i === 0, action: () => move.look(r.hostKey, c.move) }))
    ];
  });
  function openMenu(r: Row, button: HTMLElement) {
    const at = button.getBoundingClientRect();
    menu = { key: r.key, x: at.left, y: at.bottom + 4, button };
  }
  function closeMenu() {
    menu?.button.focus({ preventScroll: true });
    menu = null;
  }

  /** The host keeps one whose work is not on main yet (`BacklogLanding.Waiting`). */
  const clearable = $derived([...parts.finished, ...parts.failed].filter((r) => r.item.planning?.landing !== 'waiting'));
  const notOnMain = $derived(parts.finished.length + parts.failed.length - clearable.length);

  // ---- the keyboard ------------------------------------------------------------------------------------------------------
  let root = $state<HTMLDivElement>();
  let last = $state<string | null>(null);
  const buttonOf = (key: string) => [...(root?.querySelectorAll<HTMLElement>('[data-work-key]') ?? [])].find((b) => b.dataset.workKey === key);
  const focusRow = (key: string) => { last = key; buttonOf(key)?.focus(); };

  const listFocus = createListFocus({ root: () => root, keys: () => listed.map((r) => r.key), current: () => last, focus: focusRow,
    isBeside: (el) => !!el.closest('[data-testid="plan-detail"]') });

  const NOT_HERE = 'Only the window on your computer can do that';
  /** Whether there is a place to move to, or why this device may not. */
  function moveOf(r: Row, key: string): boolean | string {
    if (r.planned?.place == null) {
      // It has no time that a preview could show: its place says which is planned, or started, first.
      const to = key === 'Home' ? null : placeBeside(backlogStore.itemsOn(r.hostKey), r, key === 'ArrowUp' ? 'up' : 'down');
      if (to && may.manage) void workActs.reorder(r, to);
      else if (to) return NOT_HERE;
      return !!to;
    }
    const to = moveByKey(moveChoices(lineOf(r), r.planned), key);
    if (to) move.look(r.hostKey, to);
    return !!to;
  }

  function onKey(e: KeyboardEvent, r: Row) {
    if (e.key === 'Enter' && !e.altKey && move.isMoving(r.key)) {
      // The place was chosen with the keys: Enter takes it. A held key does not run on into this.
      e.preventDefault();
      if (!e.repeat) move.use();
      return;
    }
    if (e.ctrlKey || e.metaKey || e.shiftKey || !['ArrowUp', 'ArrowDown', 'Home', 'End'].includes(e.key)) return;
    if (e.altKey) {
      // The list a row is dragged in has these keys too, and knows no preview.
      e.stopPropagation();
      if (e.key === 'End') return;
      e.preventDefault();
      const why = moveOf(r, e.key);
      if (typeof why === 'string') workActs.refuse(r, 'move', why);
      return;
    }
    e.preventDefault();
    const at = listed.findIndex((x) => x.key === r.key);
    const to = e.key === 'Home' ? 0 : e.key === 'End' ? listed.length - 1 : Math.min(listed.length - 1, Math.max(0, at + (e.key === 'ArrowUp' ? -1 : 1)));
    focusRow(listed[to].key);
  }

  // ---- the leader's commands (leader-entry.ts), on the selected row ----------------------------------------------------------------
  const NOTHING = 'Nothing in the backlog';
  const selected = () => listed.find((r) => r.key === last) ?? null;
  /** Act on the selected row. One the user cannot see selected is selected first, never acted on. `changesIt`: the act waits for the item's last change. */
  function onSelected(ctx: NavContext, act: (r: Row) => NavAnswer, changesIt = true): NavAnswer {
    const r = selected() ?? listed[0];
    if (!r) return NOTHING;
    if (last !== r.key || !listFocus.holds(ctx.fromSearch)) {
      focusRow(r.key);
      return `Selected "${r.item.title}". Give the command again to act on it.`;
    }
    return changesIt && workActs.isBusy(r.key) ? `"${r.item.title}" is still being changed` : act(r);
  }
  function step(by: 1 | -1): NavAnswer {
    if (listed.length === 0) return NOTHING;
    const to = stepIndex(listed.findIndex((r) => r.key === last), by, listed.length);
    if (to === null) return by === 1 ? 'This is the last item' : 'This is the first item';
    focusRow(listed[to].key);
  }
  const moved = (r: Row, key: string, way: string): NavAnswer => {
    const m = moveOf(r, key);
    return typeof m === 'string' ? m : m ? undefined : `"${r.item.title}" cannot move further ${way}`;
  };
  onMount(() => registerNavView('backlog', {
    open: () => { const r = selected() ?? listed[0]; if (!r) return NOTHING; focusRow(r.key); },
    next: () => step(1),
    prev: () => step(-1),
    terminal: (ctx) => onSelected(ctx, (r) => (hasTerminal(r.item) ? void workActs.terminal(r) : `"${r.item.title}" has no terminal yet`)),
    up: (ctx) => onSelected(ctx, (r) => moved(r, 'ArrowUp', 'up')),
    down: (ctx) => onSelected(ctx, (r) => moved(r, 'ArrowDown', 'down')),
    retry: (ctx) => onSelected(ctx, (r) => (!may.manage ? NOT_HERE : canRetry(r.item) ? void workActs.retry(r) : `"${r.item.title}" has not ended: there is nothing to try again`)),
    remove: (ctx) => onSelected(ctx, (r) => (!may.manage ? NOT_HERE : r.item.state === 'starting' ? `"${r.item.title}" is starting: remove it once it runs` : void workActs.remove(r))),
    pauseProject: (ctx) => onSelected(ctx, (r) => (may.manage
      ? void workActs.pause(r.hostKey, backlogStore.host(r.hostKey)?.paused.projects.includes(r.item.project) ?? false, r.item.project, r.item.projectName) : NOT_HERE), false),
    pauseHost: () => {
      const h = backlogStore.host(selected()?.hostKey ?? backlogStore.hosts[0]?.hostKey ?? '');
      if (!h) return NOTHING;
      if (!may.manage) return NOT_HERE;
      void workActs.pause(h.hostKey, h.paused.global);
    }
  }));
</script>

{#snippet line(r: Row)}
      <WorkRow row={r} {now} {axis} {manyHosts} {showProject} {may} plans={backlogStore.host(r.hostKey)?.plans} open={picked === r.item.id} moving={move.isMoving(r.key)} busy={workActs.isBusy(r.key)}
        menuOpen={menu?.key === r.key} step={stepOf(r)}
        change={onEdit && { setPriority: (to) => workActs.setPriority(r, to), edit: () => onEdit(r.item.id) }} onOpen={() => onPick(picked === r.item.id ? null : r.item.id)} onAct={(a) => workActs.act(r, a, open)} onMenu={(b) => openMenu(r, b)} onKey={(e) => onKey(e, r)} />
{/snippet}

{#snippet rows(part: WorkPart)}
  {@const list = drawn(part)}
  {#each list.shown as r (r.key)}<li>{@render line(r)}</li>{/each}
  {@render rest(part)}
{/snippet}

{#snippet rest(part: WorkPart)}
  {@const list = drawn(part)}
  {#if list.hidden.length > 0}<li><button type="button" class="plan-link more" onclick={() => { whole = [...whole, part]; }}>Show {count(list.hidden.length)} more</button></li>{/if}
{/snippet}

<!-- svelte-ignore a11y_no_static_element_interactions (watches where the focus is; an empty one takes it, so Esc can leave it) -->
<div class="work" bind:this={root} tabindex="-1" onfocusin={(e) => { last = (e.target as Element).closest('[data-testid="work-row"]')?.querySelector<HTMLElement>('[data-work-key]')?.dataset.workKey ?? last; listFocus.onfocusin(); }} onfocusout={listFocus.onfocusout} data-testid="work-lists">
  {#if !detailOpen}<WorkRefused />{/if}
  {#each HEADS as h (h.part)}
    {#if parts[h.part].length > 0}
      <section aria-label={h.title} data-testid={`work-${h.part}`}>
        <div class="sec"><h3>{h.title}</h3><span>{h.note(parts[h.part].length)}</span></div>
        {#if canDrag && h.part !== 'running'}
          <SortableList items={drawn(h.part).shown} key={(r) => r.key} onReorder={(order, moved) => dropped(h.part, order, moved)} disabled={move.looking} gap="0" label={h.title} handleTestId="work-drag" handleTitle="Drag to another place, or to another priority">
            {#snippet item(r: Row)}{@render line(r)}{/snippet}
          </SortableList>
          {#if drawn(h.part).hidden.length > 0}<ul>{@render rest(h.part)}</ul>{/if}
        {:else}<ul>{@render rows(h.part)}</ul>{/if}
      </section>
    {/if}
  {/each}
  {#if parts.finished.length + parts.failed.length > 0}
    <div class="ended">
      {#each ['finished', 'failed'] as const as part (part)}
        {#if parts[part].length > 0}<button type="button" class="plan-link" aria-expanded={ended === part} data-testid={`work-show-${part}`} onclick={() => { ended = ended === part ? null : part; }}>{count(parts[part].length)} {part}</button>{/if}
      {/each}
      {#if may.manage && clearable.length > 0}
        <button type="button" class="plan-link" data-testid="work-clear" title="Forgets the items that have ended. Their terminals and folders stay as they are."
          onclick={() => { for (const place of new Map(clearable.map((r) => [r.hostKey, r])).values()) void workActs.clearEnded(place.hostKey, showProject ? undefined : place.item.project); }}>Clear finished</button>
      {/if}
      {#if may.manage && notOnMain > 0}<span class="kept" data-testid="work-kept">{count(notOnMain)} {notOnMain === 1 ? 'stays' : 'stay'} until the work is on main or given up</span>{/if}
    </div>
    {#if ended}<section aria-label={ended === 'finished' ? 'Finished' : 'Failed'} data-testid={`work-${ended}`}><ul>{@render rows(ended)}</ul></section>{/if}
  {/if}
</div>
{#if menu}<ContextMenu items={menuItems} x={menu.x} y={menu.y} label="More" onClose={closeMenu} />{/if}

<style>
  .work:focus { outline: none; }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  section { margin: 0 0 18px; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin: 8px 0 4px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }
  ul { margin: 0; padding: 0; list-style: none; }
  .more { margin: 6px 0; }
  .kept { color: var(--text-muted); }
  .ended { display: flex; flex-wrap: wrap; gap: 4px 18px; margin: 0 0 12px; font-size: 0.9em; }
</style>

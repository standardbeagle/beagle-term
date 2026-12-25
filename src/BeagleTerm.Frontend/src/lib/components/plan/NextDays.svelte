<script lang="ts">
  /**
   * "Next days": BeagleTerm's own backlog in the order it starts, across projects, with what runs and is reserved on the
   * machines and what the AI accounts have left. An item is moved in two steps: the daemon says what the move does, on screen
   * and with nothing changed, and then the user uses that order. The undo stays until it is used or put away.
   */
  import { hostInText } from '$lib/utils/host-name';
  import { onMount, untrack } from 'svelte';
  import { count } from '$lib/utils/formats.svelte';
  import {
    accountNote, accountWhen, assumptions, lineParts, machineWords, madeWords, moveByKey, moveChoices, moveEffect, pausedWords, SPANS, type MoveEffect as Effect, type SpanHours
  } from '$lib/utils/plan-days';
  import { severalHosts, shownOf } from '$lib/utils/plan-overview';
  import { ageText, OLD_AFTER_MS, type PlanLine } from '$lib/utils/project-plan';
  import { joined, plural } from '$lib/utils/plan-words';
  import { accountLane, type BarKind, type PlanAxis } from '$lib/utils/plan-time';
  import { MAY_NOT_MOVE, planAccess } from '$lib/stores/plan-access.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { projectPlanStore } from '$lib/stores/project-plan.svelte';
  import { unplacedStore } from '$lib/stores/unplaced.svelte';
  import type { BacklogMove, PlannedItem } from '$lib/types/project-plan';
  import ContextMenu from '../ContextMenu.svelte';
  import AttentionList from './AttentionList.svelte';
  import LineRow from './LineRow.svelte';
  import MachineDays from './MachineDays.svelte';
  import MoveEffect from './MoveEffect.svelte';
  import PlanFrame from './PlanFrame.svelte';
  import PlanSwitch from './PlanSwitch.svelte';
  import TimeAxis from './TimeAxis.svelte';
  import TimeLane from './TimeLane.svelte';
  import TimeLegend from './TimeLegend.svelte';
  import WhenDone from './WhenDone.svelte';
  import type { PlanPageProps } from './pages';

  let { now }: PlanPageProps = $props();

  const LINE_SHOWN = 15;
  let hours = $state<SpanHours>(24);
  const axis = $derived<PlanAxis>({ now, spanMs: hours * 3_600_000 });

  $effect(() => projectPlanStore.start('overview', 'machines', 'accounts', 'backlog'));
  onMount(() => unplacedStore.start());

  const move = $derived(projectPlanStore.move);
  const lines = $derived(projectPlanStore.lines);
  const silent = $derived(projectPlanStore.silent('backlog'));
  const manyLines = $derived(projectPlanStore.hosts.backlog.length > 1);
  const filled = $derived(lines.filter((l) => l.plan.items.length > 0));
  const realOf = (hostKey: string | null) => projectPlanStore.hosts.backlog.find((h) => h.hostKey === hostKey)?.result ?? null;
  const overview = $derived(projectPlanStore.overview);
  const waits = $derived(overview?.needsYou ?? []);
  const manyHosts = $derived(projectPlanStore.hosts.overview.length > 1);

  const machines = $derived(projectPlanStore.machines);
  const idle = $derived(machines.filter((m) => machineWords(m, now).idle));
  let showIdle = $state(false);
  const listed = $derived(showIdle ? machines : machines.filter((m) => !idle.includes(m)));
  const accounts = $derived(projectPlanStore.accounts);

  // ---- the move -------------------------------------------------------------------------------------------------------------
  const looking = $derived(move.phase === 'asking' || move.phase === 'previewed' || move.phase === 'applying');
  const does = $derived(looking && move.move && move.preview ? moveEffect(move.preview, realOf(move.hostKey), move.move.id, now) : null);
  const movingTitle = $derived(does?.title ?? realOf(move.hostKey)?.items.find((i) => i.id === move.move?.id)?.title ?? '');
  const kinds = $derived<BarKind[]>(['running', 'planned', 'could', 'reserved', 'away', ...(looking ? ['before' as const] : [])]);

  /** What the move that can be undone did, as it was shown; the store keeps only how to undo it. */
  let made = $state.raw<{ undo: unknown; effect: Effect } | null>(null);
  let used: Effect | null = null;
  $effect(() => {
    const { undo } = move;
    untrack(() => { if (undo && used && made?.undo !== undo) { made = { undo, effect: used }; used = null; } });
  });

  let said = $state('');
  let last = 'idle';
  $effect(() => {
    if (last === 'undoing' && move.phase === 'idle') said = move.told ? '' : 'The move was undone.';
    else if (move.phase !== 'idle') said = '';
    last = move.phase;
  });

  const keyOf = (hostKey: string, id: string) => `${hostKey} ${id}`;
  /** The item whose button gets the keyboard back when what had it is gone: its row went elsewhere, or a button did. */
  let keep: string | null = null;
  $effect(() => {
    void [move, lines];
    const at = document.activeElement;
    if (!keep || (at && at !== document.body)) return;
    const button = [...document.querySelectorAll<HTMLElement>('[data-move]')].find((b) => b.dataset.move === keep);
    if (!button) return;
    keep = null;
    button.focus({ preventScroll: true });
  });

  function look(hostKey: string, to: BacklogMove) {
    keep = keyOf(hostKey, to.id);
    projectPlanStore.previewMove(hostKey, to);
  }
  function use() {
    if (move.phase !== 'previewed' || !planAccess.mayMove) return;
    if (move.hostKey && move.move) keep = keyOf(move.hostKey, move.move.id);
    used = does;
    projectPlanStore.applyMove();
  }
  function letGo() {
    if (move.hostKey && move.move) keep = keyOf(move.hostKey, move.move.id);
    projectPlanStore.cancelMove();
  }
  function undo() {
    if (!planAccess.mayMove) return;
    if (move.undo) keep = keyOf(move.undo.hostKey, move.undo.undo.id);
    projectPlanStore.undoMove();
  }

  let menu = $state<{ hostKey: string; id: string; x: number; y: number; button: HTMLElement } | null>(null);
  const menuItems = $derived.by(() => {
    const at = menu;
    const line = at && lines.find((l) => l.hostKey === at.hostKey)?.plan.items;
    const item = line?.find((i) => i.id === at?.id);
    return at && line && item ? moveChoices(line, item).map((c) => ({ label: c.label, testId: `move-${c.id}`, action: () => look(at.hostKey, c.move) })) : [];
  });
  function openMenu(hostKey: string, item: PlannedItem, button: HTMLElement) {
    if (projectPlanStore.moveBusy) return;
    const r = button.getBoundingClientRect();
    menu = { hostKey, id: item.id, x: r.left, y: r.bottom + 4, button };
  }
  function closeMenu() {
    menu?.button.focus({ preventScroll: true });
    menu = null;
  }

  function onRowKey(e: KeyboardEvent, line: PlanLine, item: PlannedItem) {
    if (e.key === 'Enter' && !e.altKey && looking && move.move?.id === item.id && move.hostKey === line.hostKey) {
      // The place was chosen with the keys: Enter takes it. A held key does not run on into this.
      e.preventDefault();
      if (!e.repeat) use();
      return;
    }
    if (!e.altKey || !['ArrowUp', 'ArrowDown', 'Home'].includes(e.key)) return;
    e.preventDefault();
    const to = moveByKey(moveChoices(line.plan.items, item), e.key);
    if (to) look(line.hostKey, to);
  }

  /** Escape lets a move go before it closes the page (PlanFrame's own comes after this one). */
  function onEscape(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.defaultPrevented || menu || (move.phase !== 'asking' && move.phase !== 'previewed')) return;
    const t = e.target as Element;
    if (t !== document.body && !t.closest?.('[data-testid="plan-frame"]')) return;
    e.preventDefault();
    letGo();
  }

  let whole = $state<string[]>([]);
</script>

<svelte:window onkeydowncapture={onEscape} />

{#snippet spans()}<PlanSwitch label="How far ahead" options={SPANS} value={hours} onPick={(h) => { hours = h; }} />{/snippet}

{#snippet line(l: PlanLine)}
  {@const parts = lineParts(l.plan.items)}
  {@const here = looking && move.hostKey === l.hostKey}
  {@const queued = shownOf(parts.queued, here || whole.includes(l.hostKey), LINE_SHOWN)}
  {@const paused = pausedWords(l.plan)}
  {@const on = manyLines ? ` on ${hostInText(l.hostLabel)}` : ''}
  {@const quiet = silent.find((h) => h.hostKey === l.hostKey)}
  <div data-testid="plan-line" data-host={l.hostKey}>
    {#if quiet || now - l.plan.at > OLD_AFTER_MS}
      <p class="caution" data-testid="line-old">This line{on} is as read {ageText(l.plan.at, now)}{quiet ? `. ${l.hostLabel} ${quiet.text}` : ''}.</p>
    {/if}
    {#if parts.running.length > 0}
      <section aria-label={`Running now${on}`}>
        <div class="sec"><h3>Running now{on}</h3><span>At most {plural(l.plan.maxRunning, 'agent', 'agents')} of the backlog at once</span></div>
        {#each parts.running as i (i.id)}<LineRow item={i} {now} {axis} key={keyOf(l.hostKey, i.id)} />{/each}
      </section>
    {/if}
    <section aria-label={`In line, across all projects${on}`}>
      <div class="sec">
        <h3>In line, across all projects{on}</h3>
        <span>{count(parts.queued.length)}. BeagleTerm's own backlog, not your task tracker</span>
      </div>
      {#if paused}<p class="caution">{paused}</p>{/if}
      {#if parts.queued.length > 0}
        <p class="hint">{planAccess.mayMove ? 'Move a piece to see what gets later before you decide.' : `Move a piece to see what would get later. ${MAY_NOT_MOVE}`}<span class="keys">{' '}Keys on Move: Alt with Up, Down or Home moves it, {planAccess.mayMove ? 'Enter uses the order, ' : ''}Escape cancels.</span></p>
        <ol data-testid="line-queue">
          {#each queued.shown as i (i.id)}
            <li>
              <LineRow item={i} {now} {axis} key={keyOf(l.hostKey, i.id)} moving={here && move.move?.id === i.id} menuOpen={menu?.hostKey === l.hostKey && menu.id === i.id}
                onMenu={(b) => openMenu(l.hostKey, i, b)} onKey={(e) => onRowKey(e, l, i)} />
            </li>
          {/each}
        </ol>
        {#if queued.hidden.length > 0}<button type="button" class="plan-link" onclick={() => { whole = [...whole, l.hostKey]; }}>Show {count(queued.hidden.length)} more in line</button>{/if}
      {:else if parts.paused.length === 0}<p class="hint">Nothing waits in line.</p>{/if}
      {#each parts.paused as i (i.id)}<LineRow item={i} {now} {axis} key={keyOf(l.hostKey, i.id)} />{/each}
    </section>
  </div>
{/snippet}

<PlanFrame title="Next days" sources={projectPlanStore.sources(now)} actions={spans} back={planView.canGoBack ? { label: 'Back', go: () => planView.back() } : undefined}
  onRefresh={() => projectPlanStore.refresh()}>
  <div class="days">
    {#if looking}
      <MoveEffect title={movingTitle} effect={does} ready={move.phase === 'previewed'} applying={move.phase === 'applying'} mayMove={planAccess.mayMove} onApply={use} onCancel={letGo} />
    {/if}
    {#if move.told}
      <p class="told" role="alert" data-testid="move-told"><span>{move.told}</span>
        {#if !move.undo}<button type="button" class="plan-x" aria-label="Put this message away" onclick={() => projectPlanStore.forgetMove()}>×</button>{/if}
      </p>
    {/if}
    <p class="plan-sr" role="status">{said}</p>

    <div class="legend"><TimeLegend {kinds} /></div>
    <div class="heads" class:loose={looking} aria-hidden="true"><span class="first">Work, first to last</span><TimeAxis {axis} /><span>Done, and what that is based on</span></div>

    {#if lines.length === 0}
      <section aria-label="In line" data-testid="plan-no-line">
        <div class="sec"><h3>In line, across all projects</h3></div>
        {#if projectPlanStore.error('backlog')}
          <p class="caution">The line could not be read: {projectPlanStore.error('backlog')}</p>
        {:else if !projectPlanStore.loaded('backlog')}<p class="hint" role="status">Reading the line</p>
        {:else if silent.length === 0}<p class="hint">Nothing waits in line.</p>{/if}
      </section>
    {:else if filled.length === 0}
      <section aria-label="In line" data-testid="plan-line-empty">
        <div class="sec"><h3>In line, across all projects</h3></div>
        <p class="hint">Nothing waits in line. Work that you or an agent adds to BeagleTerm's own backlog is listed here, with when it is likely to start and be done.</p>
      </section>
    {:else}
      {#if projectPlanStore.error('backlog')}<p class="caution">The line could not be read again: {projectPlanStore.error('backlog')}</p>{/if}
      {#each filled as l (l.hostKey)}{@render line(l)}{/each}
    {/if}
    {#each silent.filter((h) => !filled.some((l) => l.hostKey === h.hostKey)) as h (h.hostKey)}
      <p class="caution" data-testid="line-silent">The line on {hostInText(h.hostLabel)} is not known: it {h.text}.</p>
    {/each}

    {#if waits.length > 0}
      <section aria-label="Waiting for your answer" data-testid="days-waits">
        <div class="sec"><h3>Waiting for your answer</h3><span>{count(overview!.needsYouTotal)}. Each goes on only after you answer</span></div>
        <AttentionList items={waits} total={overview!.needsYouTotal} {now} {manyHosts} projects={overview!.projects} forUser />
      </section>
    {/if}

    {#if machines.length > 0}
      <section aria-label="Machines" data-testid="days-machines">
        <div class="sec"><h3>Machines</h3><span>Only a reserved start is kept. The others are expected, not promised</span></div>
        {#each listed as m (m.name)}<MachineDays machine={m} {now} {axis} />{/each}
        {#if idle.length > 0 && !showIdle}
          <p class="hint">Nothing planned on {joined(idle.map((m) => m.name))}. <button type="button" class="plan-link" onclick={() => { showIdle = true; }}>Show {idle.length === 1 ? 'it' : 'them'}</button></p>
        {/if}
      </section>
    {/if}

    {#if accounts.length > 0}
      <section aria-label="AI accounts" data-testid="days-accounts">
        <div class="sec"><h3>AI accounts</h3><span>What is left, and when it ends at today's pace</span></div>
        <ul>
          {#each accounts as a (`${a.hostKey} ${a.id}`)}
            <li class="account" data-testid="plan-account">
              <span class="what">{a.name}<small>{accountNote(a, now, severalHosts(accounts))}</small></span>
              <span class="lane"><TimeLane lane={accountLane(a, axis)} {axis} /></span>
              <span><WhenDone words={accountWhen(a, now)} keepBasis /></span>
            </li>
          {/each}
        </ul>
      </section>
    {/if}

    <details data-testid="days-assumes">
      <summary>What this plan assumes</summary>
      <ul>{#each assumptions(lines, manyLines) as a, i (i)}<li>{a}</li>{/each}</ul>
    </details>

    {#if move.undo}
      <div class="undo" data-testid="move-undo-bar">
        <p role="status">{madeWords(move.undo.title, made?.undo === move.undo ? made.effect : null)}</p>
        {#if planAccess.mayMove}<button type="button" class="plan-btn" data-testid="move-undo" aria-disabled={projectPlanStore.moveBusy} onclick={undo}>{move.phase === 'undoing' ? 'Undoing' : 'Undo'}</button>{/if}
        <button type="button" class="plan-x" aria-label="Keep the move and put this away" onclick={() => projectPlanStore.forgetMove()}>×</button>
      </div>
    {/if}
  </div>
</PlanFrame>
{#if menu}<ContextMenu items={menuItems} x={menu.x} y={menu.y} label="Move" onClose={closeMenu} />{/if}

<style>
  /* The page's columns: place, work, Move, time, when. */
  .days { --col-gap: 12px; --day-cols: 1.7em minmax(12em, 1.1fr) 5em minmax(12em, 1.5fr) 14em; }
  h3 { margin: 0; font-size: 1em; font-weight: 650; }
  section { margin: 0 0 18px; }
  .sec { display: flex; flex-wrap: wrap; align-items: baseline; gap: 0 10px; margin: 8px 0 4px; }
  .sec span { font-size: 0.86em; color: var(--text-muted); }
  .hint { margin: 0 0 5px; font-size: 0.86em; color: var(--text-muted); }
  .caution { margin: 0 0 6px; max-width: 78ch; font-size: 0.9em; color: var(--text-muted); overflow-wrap: anywhere; }
  .told { display: flex; align-items: center; gap: 10px; margin: 0 0 12px; padding: 8px 12px; border: 1px solid var(--plan-trouble); border-radius: 8px; }
  .told span { flex: 1; min-width: 0; overflow-wrap: anywhere; }
  ol, ul { margin: 0; padding: 0; list-style: none; }

  .heads {
    display: grid; grid-template-columns: var(--day-cols); gap: 0 var(--col-gap); align-items: end; position: sticky; top: -14px; z-index: 3;
    padding: 6px 0 4px; border-bottom: 1px solid var(--border-strong); background: var(--surface-base); color: var(--text-muted);
  }
  /* What a move changes has the place at the top. */
  .heads.loose { position: static; }
  .heads span { font-size: 0.82em; line-height: 1.25; }
  .first { grid-column: 1 / 4; }

  .account { display: grid; grid-template-columns: var(--day-cols); gap: 0 var(--col-gap); align-items: center; padding: 4px 0; border-top: 1px solid var(--border); }
  .account > * { min-width: 0; }
  .account .what { grid-column: 1 / 4; overflow-wrap: anywhere; }
  .account small { display: block; font-size: 0.82em; color: var(--text-muted); }

  details { max-width: 78ch; font-size: 0.9em; }
  summary { min-height: 28px; padding: 4px 0; font-weight: 650; cursor: pointer; }
  :global([data-input-mode='touch']) summary { min-height: 44px; padding: 12px 0; }
  details ul { padding-left: 1.2em; list-style: disc; color: var(--text-muted); line-height: 1.5; }

  .undo {
    position: sticky; bottom: -28px; z-index: 4; display: flex; align-items: center; gap: 10px; margin: 14px 0 0; padding: 8px 12px;
    border: 1px solid var(--border-strong); border-radius: 8px; background: var(--surface-overlay);
  }
  .undo p { flex: 1; min-width: 0; margin: 0; overflow-wrap: anywhere; line-height: 1.35; }
  .undo .plan-btn { flex: none; }

  @container plan-page (max-width: 88em) { .days { --col-gap: 9px; --day-cols: 1.7em minmax(11em, 1.2fr) 5em minmax(7em, 1fr) 12em; } }
  @container plan-page (max-width: 53em) {
    .heads, .legend, .keys { display: none; }
    .account { grid-template-columns: minmax(0, 1fr); gap: 3px; padding: 8px 0; }
    .account .what { grid-column: auto; }
    .undo { bottom: -24px; }
  }
</style>

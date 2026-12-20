<script lang="ts">
  /**
   * The queued work, by project: every waiting tman run with how long it has waited, the daemon's badge for a false
   * bottleneck (it fits the room the machine really has, only bookings hold it) or a real shortage, tman's predicted
   * start and length, and its priority. The user's acts: move a run up or down, move a whole project (its waiters
   * everywhere, and its future runs where the hub keeps them), and start a waiter now — explained first, because tman
   * still checks the real room and its pressure guard, and the row then says what it waits on.
   *
   * Each act goes to the daemon (fleet:startNow / fleet:prio, as the user); what is offered is the daemon's
   * (`actions`), a refusal is shown in the daemon's words. Each machine's "trust real use" switch is shown, read-only.
   */
  import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
  import type { FleetAllocation, FleetSnapshot } from '$lib/types/fleet';
  import { allocationTitle } from '$lib/utils/fleet-view';
  import {
    bottleneckBadge, canReprioritize, canStartNow, predictedText, priorityText, projectQueues, quietMachines, RUNS_SHOWN, shownRuns, startNowQuestion, startNowStatus,
    stepPriority, trustModes, trustModeTitle, waitedText, NO_PROJECT
  } from './fleet-queue-view';

  interface Props {
    snapshot: FleetSnapshot | null;
    now: number;
    /** Asks the user; the panel's confirm. */
    confirmAction: (question: string) => boolean;
    /** Reports the daemon's refusal (or an outcome worth saying) to the panel's notice line; null clears it. */
    onNotice: (text: string | null) => void;
    /** A project to bring into view (a shortage notice's "open the queue"). */
    focusProject?: string | null;
  }

  let { snapshot, now, confirmAction, onNotice, focusProject = null }: Props = $props();

  const groups = $derived(projectQueues(snapshot));
  const trust = $derived(trustModes(snapshot?.machines ?? []));
  const quiet = $derived(quietMachines(snapshot?.machines ?? [], now));
  const quietNames = $derived(new Set(quiet.stale.map((m) => m.name)));
  /** The projects whose whole queue is drawn. */
  let expanded = $state<Set<string>>(new Set());
  let busy = $state<Set<string>>(new Set());
  let destroyed = false;
  $effect(() => () => { destroyed = true; });

  async function withBusy(key: string, act: () => Promise<string | null>) {
    busy = new Set([...busy, key]);
    onNotice(null);
    const said = await act();
    if (destroyed) return;
    const next = new Set(busy);
    next.delete(key);
    busy = next;
    onNotice(said);
  }

  function startNow(a: FleetAllocation) {
    if (!confirmAction(startNowQuestion([a]))) return;
    void withBusy(a.id, async () => {
      const outcome = await fleetAllocationStore.startNow(a);
      if (outcome.error) return outcome.error;
      return outcome.waitingOn ? `Start-now asked for "${allocationTitle(a)}": it still waits on ${outcome.waitingOn}.` : null;
    });
  }

  function move(a: FleetAllocation, step: 1 | -1) {
    const next = stepPriority(a.priority, step);
    if (next === null) return;
    void withBusy(a.id, () => fleetAllocationStore.setPriority(a, next));
  }

  function moveProject(repo: string, from: number | null, step: 1 | -1) {
    const next = stepPriority(from, step);
    if (next === null) return;
    const q = `Set project ${repo} to priority ${priorityText(next)}? Every waiting run of it moves, on every machine, and its runs from now on where the hub keeps project priorities.`;
    if (!confirmAction(q)) return;
    void withBusy(`project:${repo}`, async () => {
      const outcome = await fleetAllocationStore.setProjectPriority(repo, next);
      if (outcome.error) return outcome.error;
      return outcome.future ? null : `Project ${repo}: its waiting runs moved; the hub could not be reached, so its future runs keep their own priority.`;
    });
  }

  function toggleAll(repo: string) {
    const next = new Set(expanded);
    if (!next.delete(repo)) next.add(repo);
    expanded = next;
  }

  let sectionEl: HTMLElement | undefined = $state();
  // Whether the project asked for is drawn yet: the first snapshot may land after the panel opened. A later snapshot
  // does not change it, so the view is not scrolled back under the user.
  const focusDrawn = $derived(!!focusProject && groups.some((g) => g.repo === focusProject));
  $effect(() => {
    if (!focusDrawn || !sectionEl) return;
    const el = [...sectionEl.querySelectorAll<HTMLElement>('[data-testid="fleet-queue-project"]')].find((x) => x.dataset.repo === focusProject);
    el?.scrollIntoView?.({ block: 'nearest' });
  });
</script>

<div class="queue" data-testid="fleet-queue-view" bind:this={sectionEl}>
  {#if trust.length > 0}
    <p class="trust" data-testid="fleet-trust-modes">
      Trust real use:
      {#each trust as [machine, mode], i (machine)}{#if i > 0}<span class="sep"> · </span>{/if}<span
          class="trust-mode" data-testid="fleet-trust-mode" data-machine={machine} data-mode={mode} title={trustModeTitle(mode)}>{machine}: {mode}</span>{/each}
    </p>
  {/if}
  {#each quiet.stale as m (m.name)}
    <p class="quiet" data-testid="fleet-queue-stale" data-machine={m.name} title={m.error ?? undefined}>{m.text}</p>
  {/each}
  {#if quiet.unknown.length > 0}
    <p class="trust" data-testid="fleet-queue-unknown">Cannot be reached, queue unknown: {quiet.unknown.join(', ')}</p>
  {/if}
  {#if !snapshot}
    <!-- No snapshot yet: the panel says so once; nothing here to claim about the queue. -->
  {:else if groups.length === 0}
    <p class="empty" data-testid="fleet-queue-empty">{quiet.stale.length + quiet.unknown.length > 0 ? 'Nothing is waiting on the machines that answer.' : 'Nothing is waiting.'}</p>
  {:else}
    {#each groups as g (g.repo)}
      {@const shown = expanded.has(g.repo) ? g.runs : shownRuns(g.runs)}
      <section class="project" class:focused={g.repo === focusProject} data-testid="fleet-queue-project" data-repo={g.repo}
        aria-label="Queue of {g.label}">
        <header class="project-head">
          <span class="project-name">{g.label}</span>
          <span class="muted">{g.runs.length} waiting{#if g.falseBottlenecks} · {g.falseBottlenecks} could start now{/if}{#if g.shortages} · {g.shortages} short of room{/if}</span>
          {#if g.repo !== NO_PROJECT}
            <span class="prio-ctl" title="The project's priority: its waiting runs everywhere, and its future runs">
              <button type="button" class="fleet-btn small" data-testid="fleet-project-prio-down" disabled={busy.has(`project:${g.repo}`) || stepPriority(g.priority, -1) === null}
                onclick={() => moveProject(g.repo, g.priority, -1)} aria-label="Lower the priority of project {g.label}">▼</button>
              <span class="prio" data-testid="fleet-project-prio">{priorityText(g.priority)}</span>
              <button type="button" class="fleet-btn small" data-testid="fleet-project-prio-up" disabled={busy.has(`project:${g.repo}`) || stepPriority(g.priority, 1) === null}
                onclick={() => moveProject(g.repo, g.priority, 1)} aria-label="Raise the priority of project {g.label}">▲</button>
            </span>
          {/if}
        </header>
        <ul class="plain">
          {#each shown as a (a.machine + '/' + a.id)}
            {@const badge = bottleneckBadge(a, now)}
            {@const predicted = predictedText(a, now)}
            {@const status = startNowStatus(a)}
            <li class="run" class:quiet-run={quietNames.has(a.machine)} data-testid="fleet-queue-run" data-allocation-id={a.id} data-bottleneck={a.bottleneck ?? ''}>
              <span class="run-title" title={a.waitReason ?? ''}>{allocationTitle(a)}</span>
              <span class="muted">{a.machine}{#if a.position} · #{a.position}{/if}</span>
              <span class="muted" data-testid="fleet-queue-waited" title="Waiting so far">waited {waitedText(a, now)}</span>
              {#if badge}
                <span class="badge {badge.kind}" data-testid="fleet-queue-badge" data-kind={badge.kind} title={badge.title}>{badge.label}</span>
              {:else if a.waitReason}
                <span class="muted" data-testid="fleet-queue-wait-reason">{a.waitReason}</span>
              {/if}
              {#if predicted}<span class="muted" data-testid="fleet-queue-predicted">{predicted}</span>{/if}
              {#if status}<span class="status" data-testid="fleet-queue-start-status">{status}</span>{/if}
              <span class="run-acts">
                {#if canReprioritize(a)}
                  <button type="button" class="fleet-btn small" data-testid="fleet-prio-down" disabled={busy.has(a.id) || stepPriority(a.priority, -1) === null}
                    onclick={() => move(a, -1)} aria-label="Move {allocationTitle(a)} down the line">▼</button>
                  <span class="prio" data-testid="fleet-run-prio" title="Priority, -9 to 9: each step is 5 minutes in line">{priorityText(a.priority)}</span>
                  <button type="button" class="fleet-btn small" data-testid="fleet-prio-up" disabled={busy.has(a.id) || stepPriority(a.priority, 1) === null}
                    onclick={() => move(a, 1)} aria-label="Move {allocationTitle(a)} up the line">▲</button>
                {/if}
                {#if canStartNow(a)}
                  <button type="button" class="fleet-btn" data-testid="fleet-start-now" disabled={busy.has(a.id)}
                    onclick={() => startNow(a)} aria-label="Start {allocationTitle(a)} now">Start now</button>
                {/if}
              </span>
            </li>
          {/each}
        </ul>
        {#if g.runs.length > RUNS_SHOWN}
          <button type="button" class="fleet-btn show-all" data-testid="fleet-queue-show-all" aria-expanded={expanded.has(g.repo)}
            onclick={() => toggleAll(g.repo)}>{expanded.has(g.repo) ? 'Show fewer' : `Show all ${g.runs.length}`}</button>
        {/if}
      </section>
    {/each}
  {/if}
</div>

<style>
  .queue { display: flex; flex-direction: column; gap: 8px; }
  .trust { margin: 0; font-size: 12px; color: var(--text-secondary, #9aa); }
  .trust-mode { color: var(--text-primary, #dde); }
  .quiet { margin: 0; font-size: 12px; color: var(--warning-color, #e9a23b); }
  .quiet-run { opacity: 0.6; }
  .show-all { margin-top: 4px; }
  .empty { margin: 0; color: var(--text-secondary, #9aa); font-size: 12px; }
  .project { border: 1px solid var(--border-color, #333); border-radius: 6px; padding: 6px 8px; }
  .project.focused { border-color: var(--accent-color, #6af); }
  .project-head { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; font-size: 13px; }
  .project-name { font-weight: 600; }
  .prio-ctl, .run-acts { display: inline-flex; gap: 4px; align-items: center; margin-left: auto; }
  .prio { min-width: 2ch; text-align: center; font-variant-numeric: tabular-nums; font-size: 12px; }
  .plain { list-style: none; margin: 4px 0 0; padding: 0; display: flex; flex-direction: column; gap: 3px; }
  .run { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; font-size: 12px; }
  .run-title { font-family: var(--font-mono, monospace); }
  .muted { color: var(--text-secondary, #9aa); }
  .badge { border-radius: 8px; padding: 0 6px; font-size: 11px; }
  .badge.false { background: color-mix(in srgb, var(--accent-color, #6af) 25%, transparent); }
  .badge.shortage { background: color-mix(in srgb, var(--warning-color, #e9a23b) 25%, transparent); }
  .status { color: var(--warning-color, #e9a23b); }
  .fleet-btn {
    background: none;
    border: 1px solid var(--border-strong);
    border-radius: 4px;
    color: var(--text-primary);
    cursor: pointer;
    font: inherit;
    font-size: var(--fs-meta);
    padding: 1px 8px;
  }
  .fleet-btn:hover:not(:disabled) { background: var(--surface-hover); }
  .fleet-btn:disabled { opacity: 0.5; cursor: default; }
  .fleet-btn:focus-visible { outline: 2px solid var(--focus-ring, var(--accent-color, #6af)); outline-offset: 1px; }
  .fleet-btn.small { padding: 0 5px; line-height: 1.4; }
</style>

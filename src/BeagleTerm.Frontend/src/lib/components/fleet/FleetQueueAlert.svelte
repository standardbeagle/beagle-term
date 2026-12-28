<script lang="ts">
  /**
   * One state-review queue notice as a banner with its one-click acts: a false bottleneck offers "Start now" for the
   * runs on that host the daemon marks as such (explained first: tman still checks the real room and its pressure
   * guard); a shortage offers to open that host's queue at the project with the most waiting, to lower its priority.
   * Shown at the top of the Fleet panel and under the notice itself in the Inbox (post-extras). The notice says what
   * the state review found; which runs it means is read from the allocation snapshot, never guessed.
   */
  import { fleetAllocationStore } from '$lib/stores/fleet-allocation.svelte';
  import type { FleetSnapshot } from '$lib/types/fleet';
  import { noticeProjects, noticeRuns, startNowOutcome, startNowQuestion, type QueueNotice } from './fleet-queue-view';

  interface Props {
    notice: QueueNotice;
    /** The notice's own words (its title, else summary). */
    text: string;
    snapshot: FleetSnapshot | null;
    confirmAction: (question: string) => boolean;
    /** Opens the host's queue, at a project when one is named. */
    onOpenQueue: (host: string, project: string | null) => void;
    /** Reports the outcome (a refusal, what still waits); null clears it. */
    onNotice?: (text: string | null) => void;
  }

  let { notice, text, snapshot, confirmAction, onOpenQueue, onNotice = () => {} }: Props = $props();

  const runs = $derived(noticeRuns(snapshot, notice));
  const projects = $derived(notice.kind === 'shortage' ? noticeProjects(snapshot, notice.host) : []);
  let busy = $state(false);
  let said = $state<string | null>(null);

  function report(t: string | null) {
    said = t;
    onNotice(t);
  }

  async function startAll() {
    const list = runs;
    if (list.length === 0 || !confirmAction(startNowQuestion(list))) return;
    busy = true;
    report(null);
    const out: string[] = [];
    for (const a of list) {
      const r = await fleetAllocationStore.startNow(a, 'false bottleneck: started from the state review notice');
      if (r.error) out.push(`${a.id}: ${r.error}`);
      else {
        const said = startNowOutcome(a.id, r.waitingOn, r.unproven);
        if (said) out.push(said.replace(/\.$/, ''));
      }
    }
    busy = false;
    report(out.length ? out.join('; ') : null);
  }
</script>

<div class="queue-alert {notice.kind}" role="status" data-testid="fleet-queue-alert" data-kind={notice.kind} data-host={notice.host}>
  <span class="alert-text">{text}</span>
  {#if notice.kind === 'false-bottleneck'}
    {#if runs.length > 0}
      <button type="button" class="alert-btn" data-testid="fleet-queue-alert-start" disabled={busy} onclick={startAll}>
        Start now ({runs.length})
      </button>
    {:else}
      <span class="muted">no run there is a false bottleneck now</span>
    {/if}
  {/if}
  <button type="button" class="alert-btn" data-testid="fleet-queue-alert-open"
    onclick={() => onOpenQueue(notice.host, projects[0] ?? null)}>
    {notice.kind === 'shortage' && projects[0] ? `Open ${projects[0]}'s queue` : 'Open the queue'}
  </button>
  {#if said}<span class="said" data-testid="fleet-queue-alert-said">{said}</span>{/if}
</div>

<style>
  .queue-alert {
    display: flex; flex-wrap: wrap; gap: 6px 10px; align-items: center;
    border-radius: 6px; padding: 6px 10px; font-size: var(--fs-meta);
    border: 1px solid var(--border-strong);
  }
  .queue-alert.false-bottleneck { background: color-mix(in srgb, var(--accent) 14%, transparent); }
  .queue-alert.shortage { background: color-mix(in srgb, var(--tx-warn) 14%, transparent); }
  .alert-text { font-weight: 600; }
  .muted, .said { color: var(--text-muted); }
  .alert-btn {
    background: none; border: 1px solid var(--border-strong); border-radius: 4px; color: var(--text-primary);
    cursor: pointer; font: inherit; padding: 1px 8px;
  }
  .alert-btn:hover:not(:disabled) { background: var(--surface-hover); }
  .alert-btn:disabled { opacity: 0.5; cursor: default; }
</style>

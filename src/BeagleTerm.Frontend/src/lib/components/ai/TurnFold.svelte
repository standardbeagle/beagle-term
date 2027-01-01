<script lang="ts">
  import { showControls } from '$lib/utils/control-marks';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  /**
   * One turn's work, folded into one line (design §4.6, D16): "Edited 4 files · ran 3 commands
   * (1 failed) · read 12 files · 41s". While the turn runs it counts up and names the latest call;
   * settled, it shows the counts, and a click opens the rows in the order they happened.
   *
   * A renderer only. The session daemon reduced the turn and says what is folded; this draws it.
   * What it never folds — a failed call, a call waiting on a permission prompt, an agent's
   * question, the running call — stays under the line.
   */
  import {
    KIND_ICON, editShare, foldCountsText, foldElapsedMs, foldEntries, formatTurnDuration, keepLiveRowsStanding,
    standingRows, subagentName, subagentState, type ChatTurnFold, type ChatTurnFoldRow, type FoldRowDetail
  } from '$lib/stores/chat-turn-fold';
  import { linkedText } from '$lib/utils/agent-path-links';
  import type { ProseMessage } from '$lib/stores/ai-chat.svelte';

  interface Props {
    fold: ChatTurnFold;
    /** The turn's folded prose (short narration), in transcript order. */
    folded: ProseMessage[];
    open: boolean;
    onToggle: () => void;
    /**
     * Whether the chat still has a turn running. A fold the daemon last sent as running, in a chat
     * that is no longer working (a Stop settled here without the agent), stops its clock.
     */
    live: boolean;
    /** What the provider shows under a row (an ACP agent's terminals). */
    rowDetail?: FoldRowDetail;
  }
  let { fold, folded, open, onToggle, live, rowDetail }: Props = $props();

  const running = $derived(fold.state === 'running' && live);

  let now = $state(Date.now());
  // Not while nobody can see the page (minimized included): whileVisible.
  $effect(() => {
    if (!running) return;
    return whileVisible(() => (now = Date.now()), 1000);
  });

  const elapsed = $derived(formatTurnDuration(foldElapsedMs(fold, now, live)));
  const counts = $derived(foldCountsText(fold.counts));
  const failed = $derived(fold.counts.failed > 0 || fold.state === 'failed');
  const share = $derived(editShare(fold.counts));

  /** The line's words, by how the turn ended. */
  const lead = $derived.by(() => {
    if (fold.state === 'stopped') return `You stopped after ${elapsed}`;
    if (fold.state === 'failed') return `Failed after ${elapsed}`;
    return '';
  });

  const shown = $derived(keepLiveRowsStanding(fold, rowDetail?.live));
  const standing = $derived(standingRows(shown));
  const entries = $derived(open ? foldEntries(shown, folded) : []);

  /** A row's detail is open while its outcome is uncertain, and closed after, until the user says otherwise. */
  let detailOpen = $state<Record<string, boolean>>({});
  function isDetailOpen(row: ChatTurnFoldRow): boolean {
    return detailOpen[row.id] ?? ((running && row.status === 'in_progress') || !!rowDetail?.live(row) || !!rowDetail?.stands?.(row));
  }

  function rowTime(row: ChatTurnFoldRow): string {
    if (row.status === 'denied') return 'denied by you, not run';
    // The launch is over at once: what counts is how the subagent does.
    if (row.subagent && row.status !== 'failed' && row.status !== 'interrupted' && !row.awaitingUser) return subagentState(row.subagent);
    if (row.status === 'failed') return (row.exitCode ? `exit ${row.exitCode} after ` : 'failed after ') + formatTurnDuration(row.ms);
    if (row.status === 'interrupted') return 'interrupted after ' + formatTurnDuration(row.ms);
    if (row.awaitingUser) return 'waiting for you';
    if ((row.status === 'in_progress' || row.status === 'pending') && running) return 'running';
    return formatTurnDuration(row.ms);
  }
</script>

{#snippet titleOf(row: ChatTurnFoldRow)}
  {#if row.bySubagent}<span class="by">subagent ›</span>{' '}{/if}{#if row.subagent}<strong>{showControls(subagentName(row.subagent))}</strong>{#if row.subagent.task}: {showControls(row.subagent.task)}{/if}{:else}{showControls(row.title)}{/if}
{/snippet}

{#snippet rowView(row: ChatTurnFoldRow)}
  <div class={'fold-row status-' + row.status} class:awaiting={row.awaitingUser} class:child={!!row.parent || row.bySubagent}
       data-testid="turn-fold-row">
    <span class="row-kind" title={row.kind} aria-hidden="true">{row.subagent ? '🤖' : KIND_ICON[row.kind] ?? KIND_ICON.other}</span>
    {#if rowDetail?.has(row)}
      <button type="button" class="row-title row-toggle" title={showControls(row.subagent?.task ?? row.path ?? row.title)}
        aria-expanded={isDetailOpen(row)} onclick={() => (detailOpen[row.id] = !isDetailOpen(row))}>{@render titleOf(row)}</button>
    {:else}
      <span class="row-title" title={showControls(row.subagent?.task ?? row.path ?? row.title)}>{@render titleOf(row)}</span>
    {/if}
    <span class="row-time">{rowTime(row)}</span>
    {#if rowDetail?.has(row) && isDetailOpen(row)}
      <div class="row-detail">{@render rowDetail.view(row)}</div>
    {/if}
  </div>
{/snippet}

<div class="turn-fold" class:failed class:running data-testid="turn-fold" data-state={fold.state}>
  <button
    type="button"
    class="fold-line"
    aria-expanded={open}
    onclick={onToggle}
    data-testid="turn-fold-toggle"
  >
    <span class="caret" aria-hidden="true">{open ? '▾' : '▸'}</span>
    <span class="fold-text">
      {#if lead}{lead}{#if counts}{' '}· {counts}{/if}
      {:else if counts}{counts} · {elapsed}
      {:else}{running ? 'Working' : 'Worked'} · {elapsed}
      {/if}
    </span>
    {#if running && fold.latest}
      <span class="fold-latest" data-testid="turn-fold-latest">
        <span aria-hidden="true">{KIND_ICON[fold.latest.kind] ?? KIND_ICON.other}</span> {fold.latest.title}
      </span>
    {/if}
    {#if share > 0}
      <span class="edit-share" title="Share of calls that edited files" aria-hidden="true">
        <span class="edit-share-fill" style:width={`${Math.round(share * 100)}%`}></span>
      </span>
    {/if}
  </button>

  {#if open}
    <div class="fold-body" data-testid="turn-fold-body">
      {#each entries as entry (entry.kind === 'row' ? 'r:' + entry.row.id : 't:' + entry.message.id)}
        {#if entry.kind === 'row'}
          {@render rowView(entry.row)}
        {:else}
          <div class="fold-narration" {@attach linkedText(entry.message.content)}></div>
        {/if}
      {/each}
      {#if fold.rowsOmitted > 0}
        <div class="fold-omitted">{fold.rowsOmitted} more {fold.rowsOmitted === 1 ? 'call' : 'calls'} not listed</div>
      {/if}
    </div>
  {/if}

  {#each standing as row (row.id)}
    {@render rowView(row)}
  {/each}
</div>

<style>
  .turn-fold {
    display: grid;
    gap: 0.15rem;
    margin: 0.2rem 0;
    font-size: 0.78rem;
  }

  .fold-line {
    display: flex;
    align-items: center;
    gap: 0.4rem;
    width: 100%;
    padding: 0.2rem 0.4rem;
    border: none;
    border-left: 2px solid var(--border-color);
    border-radius: 0 3px 3px 0;
    background: transparent;
    color: var(--text-muted);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }
  .fold-line:hover { background: var(--bg-tertiary); }
  .fold-line[aria-expanded='true'] { border-left-color: var(--accent); }
  .running .fold-line { border-left-color: var(--accent); }
  .failed .fold-line { border-left-color: var(--intent-error); color: var(--tx-error); }

  .caret { width: 0.8em; flex-shrink: 0; }
  .fold-text { flex-shrink: 0; font-variant-numeric: tabular-nums; }
  .fold-latest {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--text-muted);
  }

  .edit-share {
    flex-shrink: 0;
    width: 2.5rem;
    height: 0.3rem;
    margin-left: auto;
    border-radius: 2px;
    background: var(--bg-tertiary);
    overflow: hidden;
  }
  .edit-share-fill { display: block; height: 100%; background: var(--accent); }

  .fold-body {
    display: grid;
    gap: 0.15rem;
    margin-left: 0.5rem;
    padding-left: 0.3rem;
    border-left: 1px solid var(--border-color);
  }

  .fold-narration {
    padding: 0.1rem 0.4rem;
    color: var(--text-muted);
    white-space: pre-wrap;
    word-break: break-word;
  }

  .fold-omitted { padding: 0.1rem 0.4rem; color: var(--text-muted); font-style: italic; }

  .fold-row {
    display: grid;
    grid-template-columns: 1.4rem 1fr auto;
    gap: 0.4rem;
    align-items: baseline;
    padding: 0.15rem 0.4rem;
    border-left: 2px solid var(--border-color);
  }
  .fold-row.child { margin-left: 1rem; }
  .fold-row.status-failed { border-left-color: var(--intent-error); color: var(--tx-error); }
  .fold-row.status-denied { border-left-color: var(--intent-warning); color: var(--text-muted); }
  .fold-row.status-denied .row-title { text-decoration: line-through; }
  .by { color: var(--text-muted); }
  .fold-row.status-in_progress,
  .fold-row.status-pending { border-left-color: var(--accent); }
  .fold-row.status-interrupted { border-left-color: var(--intent-warning); }
  .fold-row.awaiting { border-left-color: var(--intent-warning); }

  .row-title { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .row-toggle { padding: 0; border: none; background: transparent; color: inherit; font: inherit; text-align: left; cursor: pointer; }
  .row-toggle:hover { text-decoration: underline; }
  .row-detail { grid-column: 1 / -1; min-width: 0; }
  .row-time { font-variant-numeric: tabular-nums; color: var(--text-muted); white-space: nowrap; }
</style>

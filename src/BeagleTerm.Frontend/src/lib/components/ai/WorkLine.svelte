<script lang="ts">
  /**
   * One thing the agent did, folded to a line: what, on what, what came of it, and how long it took. A click opens it, and
   * Ctrl+O opens or folds all of them. Shared by the tool calls and the thoughts.
   */
  import type { Snippet } from 'svelte';
  import { formatTurnDuration } from '$lib/stores/chat-turn-fold';
  import { whileVisible } from '$lib/stores/page-visibility.svelte';
  import type { AiChatSession, WorkState } from '$lib/stores/ai-chat.svelte';

  interface Props {
    entry: { id: string; state: WorkState; timestamp?: Date; endedAt?: Date };
    session: AiChatSession;
    icon: string;
    title: string;
    target?: string;
    outcome?: string;
    /** It has not begun: the user must answer first, about this one or about one before it. */
    waiting?: 'user' | 'turn';
    /** What stands under the line when it is open; without it there is nothing to open. */
    detail?: Snippet;
    /** What stands under the line folded or not. */
    stays?: Snippet;
  }
  let { entry, session, icon, title, target = '', outcome = '', waiting, detail, stays }: Props = $props();

  const running = $derived(entry.state === 'running');
  const open = $derived(!!detail && session.isFoldOpen(entry.id));

  let now = $state(Date.now());
  $effect(() => {
    if (!running) return;
    return whileVisible(() => (now = Date.now()), 1000);
  });

  const time = $derived.by(() => {
    if (waiting) return waiting === 'user' ? 'waiting for you' : 'not started';
    const end = entry.endedAt?.getTime() ?? (running ? now : undefined);
    const took = end !== undefined && entry.timestamp ? formatTurnDuration(end - entry.timestamp.getTime()) : null;
    // From before its host kept times.
    if (took === null) return entry.state === 'done' || entry.state === 'denied' ? '' : entry.state;
    switch (entry.state) {
      case 'running': return `running · ${took}`;
      case 'interrupted': return `interrupted after ${took}`;
      case 'failed': return `failed after ${took}`;
      case 'done': return took;
      // Nothing ran: how long the user took is not the call's time.
      case 'denied': return '';
    }
  });
</script>

{#snippet line()}
  <span class="caret" aria-hidden="true">{detail ? (open ? '▾' : '▸') : ''}</span>
  <span class="icon" aria-hidden="true">{icon}</span>
  <span class="title">{title}</span>
  <span class="target" title={target}>{target}</span>
  {#if outcome}<span class="outcome" title={outcome}>{outcome}</span>{/if}
  <span class="time">{time}</span>
{/snippet}

<div class={'work state-' + entry.state} class:waiting={waiting === 'user'} class:next={waiting === 'turn'} data-testid="chat-work" data-entry={entry.id} data-state={waiting ? (waiting === 'user' ? 'waiting' : 'next') : entry.state}>
  {#if detail}
    <button type="button" class="line" aria-expanded={open} title="Ctrl+O opens or folds all"
      onclick={() => session.toggleFold(entry.id)}>{@render line()}</button>
  {:else}
    <div class="line">{@render line()}</div>
  {/if}
  {#if stays}<div class="detail" data-testid="chat-work-stays">{@render stays()}</div>{/if}
  {#if open}
    <div class="detail" data-testid="chat-work-detail">{@render detail?.()}</div>
  {/if}
</div>

<style>
  .work { font-size: 0.78rem; border-left: 2px solid var(--border-color); min-width: 0; }
  .state-running { border-left-color: var(--accent); }
  .next { border-left-color: var(--border-color); }
  .state-failed { border-left-color: var(--intent-error); }
  .state-interrupted, .waiting { border-left-color: var(--intent-warning); }

  .line { display: flex; align-items: baseline; gap: 0.4rem; width: 100%; padding: 0.15rem 0.4rem; border: none;
    background: transparent; color: var(--text-muted); font: inherit; text-align: left; }
  button.line { cursor: pointer; }
  button.line:hover { background: var(--bg-tertiary); }

  .caret { width: 0.8em; flex-shrink: 0; }
  .icon { width: 1.2em; flex-shrink: 0; text-align: center; }
  .title { flex-shrink: 0; font-weight: 600; color: var(--text-primary); }
  .target { flex: 1 1 auto; min-width: 3rem; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-family: var(--font-mono); }
  .outcome { flex: 0 1 auto; max-width: 45%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .state-failed .outcome, .state-failed .time { color: var(--intent-error); }
  .waiting .time, .state-interrupted .time { color: var(--intent-warning); }
  .time { flex-shrink: 0; font-variant-numeric: tabular-nums; }

  .detail { display: grid; gap: 0.3rem; padding: 0.2rem 0.4rem 0.4rem 1.6rem; min-width: 0; }
</style>

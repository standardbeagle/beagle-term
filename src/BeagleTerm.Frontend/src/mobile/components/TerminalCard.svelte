<script lang="ts">
  /**
   * One terminal on a phone: a single tap target (the whole card, ≥72px) that opens it, a state pill in the shared
   * activity vocabulary (`activity-state.ts`, with `StateRing` around the card), and what it is — its name, agent,
   * project and host — with one short line of what it last said and how long it has been in that state.
   *
   * The pill is text on a tinted fill with a solid dot: the words carry the state, so it reads in sunlight and in dark
   * mode alike, never by colour alone.
   */
  import StateRing from '$lib/components/StateRing.svelte';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { ago, LOCAL_HOST } from '../inbox-model';
  import type { TerminalCard } from '../terminals-model';

  interface Props {
    card: TerminalCard;
    now: number;
    /** The redacted prompt lines of a terminal that waits, when the store has them. */
    preview?: string[];
    /** The desktop that shows it, when one does. */
    place?: string | null;
    /** Shown on the card when its group does not already say it. */
    showProject?: boolean;
    showHost?: boolean;
    focused?: boolean;
    onopen: (processId: string) => void;
  }

  let { card, now, preview, place = null, showProject = false, showHost = false, focused = false, onopen }: Props = $props();

  const a = $derived(card.activity);
  const agentWord = $derived(a.agent ? a.agent[0].toUpperCase() + a.agent.slice(1) : 'Shell');
  const when = $derived(ago(card.since, now).replace(/ ago$/, ''));
  const action = $derived(card.state === 'needs-input' ? (a.agent ? 'Open and answer' : 'Open') : 'Open');
</script>

<button
  type="button"
  class="card"
  data-testid="mobile-terminal-card"
  data-process-id={card.processId}
  data-state={card.state}
  data-focused={focused || undefined}
  onclick={() => onopen(card.processId)}
  aria-label="{action}: {card.name}, {card.label}"
>
  <StateRing state={card.state} announce={false} />
  <span class="top">
    <span class="pill" data-state={card.state} data-testid="mobile-terminal-state"><span class="dot" aria-hidden="true"></span>{card.label}</span>
    <span class="when" title="Time in this state">{when}</span>
  </span>
  <span class="name">{card.name}</span>
  <span class="meta">
    <span class="agent">{agentWord}</span>
    {#if showProject && a.project}<span class="sep">·</span><span class="project">{a.project.name}</span>{/if}
    {#if place}<span class="sep">·</span><span class="place">{place}</span>{/if}
    {#if showHost && a.hostKey !== LOCAL_HOST}<span class="sep">·</span><span class="host">{hostLabelOf(a.hostKey)}</span>{/if}
  </span>
  {#if card.state === 'needs-input' && preview?.length}
    <pre class="preview" data-testid="mobile-preview">{preview.join('\n')}</pre>
  {:else if card.line}
    <span class="line">{card.line}</span>
  {/if}
</button>

<style>
  .card {
    position: relative;
    display: flex;
    flex-direction: column;
    align-items: stretch;
    gap: 4px;
    width: 100%;
    min-height: 72px;
    padding: 12px 14px;
    border-radius: 14px;
    border: 1px solid var(--border);
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
    text-align: left;
    touch-action: manipulation;
    -webkit-tap-highlight-color: transparent;
  }

  .card:active {
    background: var(--surface-overlay);
  }

  .card[data-focused] {
    box-shadow: 0 0 0 2px var(--accent, var(--intent-info));
  }

  .top {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .pill {
    --state: var(--accent-green, #2e7d32);
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 3px 10px 3px 8px;
    border-radius: 999px;
    border: 1px solid color-mix(in srgb, var(--state) 70%, transparent);
    background: color-mix(in srgb, var(--state) 16%, var(--surface-raised));
    color: var(--text-primary);
    font-size: 13px;
    font-weight: 650;
    line-height: 1.3;
  }

  .pill[data-state='needs-input'] {
    --state: var(--accent-orange, var(--intent-warning, #e65100));
  }

  .pill[data-state='working'] {
    --state: var(--accent-blue, #1565c0);
  }

  .pill[data-state='stalled'] {
    --state: var(--intent-warning, #b26a00);
  }

  .pill[data-state='disconnected'] {
    --state: var(--text-muted, #757575);
  }

  .dot {
    width: 9px;
    height: 9px;
    border-radius: 50%;
    background: var(--state);
    flex: none;
  }

  .pill[data-state='working'] .dot {
    animation: pulse 1.6s ease-in-out infinite;
  }

  @media (prefers-reduced-motion: reduce) {
    .pill[data-state='working'] .dot {
      animation: none;
    }
  }

  @keyframes pulse {
    50% {
      opacity: 0.35;
    }
  }

  .when {
    margin-left: auto;
    font-size: 13px;
    color: var(--text-muted);
    flex: none;
  }

  .name {
    font-size: 17px;
    font-weight: 650;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .meta {
    display: flex;
    gap: 6px;
    min-width: 0;
    font-size: 14px;
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
  }

  .meta > span {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .agent {
    color: var(--text-primary);
    font-weight: 600;
    flex: none;
  }

  .line {
    font-size: 14px;
    color: var(--text-primary);
    overflow: hidden;
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    overflow-wrap: anywhere;
  }

  .preview {
    margin: 2px 0 0;
    padding: 8px 10px;
    border-radius: 8px;
    background: var(--term-bg);
    color: var(--term-fg);
    font-family: var(--font-mono, ui-monospace, monospace);
    font-size: 12px;
    line-height: 1.35;
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }
</style>

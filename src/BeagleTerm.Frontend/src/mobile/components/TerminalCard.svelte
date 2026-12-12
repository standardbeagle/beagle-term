<script lang="ts">
  /**
   * One terminal on a phone: a single tap target (the whole card, ≥72px) that opens it. It leads with WHO it is
   * (`CardHeader`: the project and branch, the agent or "Shell", then host, desktop and the user's name for it), then
   * its state as a pill in the shared activity vocabulary (`activity-state.ts`, with `StateRing` around the card) and
   * when it last did something, then what it is working on (its program's title) or last said.
   *
   * The accessible name is "project, agent, state" (`cardAccessibleName`), plus what tells it apart from a card that
   * reads the same. The pill is text on a tinted fill with a solid dot: the words carry the state, never colour alone.
   */
  import StateRing from '$lib/components/StateRing.svelte';
  import { cleanTitle } from '$lib/utils/dock-identity';
  import { cardAccessibleName, cardIdentity, type CardIdentity } from '$lib/utils/card-identity';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { ago } from '../inbox-model';
  import { cardFactsOf, type CardLook } from '../card-facts';
  import type { TerminalCard } from '../terminals-model';
  import CardHeader from './CardHeader.svelte';

  interface Props {
    card: TerminalCard;
    now: number;
    /** Who it is, as the store worked it out across every card (with a disambiguator when one is needed). */
    look?: CardLook;
    /** The redacted prompt lines of a terminal that waits, when the store has them. */
    preview?: string[];
    focused?: boolean;
    onopen: (processId: string) => void;
  }

  let { card, now, look, preview, focused = false, onopen }: Props = $props();

  const a = $derived(card.activity);
  const identity = $derived<CardIdentity>(look?.identity ?? cardIdentity(cardFactsOf(a, undefined, hostLabelOf(a.hostKey))));
  const tell = $derived(look?.disambiguator ?? null);
  const when = $derived(ago(card.since, now).replace(/ ago$/, ''));
  const lastActive = $derived(a.lastOutputAt !== null && a.lastOutputAt > card.since ? ago(a.lastOutputAt, now) : null);
  /** What it is working on: the title its program set (Claude Code's is the session's task), when it says more. */
  const task = $derived(cleanTitle(a.title ?? undefined, a.agent ?? (a.program ?? '').split(/\s+/)[0] ?? ''));
</script>

<button
  type="button"
  class="card"
  data-testid="mobile-terminal-card"
  data-process-id={card.processId}
  data-state={card.state}
  data-focused={focused || undefined}
  onclick={() => onopen(card.processId)}
  aria-label={cardAccessibleName(identity, card.label, tell)}
>
  <StateRing state={card.state} announce={false} />
  <CardHeader {identity} disambiguator={tell} />
  <span class="top">
    <span class="pill" data-state={card.state} data-testid="mobile-terminal-state"><span class="dot" aria-hidden="true"></span>{card.label}</span>
    <span class="when" title="Time in this state">{when}{#if lastActive} · active {lastActive}{/if}</span>
  </span>
  {#if task}<span class="task" data-testid="mobile-card-task">{task}</span>{/if}
  {#if card.state === 'needs-input' && preview?.length}
    <pre class="preview" data-testid="mobile-preview">{preview.join('\n')}</pre>
  {:else if card.line && card.line !== task}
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
    font-size: 13px;
    color: var(--text-muted);
    flex: none;
  }

  .task {
    font-size: 14px;
    font-weight: 600;
    color: var(--text-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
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

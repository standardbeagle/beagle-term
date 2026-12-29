<script lang="ts">
  /**
   * One terminal on a phone: a single tap target (the whole card, ≥72px) that opens it. It leads with WHO it is
   * (`CardHeader`: its one name, then the project and branch, the agent or "Shell", its host and desktop), then
   * its state as a pill in the shared activity vocabulary (`activity-state.ts`, with `StateRing` around the card) and
   * when it last did something, then one line from the shared descriptor (`phoneCardOf`): what it says it is doing,
   * else how long it has been on its task, else the work it holds.
   *
   * The accessible name is "name, project, agent, state" (`cardAccessibleName`), plus what tells it apart from a card
   * that reads the same. The pill is text on a tinted fill with a solid dot: the words carry the state, never colour alone.
   */
  import StateRing from '$lib/components/StateRing.svelte';
  import { cardAccessibleName, cardIdentity, type CardIdentity } from '$lib/utils/card-identity';
  import { hostLabelOf } from '$lib/utils/host-name';
  import { ago } from '../inbox-model';
  import { cardFactsOf, phoneCardOf, type CardLook } from '../card-facts';
  import type { TerminalCard } from '../terminals-model';
  import { paneTileState } from '$lib/utils/tile-header';
  import CardHeader from './CardHeader.svelte';
  import { full } from '$lib/utils/formats.svelte';
  import CountMark from '$lib/components/marks/CountMark.svelte';
  import { unreadWords } from '$lib/utils/unread-messages';

  interface Props {
    card: TerminalCard;
    now: number;
    /** Who it is, as the store worked it out across every card (with a disambiguator when one is needed). */
    look?: CardLook;
    /** The redacted prompt lines of a terminal that waits, when the store has them. */
    preview?: string[];
    focused?: boolean;
    /** The list already says the host (grouped by host): the card does not repeat it. */
    hideHost?: boolean;
    onopen: (processId: string) => void;
    /** Shows the messages its agent has not read. */
    onmessages?: (processId: string) => void;
  }

  let { card, now, look, preview, focused = false, hideHost = false, onopen, onmessages }: Props = $props();

  const taskId = $props.id();
  const a = $derived(card.activity);
  const unread = $derived(a.unread ?? 0);
  const identity = $derived<CardIdentity>(look?.identity ?? cardIdentity(cardFactsOf(a, undefined, null)));
  const tell = $derived(look?.disambiguator ?? null);
  const when = $derived(ago(card.since, now).replace(/ ago$/, ''));
  const lastActive = $derived(a.lastOutputAt !== null && a.lastOutputAt > card.since ? ago(a.lastOutputAt, now) : null);
  /** Its line from the shared descriptor, when it says something the headline does not. */
  const phone = $derived(phoneCardOf(a, hostLabelOf(a.hostKey), card.label, now));
  const task = $derived(phone.line && phone.line !== identity.headline ? phone.line : null);
</script>

<button
  type="button"
  class="card"
  data-testid="mobile-terminal-card"
  data-process-id={card.processId}
  data-state={card.state}
  data-focused={focused || undefined}
  onclick={() => onopen(card.processId)}
  aria-label={`${cardAccessibleName(identity, card.label, tell)}${unread ? `, ${unreadWords(unread)}` : ''}`}
  aria-describedby={task ? taskId : undefined}
>
  <StateRing state={card.state} announce={false} />
  <CardHeader {identity} disambiguator={tell} {hideHost} consoleState={paneTileState(card.state, 'shell').orb} />
  <span class="top">
    <span class="pill" data-state={card.noStatus ? 'no-status' : card.state} data-testid="mobile-terminal-state"><span class="dot" aria-hidden="true"></span>{card.label}</span>
    <span class="when" title={`In this state since ${full(card.since)}${lastActive ? ` · last active ${full(a.lastOutputAt ?? NaN)}` : ''}`}>{when}{#if lastActive}{' '}· active {lastActive}{/if}</span>
    <!-- The card is one button, so this is a pointer's shortcut; opened, the terminal's header has it as a button. -->
    <CountMark kind="message" size="touch" inert count={unread} label={unreadWords(unread)} onopen={() => onmessages?.(card.processId)} />
  </span>
  {#if task}<span class="task" id={taskId} data-testid="mobile-card-task" title={task}>{task}</span>{/if}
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

  /* At the state row's end, in the pill's own height: nothing moves when it comes or goes. */
  .top { min-height: 26px; }
  .top :global(.count-mark) { margin-left: auto; }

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

  .pill[data-state='no-status'],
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

  /* A few breaths when it starts working, then a still dot: a phone showing a list of working agents must not
     redraw every frame for as long as they work. */
  .pill[data-state='working'] .dot {
    animation: pulse 1.6s ease-in-out 3;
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

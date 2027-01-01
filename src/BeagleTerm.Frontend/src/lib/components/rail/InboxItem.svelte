<script lang="ts">
  /** What an item of the Inbox shows: its glyph with its state, its name, where it is and what it says. */
  import type { InboxEntry } from '$lib/utils/inbox-items';
  import ConsoleIcon from '../ConsoleIcon.svelte';
  import { consoleLink } from '$lib/stores/console-identity';
  import StateOrb from './StateOrb.svelte';
  import CountMark from '../marks/CountMark.svelte';
  import { openMessages } from '$lib/stores/terminal-marks';
  import { unreadWords } from '$lib/utils/unread-messages';
  import MetaLine from './MetaLine.svelte';
  import RailIcon from './rail-icons.svelte';
  import { orbOf, flowOf, consoleOf, kindIconOf, contextOf, askOf, machineOf, metaOf, ageOf, terminalOf, titleOf, unreadOf } from './inbox-words';

  interface Props {
    entry: InboxEntry;
    now: number;
    /** A card of Needs you, which also says what it asks; otherwise a row. */
    card?: boolean;
    /** The item has the list's tab stop. */
    tabStop: boolean;
  }

  let { entry, now, card = false, tabStop }: Props = $props();

  const cli = $derived(consoleOf(entry));
  const terminal = $derived(terminalOf(entry));
  const unread = $derived(unreadOf(entry));
</script>

<span class="lead" data-s={orbOf(entry, now)}>
  {#if cli}
    <ConsoleIcon state={orbOf(entry, now)} link={consoleLink(cli)} />
  {:else}
    <span class="kind" data-icon={kindIconOf(entry)}><RailIcon name={kindIconOf(entry)} /></span>
    <span class="badge"><StateOrb state={orbOf(entry, now)} flow={flowOf(entry, now)} halo={card && entry.orb === 'needs'} size={10} /></span>
  {/if}
</span>
<span class="tx">
  <span class="l1">
    <span class="t" title={titleOf(entry)}>{entry.title}</span>
    {#if terminal}
      <CountMark kind="message" size="small" count={unread} label={unreadWords(unread)}
        tabindex={tabStop ? 0 : -1} onopen={(el) => openMessages([terminal], entry.title, el)} />
    {/if}{#if ageOf(entry, now)}<span class="age">{ageOf(entry, now)}</span>{/if}
  </span>
  {#if entry.card}<span class="ctx" data-testid="inbox-card-context"><MetaLine phrases={contextOf(entry)} />{#if entry.card.host}<span class="host-chip" title={entry.card.hostTitle} data-testid="inbox-card-host">{entry.card.host}</span>{/if}</span>{/if}
  <MetaLine phrases={card ? metaOf(entry, now) : [...machineOf(entry), ...metaOf(entry, now)]} />
  {#if card}
    {#if askOf(entry)}<span class="ask" data-testid="inbox-ask" title={askOf(entry)}>{askOf(entry)}</span>{/if}
    {#if entry.hostLine && entry.hostLine.length > 0}
      <span class="host-line">{entry.hostLine.join(' · ')}</span>
    {/if}
    {#if entry.foldedNeeds}
      <span class="host-line">{entry.foldedNeeds} waiting on you there, unreachable until it is back</span>
    {/if}
  {:else if entry.subagents?.length}
    <ul class="subs" data-testid="inbox-subagents">
      {#each entry.subagents as sub, i (i)}
        <li class:waiting={!!sub.waitingOn} title={[sub.kind, sub.doing, sub.waitingOn && `waiting on ${sub.waitingOn}`].filter(Boolean).join(' · ')}>
          <span class="sub-kind">{sub.kind}</span>
          {#if sub.waitingOn}<span class="sub-wait">waiting on {sub.waitingOn}</span>{/if}
          {#if sub.doing}<span class="sub-doing">{sub.doing}</span>{/if}
        </li>
      {/each}
    </ul>
  {/if}
</span>

<style>
  .subs {
    margin: 3px 0 0;
    padding: 0 0 0 2px;
    gap: 1px;
    font-size: var(--fs-meta);
    color: var(--text-muted);
  }
  .subs li {
    display: flex;
    gap: 6px;
    min-width: 0;
    white-space: nowrap;
  }
  .subs li::before {
    content: '◯';
    font-size: 0.8em;
    opacity: 0.7;
  }
  .sub-kind { flex: none; font-weight: 600; }
  .sub-wait { flex: none; color: var(--warning, #d29922); }
  .sub-doing { overflow: hidden; text-overflow: ellipsis; min-width: 0; }

  ul {
    list-style: none;
    margin: 0;
    padding: 0 6px 0 4px;
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  /* A kind tile with the state orb as its corner badge: what it is, then how it is. */
  .lead {
    flex: none;
    position: relative;
    width: 22px;
    height: 22px;
    margin-top: 1px;
  }

  .kind {
    position: absolute;
    inset: 0 2px 2px 0;
    display: grid;
    place-items: center;
    border-radius: 5px;
    color: var(--text-muted);
    background: color-mix(in srgb, currentColor 10%, transparent);
  }

  .lead[data-s='needs'] .kind { color: var(--st-needs); }
  .lead[data-s='working'] .kind,
  .lead[data-s='running'] .kind { color: var(--st-working); }
  .lead[data-s='stalled'] .kind { color: var(--st-stalled); }
  .lead[data-s='fail'] .kind { color: var(--st-error); }
  .lead[data-s='done'] .kind { color: var(--st-done); }

  .badge {
    position: absolute;
    right: -1px;
    bottom: -1px;
    display: grid;
    place-items: center;
    width: 12px;
    height: 12px;
    border-radius: 50%;
    background: var(--surface-raised);
  }

  :global(.row) .badge { background: var(--rail-bg); }
  :global(.row:hover) .badge { background: var(--rail-hover); }

  .tx {
    flex: 1;
    min-width: 0;
    display: flex;
    flex-direction: column;
    gap: 1px;
    font-size: var(--fs-meta);
    line-height: 1.35;
    color: var(--text-primary);
  }

  .l1 {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  .t {
    flex: 0 1 auto;
    min-width: 0;
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  /* A terminal card's context line (project · agent · host): under the name, in the muted colour. No opacity: on a light card it left the text at 3.5:1. */
  .ctx {
    display: flex;
    align-items: baseline;
    gap: 6px;
    min-width: 0;
  }

  /* The host, said only when it tells the user something: once, compact, by its alias. */
  .host-chip {
    flex: none;
    padding: 0 5px;
    border-radius: 4px;
    border: 1px solid var(--border);
    font-size: 0.92em;
    line-height: 1.3;
    white-space: nowrap;
  }

  .age {
    flex: none;
    margin-left: auto;
    color: var(--text-muted);
    font-variant-numeric: tabular-nums;
  }

  .l1 :global(.count-mark) { margin: -1px 0 -1px auto; }
  .l1 :global(.count-mark + .age) { margin-left: 0; }

  .host-line {
    color: var(--text-muted);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }

  /* The question itself, under the card's state line: two lines at most, in the body text colour. */
  .ask {
    display: -webkit-box;
    -webkit-line-clamp: 2;
    line-clamp: 2;
    -webkit-box-orient: vertical;
    overflow: hidden;
    margin-top: 2px;
    font-size: var(--fs-meta);
    font-weight: 600;
    line-height: 1.4;
    color: var(--text-primary);
  }
</style>

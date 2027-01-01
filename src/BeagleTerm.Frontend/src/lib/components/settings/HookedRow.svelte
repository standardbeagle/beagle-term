<!--
  One thing hooked up to BeagleTerm, in Settings → Add-ons: what it is, how it is doing and its switch on one line; what it
  does and where it shows up under it; the rest behind Details. One that needs the user says why, with its last output and
  Restart in reach, without being opened.
-->
<script lang="ts">
  import type { RowActions } from './kit/CollectionEditor.svelte';
  import type { PlacedItem } from '$lib/stores/hooked.svelte';
  import { kindBesideHeading, nextStep, restartWords, stateWords, toneOf, whenWords } from '$lib/utils/hooked-items';
  import { hostLabelOf } from '$lib/utils/host-name';
  import Switch from './kit/Switch.svelte';

  interface Props {
    item: PlacedItem;
    /** More than one host is listed: say which this is on. */
    withHost: boolean;
    actions: RowActions;
    open: boolean;
    busy: boolean;
    /** Why the last thing asked of it was not done. */
    problem: string | null;
    onToggle: () => void;
    onSwitch: (on: boolean) => void;
    onRestart: () => void;
    onKeep: () => void;
    /** Moves a status-bar command along the bar; absent at an end of it. */
    onMove?: { earlier?: () => void; later?: () => void };
  }

  let { item, withHost, actions, open, busy, problem, onToggle, onSwitch, onRestart, onKeep, onMove }: Props = $props();
  const id = $props.id();
  const tone = $derived(toneOf(item));
  const retry = $derived(item.state === 'backoff' ? whenWords(item.retryAt) : null);
  const facts = $derived([
    ['Command', item.command, 'mono'],
    ['Version', item.version, ''],
    [item.kind === 'plugin' ? 'Author' : 'Added by', item.addedBy, ''],
    ['Secrets', item.secrets?.length ? item.secrets.join(', ') : null, 'mono'],
    ['Started', item.state === 'running' ? whenWords(item.startedAt) : null, ''],
  ].filter((f): f is [string, string, string] => !!f[1]));
  const restartWord = $derived(restartWords(item));
  const place = $derived([kindBesideHeading(item), withHost && item.host ? `on ${hostLabelOf(item.host, item.label)}` : null].filter(Boolean).join(' '));
  const step = $derived(nextStep(item, item.can.edit));
  const editWords = $derived(item.kind === 'mcp' ? 'Edit' : 'Edit command');
  const hasSwitch = $derived(item.can.switch && item.on !== null);
</script>

{#snippet restartButton()}
      {#if item.can.restart}
        <button type="button" class="sk-btn" disabled={busy} onclick={onRestart} aria-label="{restartWord} {item.name}">{busy ? 'Working…' : restartWord}</button>
      {/if}
{/snippet}

{#snippet editButton()}
      {#if item.can.edit && item.kind !== 'live' && (open || item.trouble)}<button type="button" class="sk-btn" onclick={actions.edit} aria-label="Edit {item.name}">{editWords}</button>{/if}
{/snippet}

<div class="row" data-testid="addon-row" data-id={item.id} data-name={item.name} data-state={item.state}>
  <div class="head">
    <button type="button" class="disclose" aria-expanded={open} aria-controls="{id}-details" onclick={onToggle}>
      <span class="chevron" class:open aria-hidden="true">›</span>
      <span class="name">{item.name}{#if place}<span class="kind">{place}</span>{/if}</span>
    </button>
    <span class="state" data-testid="addon-state"><span class="dot {tone}" aria-hidden="true"></span><span>{stateWords(item)}{#if retry}&nbsp;{retry}{/if}</span></span>
    <span class="switch-place">
      {#if hasSwitch && item.on !== null}
        <Switch bare checked={item.on} label="{item.name} on" onChange={(on) => { if (!busy) onSwitch(on); }} />
      {/if}
    </span>
  </div>
  {#if item.about || item.shows.length}
    {@const about = [item.about, item.shows.length ? `Shows in: ${item.shows.join(', ')}` : ''].filter(Boolean).join(' · ')}
    <p class="about" title={about}>{about}</p>
  {/if}
  {#if item.trouble || (item.reason && item.state !== 'running')}
    <p class="reason" data-testid="addon-reason">{item.reason}</p>
  {/if}
  {#if item.trouble && item.output && item.output !== item.reason}
    <p class="about">Last output{#if whenWords(item.outputAt)}, {whenWords(item.outputAt)}{/if}</p>
    <pre class="output" data-testid="addon-output">{item.output}</pre>
  {/if}
  {#if step}<p class="reason">{step}</p>{/if}
  {#if problem}<p class="sk-error" role="alert">{problem}</p>{/if}

  <div class="details" id="{id}-details" hidden={!open && !item.trouble && !item.can.keep}>
    {#if open}
      {#if item.reason && !item.trouble && item.state === 'running'}<p class="reason">{item.reason}</p>{/if}
      <dl>
        {#each facts as [term, value, face] (term)}
          <dt>{term}</dt><dd class={face}>{value}</dd>
        {/each}
        {#each item.widgets ?? [] as widget (widget.kind)}
          <dt>Widget</dt>
          <dd data-testid="addon-widget">{widget.title} <span class="mono when">{widget.kind}</span>{#if widget.description}<br />{widget.description}{/if}</dd>
        {/each}
        {#if item.kind === 'program' && item.state === 'running' && !item.output}
          <dt>Last output</dt><dd class="when">Nothing printed yet</dd>
        {:else if item.output && !item.trouble}
          <dt>Last output</dt><dd class="mono">{item.output}{#if whenWords(item.outputAt)}{' '}<span class="when">({whenWords(item.outputAt)})</span>{/if}</dd>
        {/if}
      </dl>
    {/if}
    <div class="buttons">
      {#if item.can.keep}
        <button type="button" class="sk-btn" disabled={busy} onclick={onKeep}>Keep it running…</button>
      {/if}
      {@render editButton()}{@render restartButton()}
      {#if open}
        {#if onMove?.earlier}<button type="button" class="sk-btn" onclick={onMove.earlier}>Move left on the bar</button>{/if}
        {#if onMove?.later}<button type="button" class="sk-btn" onclick={onMove.later}>Move right on the bar</button>{/if}
        {#if item.can.remove}<button type="button" class="sk-btn last" onclick={actions.remove} aria-label="Remove {item.name}">Remove…</button>{/if}
      {/if}
    </div>
  </div>
</div>

<style>
  .row { display: flex; flex-direction: column; gap: 2px; min-width: 0; }
  /* The name takes what the state and the switch leave, and wraps inside it: the switches stay in one column. */
  .head { display: grid; grid-template-columns: minmax(0, 1fr) 11.5rem 40px; align-items: start; gap: 2px 10px; }
  .switch-place { min-height: 24px; justify-self: end; }
  .state, .head :global(.switch) { min-height: 26px; }
  .disclose {
    display: inline-flex; align-items: baseline; gap: 6px; min-width: 0; padding: 2px 4px 2px 0; border: none; border-radius: 4px;
    background: transparent; color: var(--text-primary); font: inherit; cursor: pointer; text-align: left;
  }
  .disclose:focus-visible { outline: 2px solid var(--accent); outline-offset: 1px; }
  .chevron { display: inline-block; width: 0.7em; color: var(--text-muted); transition: transform 120ms; }
  .chevron.open { transform: rotate(90deg); }
  .name { font-weight: 600; overflow-wrap: anywhere; }
  .kind { margin-left: 8px; font-size: 0.85em; font-weight: 400; color: var(--text-muted); }
  .state { display: inline-flex; align-items: center; gap: 6px; font-size: 0.85em; color: var(--text-primary); }
  /* Narrow: the state goes under the name, as on the phone; the switch stays at the right. */
  @container settings-body (max-width: 560px) {
    .head { grid-template-columns: minmax(0, 1fr) 40px; }
    .state { grid-row: 2; grid-column: 1; margin-left: calc(0.7em + 6px); }
    .switch-place { grid-row: 1; grid-column: 2; }
  }
  .dot { flex: none; width: 7px; height: 7px; border-radius: 50%; border: 1px solid var(--text-muted); }
  /* The app's one state vocabulary: blue-grey works, amber needs you, red failed; green would say "done". */
  .dot.ok { background: var(--state-work); border-color: var(--state-work); }
  .dot.warn { background: var(--state-needs); border-color: var(--state-needs); }
  .dot.bad { background: var(--state-fail); border-color: var(--state-fail); }
  .about, .reason { margin: 0 0 0 calc(0.7em + 6px); font-size: 0.85em; line-height: 1.45; overflow-wrap: anywhere; }
  .about { color: var(--text-muted); }
  .row:not(:has(.disclose[aria-expanded='true'])) > .about { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  .reason { color: var(--text-primary); }
  .output {
    margin: 2px 0 2px calc(0.7em + 6px); padding: 6px 8px; max-height: 9em; overflow: auto; font-size: 0.8em; white-space: pre-wrap; overflow-wrap: anywhere;
    background: var(--surface-base); border: 1px solid var(--border); border-radius: 4px;
  }
  .details { margin-left: calc(0.7em + 6px); }
  dl { display: grid; grid-template-columns: max-content minmax(0, 1fr); gap: 4px 12px; margin: 6px 0; font-size: 0.85em; }
  dt { color: var(--text-muted); }
  dd { margin: 0; overflow-wrap: anywhere; white-space: pre-wrap; }
  .mono { font-family: var(--font-mono, monospace); font-size: 0.95em; }
  .when { color: var(--text-muted); }
  .buttons { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 4px; }
  .last { margin-left: auto; }
  .buttons:empty { display: none; }
  @media (prefers-reduced-motion: reduce) { .chevron { transition: none; } }
</style>

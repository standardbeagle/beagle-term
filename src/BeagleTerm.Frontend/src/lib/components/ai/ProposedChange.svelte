<script lang="ts">
  /**
   * The lines a change adds and removes, with the numbers they have in the file and what stands around them. All of it is
   * an agent's text: shown as it is written, hidden characters included, and never as markup.
   */
  import { showControls } from '$lib/utils/control-marks';
  import { count } from '$lib/utils/formats.svelte';
  import { LONG_LINE, type ChangeRow, type ProposedChange } from '$lib/utils/proposed-change';

  /** Null while it is worked out. */
  let { change }: { change: ProposedChange | null } = $props();

  /** More than anyone reads at once; the rest is one press away. */
  const MAX_ROWS = 400;
  let whole = $state(false);

  const SIGNS = { same: ' ', added: '+', removed: '−', gap: '' };
  const lines = (n: number) => `${count(n)} ${n === 1 ? 'line' : 'lines'}`;
  const shown = $derived(!change?.shown ? [] : whole ? change.rows : change.rows.slice(0, MAX_ROWS));
  /** All the change is about, the lines it leaves alone not counted. */
  const size = $derived(change?.shown ? `+${count(change.added)} −${count(change.removed)}, ${lines(change.added + change.removed)} changed` : '');

  /** What is drawn of a line: all of it, or of a very long one the part that changes. */
  function part({ text, differs }: ChangeRow) {
    if (whole || text.length <= LONG_LINE) return { text, before: 0, after: 0, more: false };
    const start = Math.min(Math.max(0, (differs?.from ?? 0) - 100), text.length - LONG_LINE);
    const end = start + LONG_LINE;
    return { text: text.slice(start, end), before: start, after: text.length - end, more: !differs || differs.to > end };
  }
  const isLong = $derived(!!change?.shown && change.rows.some((row) => row.text.length > LONG_LINE));
  const characters = (n: number) => `${count(n)} ${n === 1 ? 'character' : 'characters'}`;

  const gap = (row: ChangeRow) => `${lines(row.count ?? 0)} unchanged`;
</script>

{#if !change}
  <p class="note" role="status" data-testid="change-loading">Reading the file to show the change…</p>
{:else if !change.shown}
  <p class="note refused" data-testid="change-refused">The change cannot be shown. {showControls(change.why)}</p>
{:else}
  <div class="change" data-testid="change">
    <p class="size" data-testid="change-size">{change.what ? `${showControls(change.what)}: ` : ''}{size}</p>
    {#if change.rows.length > 0}
      <!-- svelte-ignore a11y_no_noninteractive_tabindex (it scrolls) -->
      <div class="rows" class:numbered={change.numbered} role="region" aria-label="Change" tabindex="0">
        {#each shown as row, i (i)}
          {#if row.kind === 'gap'}
            <div class="gap">{gap(row)}</div>
          {:else}
            {@const drawn = part(row)}
            <div class="row {row.kind}">
              {#if change.numbered}<span class="n" aria-hidden="true">{row.before ?? ''}</span><span class="n" aria-hidden="true">{row.after ?? ''}</span>{/if}
              <span class="sign">{SIGNS[row.kind]}</span><span class="text">{#if drawn.before}<em>{characters(drawn.before)} before this</em>{' '}{/if}{showControls(drawn.text)}{#if drawn.after}{' '}<em class:more={drawn.more && row.kind !== 'same'}>{characters(drawn.after)} after this{drawn.more && row.kind !== 'same' ? ', with changes' : ''}</em>{/if}</span>
            </div>
          {/if}
        {/each}
      </div>
      {#if change.rows.length > MAX_ROWS || isLong}
        <button type="button" data-answers-nothing data-testid="change-all" onclick={() => (whole = !whole)}>
          {whole ? 'Show less' : change.rows.length > MAX_ROWS ? `Show all ${lines(change.rows.length)}` : 'Show the long lines whole'}
        </button>
      {/if}
    {:else}
      <p class="note">Nothing in the file changes.</p>
    {/if}
  </div>
{/if}

<style>
  .change { min-width: 0; }
  .size, .note { margin: 0 0 0.4rem; font-size: 0.85em; color: var(--text-muted); overflow-wrap: anywhere; }
  .refused { color: var(--intent-warning); }
  .rows { max-height: 45vh; overflow: auto; border-radius: 3px; background: var(--bg-tertiary); font-family: var(--font-mono); font-size: 0.85em; }
  .row { display: grid; grid-template-columns: 1.4em minmax(0, 1fr); }
  .numbered .row { grid-template-columns: 3.6em 3.6em 1.4em minmax(0, 1fr); }
  .n { padding-right: 0.6em; text-align: right; color: var(--text-muted); opacity: 0.7; user-select: none; }
  .sign { text-align: center; user-select: none; }
  .text { white-space: pre-wrap; overflow-wrap: anywhere; }
  .text em { color: var(--text-muted); }
  .text em.more { color: var(--intent-warning); }
  .same { color: var(--fg-muted); }
  .added { color: var(--accent-green); background-color: color-mix(in srgb, var(--accent-green) 10%, transparent); }
  .removed { color: var(--accent-red); background-color: color-mix(in srgb, var(--accent-red) 10%, transparent); }
  .gap { padding: 0.1rem 0.6rem; color: var(--text-muted); opacity: 0.8; border-block: 1px dashed var(--border-color); }
  button { padding: 0.2rem 0; border: none; background: transparent; color: var(--accent); font: inherit; font-size: 0.85em; cursor: pointer; }
  button:hover { text-decoration: underline; }
</style>

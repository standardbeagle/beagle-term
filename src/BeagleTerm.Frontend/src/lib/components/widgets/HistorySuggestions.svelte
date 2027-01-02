<script lang="ts">
  /** What could be cleaned up in the draft, each with a button that does it. */
  import { type foldAll, type Suggestion } from './history-suggest';

  interface Props {
    suggestions: Suggestion[];
    /** Every fold of them as one edit. */
    folds: ReturnType<typeof foldAll>;
    /** Whether all are listed, not only the first three. */
    all: boolean;
    disabled: boolean;
    /** One of them, or null for every fold. */
    onTake: (one: Suggestion | null) => void;
  }

  let { suggestions, folds, all = $bindable(), disabled, onTake }: Props = $props();

  const headingId = `history-suggestions-${crypto.randomUUID()}`;
</script>

<section class="suggestions" aria-labelledby={headingId}>
  <h4 id={headingId}>Suggested clean-up</h4>
  <ul>
    {#each all ? suggestions : suggestions.slice(0, 3) as one (one.hash + one.text)}
      <li>
        <button type="button" title="A goes to the first suggestion" {disabled} aria-label="Put in the draft: {one.text}" onclick={() => onTake(one)}>Put in the draft</button>
        <span>{one.text}. <span class="why">{one.reason}</span></span>
      </li>
    {/each}
  </ul>
  {#if suggestions.length > 3 || (folds && folds.count > 1)}
    <div class="actions">
      {#if folds && folds.count > 1}
        <button type="button" title="Put all folds in the draft (Shift+A)" {disabled} onclick={() => onTake(null)}>Put all {folds.count} folds in the draft</button>
      {/if}
      {#if suggestions.length > 3}
        <button type="button" aria-expanded={all} onclick={() => (all = !all)}>{all ? 'Show fewer' : `Show all ${suggestions.length}`}</button>
      {/if}
    </div>
  {/if}
</section>

<style>
  .actions button,
  .suggestions button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  h4 { color: var(--text-muted); }
  h4 { margin: 0 0 6px; font-size: calc(11 * var(--px)); }
  .actions { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .actions { margin-top: 4px; }
  .suggestions { margin-bottom: 10px; padding: 6px 8px; border: 1px solid var(--border); border-radius: 4px; }
  .suggestions h4 { margin: 0 0 4px; font: inherit; font-weight: 600; }
  .suggestions ul { display: grid; gap: 4px; margin: 0; padding: 0; list-style: none; }
  .suggestions li { display: flex; align-items: baseline; gap: 8px; }
  .suggestions li button { flex: none; }
  .suggestions li > span { min-width: 0; overflow-wrap: anywhere; }
  .suggestions .why { color: var(--text-muted); }
  .suggestions .actions { margin-top: 6px; }
  h4 { line-height: 1.4; }
</style>

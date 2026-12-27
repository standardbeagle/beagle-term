<script lang="ts">
  /** The changes of one file, each with a box to choose it. */
  import { count } from './git-history';
  import type { ChangedPart } from './history-split';

  interface Props {
    path: string;
    parts: readonly ChangedPart[];
    /** What each change is called in `chosen`, or null for one that is not here to choose. */
    ids: readonly (string | null)[];
    chosen: ReadonlySet<string>;
    disabled: boolean;
    onChoose: (id: string, on: boolean) => void;
  }

  let { path, parts, ids, chosen, disabled, onChoose }: Props = $props();
</script>

{#each parts as part, i}
  {@const id = ids[i]}
  {#if id !== null}
    <label class="part">
      <input
        type="checkbox"
        {disabled}
        aria-label="{path}, line {part.line}"
        checked={chosen.has(id)}
        onchange={(e) => onChoose(id, e.currentTarget.checked)}
      />
      <span class="muted">{part.line}</span>
      {#if part.text === null}
        <span class="muted">{count(part.removed, 'line')} removed, {part.added} added: too much to show</span>
      {:else}
        <pre>{#each part.text.replace(/\n$/, '').split('\n') as line}<span class={line.startsWith('+') ? 'added' : line.startsWith('-') ? 'removed' : 'muted'}>{line}{'\n'}</span>{/each}</pre>
      {/if}
    </label>
  {/if}
{/each}

<style>
  .muted { color: var(--text-muted); }
  .part { display: flex; align-items: flex-start; gap: 8px; margin: 2px 0 2px 20px; }
  input { flex: none; margin: 2px 0; }
  .part > .muted:first-of-type { flex: none; min-width: 36px; text-align: right; }
  pre {
    flex: 1;
    min-width: 0;
    max-height: 240px;
    margin: 0;
    overflow: auto;
    background: var(--surface-base);
    border-radius: 4px;
    font-family: var(--font-mono);
  }
  pre span { display: block; width: max-content; min-width: 100%; }
  .added { background: var(--diff-added-bg); }
  .removed { background: var(--diff-removed-bg); }
  input:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
</style>

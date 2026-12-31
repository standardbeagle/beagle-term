<script lang="ts">
  /** Text of any length, as lines: a long one shows its beginning and a button for the rest. */
  import { getDiffLineClass } from '$lib/components/widgets/git-status';
  import { capLines } from '$lib/utils/tool-call';
  import { getChatFind } from '$lib/utils/chat-find';

  interface Props {
    lines: string[];
    /** The lines are a diff's. */
    diff?: boolean;
    label: string;
  }
  let { lines, diff = false, label }: Props = $props();

  const MAX_LINES = 20;
  const MAX_CHARS = 4_000;

  let whole = $state(false);
  const cut = $derived(capLines(lines, MAX_LINES, MAX_CHARS));
  const find = getChatFind();
  /** What the user looks for stands in the part that is cut. */
  const places = (text: string[]) => text.join('\n').toLowerCase().split(find().toLowerCase()).length;
  const sought = $derived(cut !== null && find().trim() !== '' && places(lines) > places(cut.shown));
  const shown = $derived(cut && !whole && !sought ? cut.shown : lines);
</script>

<div class="long-text">
  <pre aria-label={label}>{#if diff}{#each shown as line, i (i)}<span class={getDiffLineClass(line)}>{line}
</span>{/each}{:else}{shown.join('\n')}{/if}</pre>
  {#if cut && !sought}
    <button type="button" onclick={() => (whole = !whole)}>
      {whole ? 'Show less' : cut.total > 1 ? `Show all ${cut.total} lines` : 'Show all'}
    </button>
  {/if}
</div>

<style>
  .long-text { min-width: 0; }
  pre { margin: 0; padding: 0.3rem 0.5rem; max-height: 60vh; overflow: auto; border-radius: 3px; background: var(--bg-tertiary);
    font-family: var(--font-mono); white-space: pre-wrap; overflow-wrap: anywhere; }
  .diff-add { color: var(--accent-green); background-color: color-mix(in srgb, var(--accent-green) 10%, transparent); }
  .diff-del { color: var(--accent-red); background-color: color-mix(in srgb, var(--accent-red) 10%, transparent); }
  .diff-ctx { color: var(--fg-muted); }
  button { padding: 0.1rem 0; border: none; background: transparent; color: var(--accent); font: inherit; cursor: pointer; }
  button:hover { text-decoration: underline; }
</style>

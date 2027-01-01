<!--
  A row's members for its info panel. A listing's file rows come without the ones no listing shows (`partial`), so they
  are asked for when the panel opens; until the answer, and if it fails, what the row has is shown.
-->
<script lang="ts">
  import { flushSync, type Snippet } from 'svelte';
  import type { ObjectData } from '$lib/types';
  import { rowDetails } from './grid-client';

  interface Props {
    obj: ObjectData;
    /** The session that produced the row. */
    sessionManagerId: string | undefined;
    children: Snippet<[Record<string, unknown>]>;
  }

  let { obj, sessionManagerId, children }: Props = $props();

  let whole = $state.raw<Record<string, unknown> | null>(null);
  let error = $state<string | null>(null);
  let attempt = $state(0);

  const rowId = $derived(obj.id);
  const path = $derived(obj.path);
  const partial = $derived(obj.partial === true);

  $effect(() => {
    void attempt;
    whole = null;
    error = null;
    if (!partial) return;
    const asked = new AbortController();
    void rowDetails(sessionManagerId, rowId, path, asked.signal).then((answer) => {
      if (asked.signal.aborted) return;
      if (answer.ok) whole = answer.value;
      else error = answer.error;
      flushSync();
    });
    return () => asked.abort();
  });
</script>

{@render children(whole ?? obj.properties ?? {})}
{#if error !== null}
  <div class="details-note" role="alert" data-testid="row-details-error">
    Some properties could not be read: {error}
    <button type="button" onclick={() => attempt++}>Retry</button>
  </div>
{:else if partial && !whole}
  <div class="details-note" role="status">Reading all properties…</div>
{/if}

<style>
  .details-note { margin-top: 4px; color: var(--fg-muted); }
  .details-note button {
    margin-left: 1ch;
    padding: 0 1ch;
    font: inherit;
    color: var(--fg-primary);
    background: none;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    cursor: pointer;
  }
</style>

<script lang="ts" generics="T">
  /** A part of a project's page: its name, a list that shows its first rows, and one quiet line where there is nothing or no source. */
  import type { Snippet } from 'svelte';
  import { count } from '$lib/utils/formats.svelte';
  import { least, notListed } from '$lib/utils/plan-words';
  import { shownOf } from '$lib/utils/plan-overview';

  interface Props {
    title: string;
    items: T[];
    keyOf: (item: T) => string | number;
    row: Snippet<[T]>;
    /** Said in place of the list. */
    none: string;
    /** Under the title: how old it is, or what it is. */
    note?: string | null;
    /** How many there are where not all were sent. */
    total?: number;
    /** There may be more than `total`. */
    atLeast?: boolean;
    most?: number;
    /** Also the name of this part for the next and previous section commands. */
    testId?: string;
  }
  let { title, items, keyOf, row, none, note = null, total = items.length, atLeast = false, most = 5, testId }: Props = $props();

  let all = $state(false);
  let list = $state<HTMLUListElement>();
  const rows = $derived(shownOf(items, all, most));

  function showAll() {
    const first = rows.shown.length;
    all = true;
    // The button is gone: the keyboard goes to the first row it brought.
    queueMicrotask(() => {
      const li = list?.children[first] as HTMLElement | undefined;
      (li?.querySelector<HTMLElement>('button') ?? li)?.focus();
    });
  }
</script>

<section tabindex="-1" aria-label={title} data-testid={testId} data-plan-section={testId}>
  <h3>{title}{#if total > 0}<span>{least(total, atLeast)}</span>{/if}</h3>
  {#if note}<p>{note}</p>{/if}
  {#if items.length > 0}
    <ul bind:this={list}>{#each rows.shown as i (keyOf(i))}<li tabindex="-1">{@render row(i)}</li>{/each}</ul>
    {#if rows.hidden.length > 0}<button type="button" class="plan-link" onclick={showAll}>Show {count(rows.hidden.length)} more</button>
    {:else if total > items.length}<p>{notListed(total - items.length, atLeast)}</p>
    {:else if atLeast}<p>There may be more: not all of them were read.</p>{/if}
  {:else}<p>{atLeast ? 'None among those that were read.' : none}</p>{/if}
</section>

<style>
  section { min-width: 0; }
  h3 { margin: 0 0 4px; font-size: 1em; font-weight: 650; }
  h3 span { margin-left: 8px; font-weight: 400; color: var(--text-muted); }
  p { margin: 0 0 5px; font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }
  ul { margin: 0; padding: 0; list-style: none; }
  li { padding: 5px 0; border-top: 1px solid var(--border); overflow-wrap: anywhere; line-height: 1.3; }
  li :global(small) { display: block; font-size: 0.86em; color: var(--text-muted); }
  section > button { font-size: 0.88em; }
</style>

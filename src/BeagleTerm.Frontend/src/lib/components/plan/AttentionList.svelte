<script lang="ts">
  /** Things that wait, as the daemon lists them: each with its project, how long it has waited, and one button to where it is dealt with. */
  import type { Snippet } from 'svelte';
  import { count } from '$lib/utils/formats.svelte';
  import { attentionAct, attentionId, attentionWords, isAway, shownOf } from '$lib/utils/plan-overview';
  import { notListed } from '$lib/utils/plan-words';
  import { tileState, type PlanAttentionItem, type PlanProject } from '$lib/utils/project-plan';
  import { planShell } from '$lib/stores/plan-shell';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import ProjectTile from './ProjectTile.svelte';

  interface Props {
    items: PlanAttentionItem[];
    now: number;
    /** They wait for the user, not for an agent. */
    forUser?: boolean;
    /** More hosts than one are connected, so a row says which. */
    manyHosts?: boolean;
    /** How many there are in all; the daemon lists the longest waiting. */
    total?: number;
    /** There may be more than `total`. */
    atLeast?: boolean;
    /** For the tiles' states. Without it the rows have no tile: they are all of one project. */
    projects?: PlanProject[];
    /** Under a row's words: what can be done about it in place. */
    under?: Snippet<[PlanAttentionItem]>;
    /** What can be done in place comes first, so the row's own button is not the filled one. */
    inPlace?: (item: PlanAttentionItem) => boolean;
    /** The question that `under` can answer, in full. The item was read by another ask and may still tell of the one before. */
    asksNow?: (item: PlanAttentionItem) => string | null;
  }
  let { items, now, forUser = false, manyHosts = false, total = items.length, atLeast = false, projects, under, inPlace, asksNow }: Props = $props();

  let all = $state(false);
  const rows = $derived(shownOf(items, all, 5));
  let refused = $state<Record<string, string>>({});
  let list: HTMLUListElement;

  /** The item is part of the planning pages, so its detail opens on one: this one where it lists the backlog, else its project's. */
  function openItem(i: PlanAttentionItem): string | null {
    const id = i.itemId!;
    if (backlogStore.host(i.hostKey) && !backlogStore.itemsOn(i.hostKey).some((x) => x.id === id)) return 'It is not in the backlog any more.';
    if (planView.page === 'days') planView.pick(id);
    else planView.open(i.projectKey === null ? 'days' : 'project', { projectKey: i.projectKey, pieceId: id });
    return null;
  }

  async function press(i: PlanAttentionItem) {
    const id = attentionId(i);
    const why = attentionAct(i).act === 'item' ? openItem(i) : await planShell.openAttention(i);
    refused = why ? { ...refused, [id]: why } : {};
  }

  /** The button that was pressed is gone: the keyboard goes to the first row it brought. */
  function showAll() {
    const first = rows.shown.length;
    all = true;
    queueMicrotask(() => list?.querySelectorAll<HTMLElement>('li')[first]?.querySelector('button')?.focus());
  }

  const stateOf = (i: PlanAttentionItem) => {
    if (forUser) return 'needs' as const;
    const p = projects?.find((x) => x.key === i.projectKey);
    return p ? tileState(p.counts, isAway(p)) : 'quiet' as const;
  };
</script>

<ul class="waits" bind:this={list}>
  {#each rows.shown as i (attentionId(i))}
    {@const w = attentionWords(i, now, manyHosts)}
    {@const asks = asksNow?.(i) ?? null}
    {@const title = asks ?? w.title}
    {@const a = attentionAct(i)}
    {@const why = refused[attentionId(i)]}
    <li class:user={forUser} class:tiled={!!projects} data-testid="plan-waits" data-process-id={i.owner?.processId}>
      {#if projects}<ProjectTile name={w.who} state={stateOf(i)} />{/if}
      <div class="tx">
        <div class="t" class:whole={asks !== null}>{#if projects}<b>{w.who}</b>{/if} <span>{title}</span></div>
        <div class="why">{w.why}</div>
        {@render under?.(i)}
        {#if why}<div class="refused" role="alert">{why}</div>{/if}
      </div>
      {#if a.act}<button type="button" class="plan-btn" class:primary={forUser && !inPlace?.(i)} aria-label={`${a.label}: ${w.who}, ${title}`} onclick={() => press(i)}>{a.label}</button>{/if}
    </li>
  {/each}
</ul>
{#if rows.hidden.length > 0}
  <button type="button" class="plan-link more" onclick={showAll}>Show {count(rows.hidden.length)} more</button>
{:else if total > items.length}
  <p class="cut">{notListed(total - items.length, atLeast)}</p>
{:else if atLeast}
  <p class="cut">There may be more: not every open pull request was read.</p>
{/if}

<style>
  .waits { margin: 0; padding: 0; list-style: none; }
  li {
    display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: center; gap: 2px 11px; margin-bottom: 4px; padding: 8px 10px;
    border-left: 3px solid var(--plan-trouble); border-radius: 0 6px 6px 0; background: var(--surface-raised);
  }
  li.tiled { grid-template-columns: auto minmax(0, 1fr) auto; }
  li.user { border-left-color: var(--plan-need); }
  .tx { min-width: 0; }
  .t { overflow-wrap: anywhere; display: -webkit-box; -webkit-box-orient: vertical; -webkit-line-clamp: 3; line-clamp: 3; overflow: hidden; }
  .t.whole { display: block; }
  .t b { margin-right: 0.35em; font-weight: 700; }
  .why { font-size: 0.88em; color: var(--text-muted); overflow-wrap: anywhere; }
  .refused { margin-top: 3px; font-size: 0.88em; color: var(--tx-trouble); }
  .more { margin: 2px 10px 6px; font-size: 0.9em; }
  .cut { margin: 2px 10px 6px; font-size: 0.86em; color: var(--text-muted); }

  @container plan-page (max-width: 53em) {
    li button { grid-column: 1; justify-self: start; margin-top: 5px; }
    li.tiled { grid-template-columns: auto minmax(0, 1fr); align-items: start; }
    li.tiled button { grid-column: 2; }
  }
</style>

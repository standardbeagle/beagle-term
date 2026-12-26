<script lang="ts">
  /** Add work, and the planning pages this build has, at the top of the Projects list. */
  import { addWork } from '$lib/stores/add-work.svelte';
  import { backlogStore } from '$lib/stores/backlog.svelte';
  import { countWords, workParts } from '$lib/utils/work-list';
  import { hasPlanPage, planView, type PlanPage } from '$lib/stores/plan-view.svelte';

  interface Props { onOpen?: () => void; onLeave?: () => void }
  let { onOpen, onLeave }: Props = $props();

  const ALL: ReadonlyArray<{ page: PlanPage; name: string; about: string; icon: string }> = [
    { page: 'overview', name: 'All projects', about: 'what is going on, what needs you', icon: 'M3 5h14M3 10h14M3 15h14' },
    { page: 'days', name: 'Next days', about: 'what goes first, what fits', icon: 'M3 5h7M7 10h7M11 15h6' }
  ];
  const pages = ALL.filter((p) => hasPlanPage(p.page));

  const waiting = $derived(countWords({ ...workParts(backlogStore.hosts, [], (h) => h), running: [] }));

  function open(page: PlanPage) {
    planView.open(page);
    onOpen?.();
  }

  function onKeydown(e: KeyboardEvent) {
    if (e.key !== 'Escape' || e.defaultPrevented) return;
    e.preventDefault();
    onLeave?.();
  }
</script>

<nav aria-label="Projects" data-testid="plan-nav">
  {#if backlogStore.hosts.length > 0}
    <button type="button" class="add" data-testid="rail-add-work" onclick={() => addWork.open()} onkeydown={onKeydown}>
      <svg viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" aria-hidden="true"><path d="M10 4v12M4 10h12" /></svg>
      <b>Add work</b>
    </button>
  {/if}
  {#each pages as p (p.page)}
    <button type="button" aria-current={planView.page === p.page ? 'page' : undefined} data-page={p.page} title={`${p.name}: ${p.about}`} onclick={() => open(p.page)} onkeydown={onKeydown}>
      <svg viewBox="0 0 20 20" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" aria-hidden="true"><path d={p.icon} /></svg>
      <b>{p.name}</b>
      <span>{p.page === 'days' && waiting ? waiting : p.about}</span>
    </button>
  {/each}
</nav>

<style>
  nav { display: grid; gap: 1px; padding: 4px 6px 6px; margin-bottom: 4px; border-bottom: 1px solid var(--border); }
  button {
    display: grid; grid-template-columns: calc(18 * var(--px)) minmax(0, 1fr); align-items: center; gap: 0 8px; min-height: 36px; padding: 5px 8px;
    border: 0; border-radius: 6px; background: none; color: var(--text-primary); font: inherit; font-size: var(--fs-meta); line-height: 1.3; text-align: left; cursor: pointer;
  }
  button:hover { background: var(--rail-hover); }
  button:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: -2px; }
  button[aria-current='page'] { background: var(--surface-selected); box-shadow: inset 3px 0 0 var(--accent); }
  .add { min-height: 32px; margin-bottom: 4px; border: 1px solid var(--border-strong); }
  .add svg { grid-row: auto; }
  /* The list's filter button lies over its top right corner (DesktopSidebar, .filter-pin): with the padding, 38px clear. */
  nav > button:first-child { margin-right: 32px; }
  svg { grid-row: 1 / 3; width: calc(18 * var(--px)); height: calc(18 * var(--px)); }
  b { font-weight: 600; }
  b, span { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
  span { color: var(--text-muted); }
  :global([data-input-mode='touch']) button { min-height: 46px; }
</style>

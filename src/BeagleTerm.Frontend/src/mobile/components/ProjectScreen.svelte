<script lang="ts">
  /**
   * One project on a phone, in a bottom sheet: its sections are tabs you swipe between (`SwipeTabs`) — its terminals,
   * its messages, and its summary.
   *
   * The summary (timing, counts, resources, test and build history, active features, prompts linked to output) is
   * the project view's data, built elsewhere (feat/project-view). This screen does not compute it: it renders the
   * `summary` snippet when a caller provides one, and says it is not available yet otherwise. Wiring it in is giving
   * this component that snippet.
   */
  import type { Snippet } from 'svelte';
  import type { MobileInboxStore } from '../mobile-inbox.svelte';
  import type { ProjectGroup } from '../terminals-model';
  import BottomSheet from './BottomSheet.svelte';
  import SwipeTabs from './SwipeTabs.svelte';
  import TerminalCard from './TerminalCard.svelte';
  import InboxItem from './InboxItem.svelte';

  interface Props {
    store: MobileInboxStore;
    group: ProjectGroup;
    onclose: () => void;
    /** The project's summary (the project view's API), when there is one to show. */
    summary?: Snippet<[ProjectGroup]>;
  }

  let { store, group, onclose, summary }: Props = $props();

  const TABS = [
    { id: 'terminals', label: 'Terminals' },
    { id: 'messages', label: 'Messages' },
    { id: 'summary', label: 'Summary' }
  ] as const;

  /** The group as the store now has it (a terminal that came or went since the sheet opened). */
  const live = $derived(
    store.terminals.find((h) => h.hostKey === group.hostKey)?.projects.find((g) => g.id === group.id) ?? group
  );
  const messages = $derived(group.key ? store.rowsForProject(group.key, group.hostKey) : []);
  let starting = $state(false);
  let error = $state<string | null>(null);

  async function newTerminal(): Promise<void> {
    if (!group.key || starting) return;
    starting = true;
    error = await store.newTerminal({ key: group.key, name: group.name, hostKey: group.hostKey, via: group.via });
    starting = false;
    if (!error) onclose();
  }
</script>

<BottomSheet title={group.name} {onclose} testid="mobile-project-screen">
  <SwipeTabs tabs={TABS} testid="mobile-project-tabs">
    {#snippet panel(id)}
      {#if id === 'terminals'}
        {#each live.cards as card (card.processId)}
          <TerminalCard {card} now={store.now} preview={store.preview(card.processId)}
            onopen={(pid) => { onclose(); store.open(pid); }} />
        {:else}
          <p class="muted">Nothing is running in this project.</p>
        {/each}
        {#if group.key}
          <button type="button" class="new" disabled={starting} onclick={() => void newTerminal()} data-testid="mobile-project-new-terminal">
            {starting ? 'Starting…' : 'New terminal here'}
          </button>
        {/if}
        {#if error}<p class="error" role="alert">{error}</p>{/if}
      {:else if id === 'messages'}
        {#each messages as row (row.key)}
          <InboxItem {store} {row} />
        {:else}
          <p class="muted">No messages from this project.</p>
        {/each}
      {:else if summary}
        {@render summary(live)}
      {:else}
        <p class="muted" data-testid="mobile-project-summary-pending">
          The project summary — time spent, builds and tests, active work — will show here once your computer’s
          BeagleTerm provides it.
        </p>
      {/if}
    {/snippet}
  </SwipeTabs>
</BottomSheet>

<style>
  .muted {
    color: var(--text-muted);
    text-align: center;
    margin-top: 24px;
  }

  .new {
    min-height: 52px;
    border-radius: 14px;
    border: 1px dashed var(--border);
    background: transparent;
    color: var(--text-primary);
    font: inherit;
    font-weight: 600;
  }

  .error {
    color: var(--intent-error);
    font-size: 14px;
  }
</style>

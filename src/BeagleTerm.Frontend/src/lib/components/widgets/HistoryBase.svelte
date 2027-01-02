<script lang="ts">
  /** What the commits are put on: where that is now, and a field for another branch, tag or commit. */
  import type { GitClient } from '$lib/stores/git';
  import { type HistoryPreview, inPlace } from './git-history';

  interface Props {
    preview: HistoryPreview | null;
    base: string;
    /** The base asked for last. Null = the host picks. */
    wanted: string | null;
    client: GitClient;
    connected: boolean;
    loading: boolean;
    /** The last edit is being worked out. */
    updating: boolean;
    /** The list is long enough to search. */
    canFind: boolean;
    onLoad: (onto: string | null) => void;
    onFind: () => void;
  }

  let { preview, base, wanted, client, connected, loading, updating, canFind, onLoad, onFind }: Props = $props();

  let typed = $state('');
  let branchNames = $state<string[]>([]);
  const listId = `history-bases-${crypto.randomUUID()}`;

  function submitBase(event: SubmitEvent): void {
    event.preventDefault();
    if (typed.trim()) onLoad(typed.trim());
  }

  async function loadBranchNames(): Promise<void> {
    if (branchNames.length || !connected) return;
    const outcome = await client.call<{ branches?: { name: string; isCurrent: boolean }[] }>('git:branches', { all: true });
    if (outcome.ok) branchNames = (outcome.value.branches ?? []).filter((b) => !b.isCurrent).map((b) => b.name);
  }
</script>

<form class="base" onsubmit={submitBase}>
  <span class="where">
    Put {#if preview?.branch}<code>{preview.branch}</code>{:else}my commits{/if} on
    {#if preview?.onto}{#if inPlace(preview)}{base}{:else}<code>{base}</code>{/if}{/if}
  </span>
  <input
    type="text"
    list={listId}
    bind:value={typed}
    placeholder="another branch, tag or commit"
    aria-label="Put my commits on another branch, tag or commit"
    disabled={!connected}
    onfocus={loadBranchNames}
  />
  <datalist id={listId}>{#each branchNames as name}<option value={name}></option>{/each}</datalist>
  <button type="submit" disabled={!connected || loading || !typed.trim()}>Preview</button>
  {#if preview?.draft && preview.mergeBase && !inPlace(preview) && preview.newOnBase > 0}
    <button
      type="button"
      disabled={!connected || loading}
      title="Edit your commits on the base they have now"
      onclick={() => { typed = ''; onLoad(preview.mergeBase); }}
    >Where it started</button>
  {/if}
  {#if wanted !== null}
    <button type="button" disabled={!connected || loading} onclick={() => { typed = ''; onLoad(null); }}>Main branch</button>
  {/if}
  {#if canFind}
    <button type="button" title="Find a commit (/)" onclick={() => onFind()}>Find</button>
  {/if}
  <span class="updating" aria-live="polite">{loading || updating ? 'Working it out…' : ''}</span>
</form>

<style>
  .base { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  input {
    flex: 0 1 220px;
    min-width: 0;
    background: var(--surface-base);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 2px 6px;
  }
  .base button {
    background: var(--surface-raised);
    color: var(--text-primary);
    border: 1px solid var(--border);
    border-radius: 4px;
    font: inherit;
    padding: 1px 8px;
    cursor: pointer;
  }
  button:disabled { opacity: 0.5; cursor: default; }
  button:focus-visible,
  input:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 1px; }
  .updating { color: var(--text-muted); }
</style>

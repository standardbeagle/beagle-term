<script lang="ts">
  /** The saved connections by kind, and the ways to get more of them. */
  import { sessionStore } from '$lib/stores/session.svelte';
  import type { ConnectionProfile, TransportKind } from '$lib/types';

  interface Props {
    kindLabels: Record<TransportKind, string>;
    selectedId: string | null;
    importing: boolean;
    importError: string | null;
    detectingWsl: boolean;
    onAdd: () => void;
    onImportSsh: () => void;
    onDetectWsl: () => void;
    onSelect: (id: string) => void;
  }

  let { kindLabels, selectedId, importing, importError, detectingWsl, onAdd, onImportSsh, onDetectWsl, onSelect }: Props = $props();

  /** Kinds listed in the sidebar — every kind a stored profile can have. */
  const kindOrder: TransportKind[] = ['ssh', 'mosh', 'wsl', 'psremote', 'docker'];

  const profilesByKind = $derived(() => {
    const result: { kind: TransportKind; label: string; profiles: ConnectionProfile[] }[] = [];
    const byKind = sessionStore.profilesByKind;
    for (const kind of kindOrder) {
      const profiles = byKind[kind];
      if (profiles && profiles.length > 0) {
        result.push({ kind: kind as TransportKind, label: kindLabels[kind as TransportKind] ?? kind, profiles });
      }
    }
    return result;
  });
</script>

<div class="profile-list-panel">
  <div class="profile-list-actions">
    <button type="button" class="action-btn" onclick={onAdd}>+ Add</button>
    <button type="button" class="action-btn" onclick={onImportSsh} disabled={importing}>
      {importing ? 'Importing...' : 'Import SSH'}
    </button>
  </div>
  <div class="detect-row">
    <button type="button" class="action-btn small" onclick={onDetectWsl} disabled={detectingWsl}>
      {detectingWsl ? '...' : 'Detect WSL'}
    </button>
  </div>
  {#if importError}
    <div class="test-result err import-error" role="alert">{importError}</div>
  {/if}

  <div class="profile-list">
    {#each profilesByKind() as group}
      <div class="list-section-header">{group.label}</div>
      {#each group.profiles as profile}
        <button
          type="button"
          class="profile-list-item"
          class:selected={selectedId === profile.id}
          title={profile.name}
          onclick={() => onSelect(profile.id)}
        >
          {#if profile.color}
            <span class="color-dot" style:background-color={profile.color}></span>
          {/if}
          <span class="profile-name">{profile.name}</span>
        </button>
      {/each}
    {/each}

    {#if sessionStore.profiles.length === 0}
      <div class="empty-hint">No profiles yet. Add one or import from SSH config.</div>
    {/if}
  </div>
</div>

<style>
  .profile-list-panel {
    width: 200px;
    flex-shrink: 0;
    border-right: 1px solid var(--border);
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }

  .profile-list-actions {
    display: flex;
    flex-wrap: wrap; /* at a larger text size the second button goes below, not past the edge */
    gap: 4px;
    padding: 8px;
    flex-shrink: 0;
  }

  .detect-row {
    display: flex;
    gap: 4px;
    padding: 0 8px 8px;
    flex-shrink: 0;
  }

  .profile-list {
    flex: 1;
    overflow-y: auto;
    padding-bottom: 8px;
  }

  .list-section-header {
    padding: 6px 10px 2px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.7);
    color: var(--text-muted);
    text-transform: uppercase;
    letter-spacing: 0.5px;
  }

  .profile-list-item {
    display: flex;
    align-items: center;
    gap: 6px;
    width: 100%;
    padding: 5px 10px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.8);
    text-align: left;
    cursor: pointer;
    white-space: nowrap;
    overflow: hidden;
  }

  .profile-list-item:hover {
    background: var(--surface-hover);
  }

  .profile-list-item.selected {
    background: var(--surface-selected);
    color: var(--accent);
  }

  .color-dot {
    width: 6px;
    height: 6px;
    border-radius: 50%;
    flex-shrink: 0;
  }

  .profile-name {
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .empty-hint {
    padding: 12px 10px;
    color: var(--text-muted);
    font-size: calc(var(--font-size, 13px) * 0.8);
    font-family: var(--font-mono, monospace);
    text-align: center;
  }

  /* As the form's buttons and results (ConnectionEditor.svelte). */
  .action-btn {
    padding: 5px 12px;
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.8);
    cursor: pointer;
    border: 1px solid var(--border);
    background-color: transparent;
    color: var(--text-primary);
    white-space: nowrap;
  }

  .action-btn:hover:not(:disabled) {
    background-color: var(--surface-hover);
  }

  .action-btn:disabled {
    opacity: 0.4;
    cursor: default;
  }

  .action-btn.small {
    padding: 3px 8px;
    font-size: calc(var(--font-size, 13px) * 0.7);
  }

  .test-result {
    margin-top: 12px;
    padding: 6px 10px;
    border-radius: 4px;
    font-family: var(--font-mono, monospace);
    font-size: calc(var(--font-size, 13px) * 0.85);
  }

  .test-result.err {
    background-color: color-mix(in srgb, var(--intent-error) 15%, var(--surface-base));
    color: var(--intent-error);
  }

  .test-result.import-error {
    margin: 0 8px 8px;
    flex-shrink: 0;
    overflow-wrap: anywhere;
  }

  @media (max-width: 620px) {
    .profile-list { flex: none; max-height: 30vh; }
    .profile-list-panel { flex: none; width: auto; border-right: none; border-bottom: 1px solid var(--border); }
  }
</style>

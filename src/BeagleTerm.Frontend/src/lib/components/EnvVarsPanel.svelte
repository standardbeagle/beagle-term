<script lang="ts">
  import { onMount } from 'svelte';
  import { send, on } from '$lib/stores/messages';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  interface EnvVar {
    name: string;
    value: string;
  }

  let variables = $state<EnvVar[]>([]);
  let loading = $state(true);
  let filter = $state('');
  let editingVar = $state<string | null>(null);
  let editValue = $state('');
  let newVarName = $state('');
  let newVarValue = $state('');
  let showNewForm = $state(false);

  const filteredVars = $derived(
    filter
      ? variables.filter(
          (v) =>
            v.name.toLowerCase().includes(filter.toLowerCase()) ||
            v.value.toLowerCase().includes(filter.toLowerCase())
        )
      : variables
  );

  onMount(() => {
    const unsubList = on<{ variables: EnvVar[] }>('env:list:result', (payload) => {
      variables = payload.variables;
      loading = false;
    });

    const unsubSet = on<{ name: string; value: string; success: boolean }>(
      'env:set:result',
      (payload) => {
        if (payload.success) {
          // Update local state
          const idx = variables.findIndex((v) => v.name === payload.name);
          if (idx >= 0) {
            variables[idx] = { name: payload.name, value: payload.value };
          } else {
            variables = [...variables, { name: payload.name, value: payload.value }].sort((a, b) =>
              a.name.localeCompare(b.name, undefined, { sensitivity: 'base' })
            );
          }
          editingVar = null;
          showNewForm = false;
          newVarName = '';
          newVarValue = '';
        }
      }
    );

    const unsubDelete = on<{ name: string; success: boolean }>('env:delete:result', (payload) => {
      if (payload.success) {
        variables = variables.filter((v) => v.name !== payload.name);
      }
    });

    // Request initial list
    send('env:list', {});

    return () => {
      unsubList();
      unsubSet();
      unsubDelete();
    };
  });

  function startEdit(v: EnvVar) {
    editingVar = v.name;
    editValue = v.value;
  }

  function saveEdit() {
    if (editingVar) {
      send('env:set', { name: editingVar, value: editValue });
    }
  }

  function cancelEdit() {
    editingVar = null;
    editValue = '';
  }

  function deleteVar(name: string) {
    if (confirm(`Delete environment variable "${name}"?`)) {
      send('env:delete', { name });
    }
  }

  function addNew() {
    if (newVarName.trim()) {
      send('env:set', { name: newVarName.trim(), value: newVarValue });
    }
  }

  function handleKeydown(e: KeyboardEvent) {
    if (e.key === 'Escape') {
      if (editingVar) {
        cancelEdit();
      } else if (showNewForm) {
        showNewForm = false;
      } else {
        onClose();
      }
    }
  }
</script>

<svelte:window onkeydown={handleKeydown} />

<div class="env-panel">
  <div class="header">
    <h3>Environment Variables</h3>
    <div class="header-actions">
      <button type="button" class="btn-icon" onclick={() => (showNewForm = !showNewForm)} title="Add variable">
        +
      </button>
      <button type="button" class="btn-icon" onclick={() => send('env:list', {})} title="Refresh">
        ↻
      </button>
      <button type="button" class="btn-icon close-btn" onclick={onClose} title="Close">
        ×
      </button>
    </div>
  </div>

  <div class="filter-row">
    <input
      type="text"
      bind:value={filter}
      placeholder="Filter variables..."
      class="filter-input"
    />
    <span class="count">{filteredVars.length} / {variables.length}</span>
  </div>

  {#if showNewForm}
    <div class="new-var-form">
      <input
        type="text"
        bind:value={newVarName}
        placeholder="Variable name"
        class="new-name-input"
      />
      <input
        type="text"
        bind:value={newVarValue}
        placeholder="Value"
        class="new-value-input"
      />
      <button type="button" class="btn-save" onclick={addNew} disabled={!newVarName.trim()}>
        Add
      </button>
      <button type="button" class="btn-cancel" onclick={() => (showNewForm = false)}>
        Cancel
      </button>
    </div>
  {/if}

  <div class="var-list">
    {#if loading}
      <div class="loading">Loading...</div>
    {:else if filteredVars.length === 0}
      <div class="empty">
        {filter ? 'No matching variables' : 'No environment variables'}
      </div>
    {:else}
      {#each filteredVars as v (v.name)}
        <div class="var-row" class:editing={editingVar === v.name}>
          <span class="var-name" title={v.name}>{v.name}</span>
          {#if editingVar === v.name}
            <input
              type="text"
              bind:value={editValue}
              class="edit-input"
              onkeydown={(e) => {
                if (e.key === 'Enter') saveEdit();
                if (e.key === 'Escape') cancelEdit();
              }}
            />
            <button type="button" class="btn-save" onclick={saveEdit}>Save</button>
            <button type="button" class="btn-cancel" onclick={cancelEdit}>Cancel</button>
          {:else}
            <span class="var-value" title={v.value}>{v.value}</span>
            <div class="row-actions">
              <button type="button" class="btn-icon" onclick={() => startEdit(v)} title="Edit">
                ✎
              </button>
              <button
                type="button"
                class="btn-icon btn-delete"
                onclick={() => deleteVar(v.name)}
                title="Delete"
              >
                ×
              </button>
            </div>
          {/if}
        </div>
      {/each}
    {/if}
  </div>
</div>

<style>
  .env-panel {
    display: flex;
    flex-direction: column;
    height: 100%;
    background: var(--bg-secondary);
    border-left: 1px solid var(--border-color);
    font-family: var(--font-mono);
    font-size: var(--font-size);
  }

  .header {
    display: flex;
    justify-content: space-between;
    align-items: center;
    padding: var(--spacing-sm) var(--spacing-md);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .header h3 {
    margin: 0;
    font-size: 1em;
    font-weight: 500;
    color: var(--fg-primary);
  }

  .header-actions {
    display: flex;
    gap: var(--spacing-xs);
  }

  .btn-icon {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 24px;
    height: 24px;
    padding: 0;
    background: transparent;
    border: 1px solid transparent;
    border-radius: 4px;
    color: var(--fg-secondary);
    font-size: 1.1em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .btn-icon:hover {
    background: var(--bg-hover);
    border-color: var(--border-color);
    color: var(--fg-primary);
  }

  .close-btn {
    font-size: 1.3em;
  }

  .filter-row {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-sm) var(--spacing-md);
    border-bottom: 1px solid var(--border-color);
  }

  .filter-input {
    flex: 1;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-family: inherit;
    font-size: inherit;
  }

  .filter-input:focus {
    outline: none;
    border-color: var(--accent-blue);
  }

  .count {
    color: var(--fg-muted);
    font-size: 0.85em;
    white-space: nowrap;
  }

  .new-var-form {
    display: flex;
    gap: var(--spacing-xs);
    padding: var(--spacing-sm) var(--spacing-md);
    background: var(--bg-tertiary);
    border-bottom: 1px solid var(--border-color);
  }

  .new-name-input,
  .new-value-input {
    flex: 1;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-primary);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-primary);
    font-family: inherit;
    font-size: inherit;
  }

  .new-name-input {
    max-width: 150px;
  }

  .new-name-input:focus,
  .new-value-input:focus {
    outline: none;
    border-color: var(--accent-blue);
  }

  .btn-save,
  .btn-cancel {
    padding: var(--spacing-xs) var(--spacing-sm);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    font-family: inherit;
    font-size: 0.9em;
    cursor: pointer;
    transition: all 0.15s;
  }

  .btn-save {
    background: var(--accent-green);
    border-color: var(--accent-green);
    color: var(--bg-primary);
  }

  .btn-save:hover:not(:disabled) {
    filter: brightness(1.1);
  }

  .btn-save:disabled {
    opacity: 0.5;
    cursor: not-allowed;
  }

  .btn-cancel {
    background: transparent;
    color: var(--fg-secondary);
  }

  .btn-cancel:hover {
    background: var(--bg-hover);
    color: var(--fg-primary);
  }

  .var-list {
    flex: 1;
    overflow-y: auto;
    padding: var(--spacing-xs) 0;
  }

  .loading,
  .empty {
    padding: var(--spacing-lg);
    text-align: center;
    color: var(--fg-muted);
  }

  .var-row {
    display: flex;
    align-items: center;
    gap: var(--spacing-sm);
    padding: var(--spacing-xs) var(--spacing-md);
    transition: background-color 0.1s;
  }

  .var-row:hover {
    background: var(--bg-hover);
  }

  .var-row.editing {
    background: var(--bg-tertiary);
  }

  .var-name {
    min-width: 120px;
    max-width: 200px;
    color: var(--accent-cyan);
    font-weight: 500;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .var-value {
    flex: 1;
    color: var(--fg-primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .edit-input {
    flex: 1;
    padding: var(--spacing-xs) var(--spacing-sm);
    background: var(--bg-primary);
    border: 1px solid var(--accent-blue);
    border-radius: 4px;
    color: var(--fg-primary);
    font-family: inherit;
    font-size: inherit;
  }

  .edit-input:focus {
    outline: none;
  }

  .row-actions {
    display: flex;
    gap: 2px;
    opacity: 0;
    transition: opacity 0.15s;
  }

  .var-row:hover .row-actions {
    opacity: 1;
  }

  .btn-delete:hover {
    color: var(--stderr);
  }
</style>

<script lang="ts">
  import { compareNames } from '$lib/utils/formats.svelte';
  import { shouldYieldToTerminal } from '$lib/utils/terminal-focus';
  import { onMount, untrack } from 'svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import { desktopStore } from '$lib/stores/desktop.svelte';

  interface Props {
    /**
     * The session manager whose environment this panel reads and edits. Omitted, it follows the
     * active desktop's foreground session — the same session the file tree and the Modules panel
     * follow. Every request names it: an unnamed `env:*` is answered by the LOCAL session, which
     * is how editing a variable on a WSL or SSH tab used to change the Windows host's instead.
     */
    sessionManagerId?: string;
    onClose: () => void;
  }

  let { sessionManagerId: explicitSessionManagerId, onClose }: Props = $props();

  const sessionManagerId = $derived.by(() => {
    if (explicitSessionManagerId) return explicitSessionManagerId;
    const desktop = desktopStore.activeDesktop;
    if (!desktop) return undefined;
    const fg = (desktop.foregroundProcessId
      ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId)
      : undefined) ?? desktop.processes[0];
    return fg?.sessionManagerId;
  });

  interface EnvVar {
    name: string;
    value: string;
  }

  let variables = $state<EnvVar[]>([]);
  let loading = $state(true);
  let errorMessage = $state<string | null>(null);
  let filter = $state('');
  let editingVar = $state<string | null>(null);
  let editValue = $state('');
  let newVarName = $state('');
  let newVarValue = $state('');
  let showNewForm = $state(false);

  let destroyed = false;
  const lifetime = new AbortController();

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
    return () => {
      destroyed = true;
      lifetime.abort();
    };
  });

  // The list belongs to one session: a foreground switch shows the new session's variables.
  $effect(() => {
    void sessionManagerId;
    untrack(() => {
      editingVar = null;
      showNewForm = false;
      void loadVariables();
    });
  });

  /** The ids every request carries: the panel's session, or none for the local one. */
  function target(owner: string | undefined): Record<string, string> {
    return owner ? { sessionManagerId: owner } : {};
  }

  /** True while a reply for `owner` is still about what the panel shows. */
  function stillOwnedBy(owner: string | undefined): boolean {
    return !destroyed && owner === sessionManagerId;
  }

  function report(what: string, error: { code: string; message: string }) {
    if (error.code !== 'aborted') errorMessage = `${what}: ${error.message}`;
  }

  async function loadVariables() {
    const owner = sessionManagerId;
    loading = true;
    errorMessage = null;
    const outcome = await tryRequest<{ variables: EnvVar[] }>('env:list', target(owner), {
      signal: lifetime.signal
    });
    if (!stillOwnedBy(owner)) return;
    loading = false;
    if (!outcome.ok) {
      variables = [];
      report('Failed to load environment variables', outcome.error);
      return;
    }
    variables = outcome.value.variables;
  }

  async function setVariable(name: string, value: string) {
    const owner = sessionManagerId;
    const outcome = await tryRequest<{ name: string; value: string; success: boolean }>(
      'env:set',
      { ...target(owner), name, value },
      { signal: lifetime.signal }
    );
    if (!stillOwnedBy(owner)) return;
    if (!outcome.ok) {
      report(`Failed to set ${name}`, outcome.error);
      return;
    }
    errorMessage = null;
    const result = outcome.value;
    const idx = variables.findIndex((v) => v.name === result.name);
    if (idx >= 0) {
      variables[idx] = { name: result.name, value: result.value };
    } else {
      variables = [...variables, { name: result.name, value: result.value }].sort((a, b) =>
        compareNames(a.name, b.name)
      );
    }
    editingVar = null;
    showNewForm = false;
    newVarName = '';
    newVarValue = '';
  }

  async function deleteVariable(name: string) {
    const owner = sessionManagerId;
    const outcome = await tryRequest<{ name: string; success: boolean }>(
      'env:delete',
      { ...target(owner), name },
      { signal: lifetime.signal }
    );
    if (!stillOwnedBy(owner)) return;
    if (!outcome.ok) {
      report(`Failed to delete ${name}`, outcome.error);
      return;
    }
    errorMessage = null;
    variables = variables.filter((v) => v.name !== outcome.value.name);
  }

  function startEdit(v: EnvVar) {
    editingVar = v.name;
    editValue = v.value;
  }

  function saveEdit() {
    if (editingVar) {
      void setVariable(editingVar, editValue);
    }
  }

  function cancelEdit() {
    editingVar = null;
    editValue = '';
  }

  function deleteVar(name: string) {
    if (confirm(`Delete environment variable "${name}"?`)) {
      void deleteVariable(name);
    }
  }

  function addNew() {
    if (newVarName.trim()) {
      void setVariable(newVarName.trim(), newVarValue);
    }
  }

  function handleKeydown(e: KeyboardEvent) {
    // A side panel sits beside a live terminal that can keep focus; Escape typed there is the
    // program's (vim, Claude Code), not a request to close this panel.
    if (shouldYieldToTerminal(e)) return;
    // Escape that the command bar used (a typed line, its error) is used up: one press does one thing.
    if (e.key === 'Escape' && !e.defaultPrevented) {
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
      <button type="button" class="btn-icon" onclick={() => void loadVariables()} title="Refresh">
        ↻
      </button>
      <button data-panel-close type="button" class="btn-icon close-btn" onclick={onClose} title="Close">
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
    {#if errorMessage}
      <div class="error" role="alert">{errorMessage}</div>
    {/if}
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
  .error {
    padding: 8px 12px;
    color: var(--intent-error, #f87171);
  }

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
    /* The accent alone is 3:1 on the light panel, too faint for text. */
    color: color-mix(in srgb, var(--accent-cyan) 60%, var(--text-primary));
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

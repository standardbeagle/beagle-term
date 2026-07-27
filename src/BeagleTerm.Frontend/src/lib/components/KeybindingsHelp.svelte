<script lang="ts">
  import { onMount } from 'svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  const tier1 = keybindingsStore.getBindingsByTier(1);
  const tier2 = keybindingsStore.getBindingsByTier(2);
  const tier3 = keybindingsStore.getBindingsByTier(3);
  const treeBindings = keybindingsStore.getTreeBindings();

  onMount(() => {
    function dismiss(event: KeyboardEvent | MouseEvent) {
      event.preventDefault();
      event.stopPropagation();
      onClose();
    }
    // Dismiss on any key or click (capture phase to beat xterm)
    window.addEventListener('keydown', dismiss, { capture: true, once: true });
    window.addEventListener('click', dismiss, { capture: true, once: true });
    return () => {
      window.removeEventListener('keydown', dismiss, { capture: true });
      window.removeEventListener('click', dismiss, { capture: true });
    };
  });
</script>

<div class="overlay">
  <div class="help-card">
    <h2>Keybindings</h2>

    <h3 class="tier-header">Desktop Management <span class="modifier-badge">Ctrl</span></h3>
    <table>
      <thead><tr><th>Keys</th><th>Action</th></tr></thead>
      <tbody>
        {#each tier1 as binding}
          <tr>
            <td class="key-cell"><kbd>{binding.keys}</kbd></td>
            <td>{binding.description}</td>
          </tr>
        {/each}
      </tbody>
    </table>

    <h3 class="tier-header">Process Management <span class="modifier-badge">Shift+Alt</span></h3>
    <table>
      <thead><tr><th>Keys</th><th>Action</th></tr></thead>
      <tbody>
        {#each tier2 as binding}
          <tr>
            <td class="key-cell"><kbd>{binding.keys}</kbd></td>
            <td>{binding.description}</td>
          </tr>
        {/each}
      </tbody>
    </table>

    <h3 class="tier-header">Advanced <span class="modifier-badge">Ctrl+Alt</span></h3>
    <table>
      <thead><tr><th>Keys</th><th>Action</th></tr></thead>
      <tbody>
        {#each tier3 as binding}
          <tr>
            <td class="key-cell"><kbd>{binding.keys}</kbd></td>
            <td>{binding.description}</td>
          </tr>
        {/each}
      </tbody>
    </table>

    <h3 class="tier-header">Directory Tree / Object Navigator <span class="modifier-badge">when focused</span></h3>
    <table>
      <thead><tr><th>Keys</th><th>Action</th></tr></thead>
      <tbody>
        {#each treeBindings as binding}
          <tr>
            <td class="key-cell"><kbd>{binding.keys}</kbd></td>
            <td>{binding.description}</td>
          </tr>
        {/each}
      </tbody>
    </table>

    <p class="dismiss-hint">Press any key or click to dismiss</p>
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 1000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .help-card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 520px;
    width: 90%;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    max-height: 80vh;
    overflow-y: auto;
  }

  h2 {
    margin: 0 0 16px 0;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .tier-header {
    margin: 16px 0 8px 0;
    font-size: 0.9em;
    font-weight: 600;
    color: var(--text-primary);
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .tier-header:first-of-type {
    margin-top: 0;
  }

  .modifier-badge {
    font-family: var(--font-mono, monospace);
    font-size: 0.8em;
    padding: 2px 6px;
    border-radius: 3px;
    background-color: var(--accent);
    color: var(--text-on-accent);
    font-weight: 500;
  }

  table {
    width: 100%;
    border-collapse: collapse;
  }

  thead th {
    text-align: left;
    font-size: 0.8em;
    font-weight: 500;
    color: var(--text-subtle);
    padding: 4px 8px 8px;
    border-bottom: 1px solid var(--border);
  }

  tbody td {
    padding: 6px 8px;
    font-size: 0.9em;
    color: var(--text-primary);
  }

  .key-cell {
    white-space: nowrap;
    width: 140px;
  }

  kbd {
    display: inline-block;
    padding: 2px 6px;
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
    border: 1px solid var(--border);
    border-radius: 3px;
    background-color: var(--surface-raised);
    color: var(--text-primary);
    min-width: 18px;
    text-align: center;
  }

  .dismiss-hint {
    margin: 16px 0 0;
    font-size: 0.8em;
    color: var(--text-subtle);
    text-align: center;
  }
</style>

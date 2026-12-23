<script lang="ts">
  import { PANEL_BINDINGS } from '$lib/utils/panel-keys';
  import { onMount } from 'svelte';
  import { keybindingsStore, type KeyBinding } from '$lib/stores/keybindings.svelte';
  import { leaderStore } from '$lib/stores/leader.svelte';
  import { sheetSections } from '$lib/leader/sheet';

  interface Props {
    onClose: () => void;
    /** Open filtered. */
    initialQuery?: string;
  }

  let { onClose, initialQuery = '' }: Props = $props();

  interface Section {
    title: string;
    badge: string;
    bindings: KeyBinding<string>[];
  }

  const sections: Section[] = [
    // The leader's tree, from the layout the menu draws, so these are the user's own keys.
    ...sheetSections(leaderStore.layout, (code) => leaderStore.keyLabel(code)).map((s) => ({
      title: s.title === 'One key' ? 'Leader' : `Leader: ${s.title.split('+')[1]}`,
      badge: `${leaderStore.label} then`,
      bindings: s.rows.map((r) => ({ keys: r.keys, action: r.id, description: r.label, context: 'global' as const }))
    })),
    { title: 'Command line', badge: 'while typing', bindings: keybindingsStore.getCommandBindings() },
    { title: 'Browsing history', badge: 'Alt+Up to enter', bindings: keybindingsStore.getBlockBindings() },
    { title: 'Desktop Management', badge: 'Ctrl', bindings: keybindingsStore.getBindingsByTier(1) },
    { title: 'Process Management', badge: 'Shift+Alt', bindings: keybindingsStore.getBindingsByTier(2) },
    { title: 'Advanced', badge: 'Ctrl+Alt', bindings: keybindingsStore.getBindingsByTier(3) },
    { title: 'General', badge: '', bindings: keybindingsStore.getBindingsByTier(4) },
    { title: 'Directory Tree / Object Navigator', badge: 'when focused', bindings: keybindingsStore.getTreeBindings() },
    { title: 'Rail', badge: 'Ctrl+Shift+B to enter', bindings: keybindingsStore.getRailBindings() },
    { title: 'Dock', badge: 'Ctrl+Shift+F to enter', bindings: keybindingsStore.getDockBindings() },
    { title: 'Git panel', badge: 'when focused', bindings: keybindingsStore.getGitBindings() },
    {
      title: 'Questions and notices',
      badge: 'Ctrl+Alt+Q to enter',
      bindings: PANEL_BINDINGS.map((b) => ({ ...b, action: b.keys, context: 'global' as const }))
    },
  ];

  // svelte-ignore state_referenced_locally
  let query = $state(initialQuery);
  let filterEl: HTMLInputElement | undefined = $state();

  const visible = $derived.by(() => {
    const q = query.trim().toLowerCase();
    if (!q) return sections;
    return sections
      .map((sec) => ({
        ...sec,
        bindings: sec.bindings.filter(
          (b) => b.keys.toLowerCase().includes(q) || b.description.toLowerCase().includes(q)
            || sec.title.toLowerCase().includes(q),
        ),
      }))
      .filter((sec) => sec.bindings.length > 0);
  });

  onMount(() => {
    filterEl?.focus();
    // Capture phase so the terminal underneath never sees keys meant for the help.
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape' || event.key === 'F1') {
        event.preventDefault();
        event.stopPropagation();
        onClose();
      }
    }
    window.addEventListener('keydown', onKey, { capture: true });
    return () => window.removeEventListener('keydown', onKey, { capture: true });
  });
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="overlay" onclick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
  <div class="help-card" role="dialog" aria-modal="true" aria-label="Keyboard help">
    <h2>Keyboard help</h2>
    <input
      bind:this={filterEl}
      bind:value={query}
      class="filter"
      type="search"
      placeholder="Filter by key or action…"
      spellcheck="false"
      autocomplete="off"
    />

    {#each visible as sec (sec.title)}
      <h3 class="tier-header">
        {sec.title}
        {#if sec.badge}<span class="modifier-badge">{sec.badge}</span>{/if}
      </h3>
      <table>
        <tbody>
          {#each sec.bindings as binding}
            <tr>
              <td class="key-cell"><kbd>{binding.keys}</kbd></td>
              <td>{binding.description}</td>
            </tr>
          {/each}
        </tbody>
      </table>
    {:else}
      <p class="empty">Nothing matches “{query}”.</p>
    {/each}

    <p class="dismiss-hint">Esc or F1 to close · type to filter</p>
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

  .filter {
    width: 100%;
    box-sizing: border-box;
    margin: 0 0 12px;
    padding: 6px 10px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--surface-raised);
    color: var(--text-primary);
    font: inherit;
  }

  .filter:focus {
    outline: 2px solid var(--accent);
    outline-offset: -1px;
  }

  .empty {
    color: var(--text-subtle);
    text-align: center;
    margin: 24px 0;
  }

  .dismiss-hint {
    margin: 16px 0 0;
    font-size: 0.8em;
    color: var(--text-subtle);
    text-align: center;
  }
</style>

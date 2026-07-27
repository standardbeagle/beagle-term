<script lang="ts">
  import { onMount } from 'svelte';
  import { settingsStore, type InputPosition, type PsbashrcMode } from '$lib/stores/settings.svelte';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  // Category nav — grows over time toward a Windows-Terminal-sized surface.
  // Add a category only once it has real settings to show; a visible-but-empty
  // "Coming soon" pane is the first impression of this screen.
  type Category = { id: string; label: string; icon: string };
  const categories: Category[] = [
    { id: 'general', label: 'General', icon: '⚙' },
    { id: 'shell', label: 'Shell', icon: '⌫' },
  ];
  let active = $state('general');

  onMount(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        onClose();
      }
    }
    // Capture phase so xterm/global handlers don't swallow Escape first.
    window.addEventListener('keydown', onKey, { capture: true });
    return () => window.removeEventListener('keydown', onKey, { capture: true });
  });

  function setInputPosition(value: InputPosition) {
    settingsStore.setInputPosition(value);
  }
  function setPsbashrcMode(value: PsbashrcMode) {
    settingsStore.setPsbashrcMode(value);
  }
</script>

<!-- svelte-ignore a11y_click_events_have_key_events -->
<!-- svelte-ignore a11y_no_static_element_interactions -->
<div class="overlay" onclick={(e) => { if (e.target === e.currentTarget) onClose(); }}>
  <div class="settings-card">
    <nav class="nav">
      <div class="nav-title">Settings</div>
      {#each categories as cat (cat.id)}
        <button
          type="button"
          class="nav-item"
          class:active={active === cat.id}
          onclick={() => (active = cat.id)}
        >
          <span class="nav-icon">{cat.icon}</span>
          <span>{cat.label}</span>
        </button>
      {/each}
    </nav>

    <div class="content">
      <header class="content-header">
        <h2>{categories.find((c) => c.id === active)?.label}</h2>
        <button type="button" class="close-btn" onclick={onClose} title="Close (Esc)">&#x2715;</button>
      </header>

      <div class="content-body">
        {#if active === 'general'}
          <section class="field">
            <div class="field-label">Command input position</div>
            <div class="field-desc">Place the input field at the top or the bottom of the terminal.</div>
            <div class="segmented">
              <button
                type="button"
                class:selected={settingsStore.inputPosition === 'top'}
                onclick={() => setInputPosition('top')}
              >Top</button>
              <button
                type="button"
                class:selected={settingsStore.inputPosition === 'bottom'}
                onclick={() => setInputPosition('bottom')}
              >Bottom</button>
            </div>
          </section>
        {:else if active === 'shell'}
          <section class="field">
            <div class="field-label">Default <code>.psbashrc</code></div>
            <div class="field-desc">
              When you open a session on a machine that has no <code>~/.psbashrc</code>, apply a
              default instead. A machine's own <code>~/.psbashrc</code> always takes precedence.
            </div>
            <div class="radio-group">
              <label class="radio">
                <input
                  type="radio"
                  name="psbashrc-mode"
                  checked={settingsStore.psbashrcMode === 'none'}
                  onchange={() => setPsbashrcMode('none')}
                />
                <span>None — only use the target machine's own file</span>
              </label>
              <label class="radio">
                <input
                  type="radio"
                  name="psbashrc-mode"
                  checked={settingsStore.psbashrcMode === 'home'}
                  onchange={() => setPsbashrcMode('home')}
                />
                <span class="radio-text">
                  <span>Use my <code>~/.psbashrc</code> from this machine</span>
                  <span class="radio-hint">
                    May include machine-specific settings (hardcoded paths, version-manager shims)
                    that won't apply on another host. Prefer a curated file for a portable default.
                  </span>
                </span>
              </label>
              <label class="radio">
                <input
                  type="radio"
                  name="psbashrc-mode"
                  checked={settingsStore.psbashrcMode === 'path'}
                  onchange={() => setPsbashrcMode('path')}
                />
                <span>Use a specific file&hellip;</span>
              </label>
            </div>
            {#if settingsStore.psbashrcMode === 'path'}
              <input
                type="text"
                class="path-input"
                placeholder="C:\path\to\default.psbashrc"
                value={settingsStore.psbashrcPath}
                oninput={(e) => settingsStore.setPsbashrcPath((e.target as HTMLInputElement).value)}
              />
            {/if}
          </section>
        {/if}
      </div>
    </div>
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

  .settings-card {
    display: flex;
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    box-shadow: 0 8px 32px var(--scrim-overlay);
    width: min(820px, 92vw);
    height: min(560px, 86vh);
    overflow: hidden;
  }

  .nav {
    flex: 0 0 200px;
    display: flex;
    flex-direction: column;
    gap: 2px;
    padding: 16px 10px;
    background-color: var(--surface-base);
    border-right: 1px solid var(--border);
    overflow-y: auto;
  }

  .nav-title {
    font-size: 0.75em;
    font-weight: 600;
    text-transform: uppercase;
    letter-spacing: 0.05em;
    color: var(--text-subtle);
    padding: 0 8px 8px;
  }

  .nav-item {
    display: flex;
    align-items: center;
    gap: 10px;
    padding: 8px 10px;
    background: transparent;
    border: none;
    border-radius: 5px;
    color: var(--text-primary);
    font-size: 0.9em;
    text-align: left;
    cursor: pointer;
  }

  .nav-item:hover {
    background-color: var(--bg-hover);
  }

  .nav-item.active {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }

  .nav-icon {
    width: 18px;
    text-align: center;
    opacity: 0.9;
  }

  .content {
    flex: 1;
    display: flex;
    flex-direction: column;
    min-width: 0;
  }

  .content-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 16px 20px;
    border-bottom: 1px solid var(--border);
  }

  .content-header h2 {
    margin: 0;
    font-size: 1.05em;
    font-weight: 600;
    color: var(--text-primary);
  }

  .close-btn {
    background: transparent;
    border: none;
    color: var(--text-subtle);
    font-size: 1.1em;
    cursor: pointer;
    line-height: 1;
    padding: 4px 6px;
    border-radius: 4px;
  }

  .close-btn:hover {
    background-color: var(--bg-hover);
    color: var(--text-primary);
  }

  .content-body {
    flex: 1;
    overflow-y: auto;
    padding: 20px;
  }

  .field {
    margin-bottom: 28px;
  }

  .field-label {
    font-size: 0.95em;
    font-weight: 600;
    color: var(--text-primary);
    margin-bottom: 4px;
  }

  .field-desc {
    font-size: 0.85em;
    color: var(--text-subtle);
    margin-bottom: 12px;
    line-height: 1.4;
  }

  code {
    font-family: var(--font-mono, monospace);
    font-size: 0.9em;
    background-color: var(--surface-base);
    padding: 1px 4px;
    border-radius: 3px;
  }

  .segmented {
    display: inline-flex;
    border: 1px solid var(--border);
    border-radius: 6px;
    overflow: hidden;
  }

  .segmented button {
    padding: 6px 18px;
    background: transparent;
    border: none;
    color: var(--text-primary);
    font-size: 0.9em;
    cursor: pointer;
  }

  .segmented button + button {
    border-left: 1px solid var(--border);
  }

  .segmented button:hover {
    background-color: var(--bg-hover);
  }

  .segmented button.selected {
    background-color: var(--accent);
    color: var(--text-on-accent);
  }

  .radio-group {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .radio {
    display: flex;
    align-items: flex-start;
    gap: 10px;
    font-size: 0.9em;
    color: var(--text-primary);
    cursor: pointer;
  }

  .radio input {
    accent-color: var(--accent);
    margin-top: 2px;
    flex-shrink: 0;
  }

  .radio-text {
    display: flex;
    flex-direction: column;
    gap: 3px;
  }

  .radio-hint {
    font-size: 0.82em;
    color: var(--text-subtle);
    line-height: 1.4;
  }

  .path-input {
    margin-top: 14px;
    width: 100%;
    box-sizing: border-box;
    padding: 8px 10px;
    background-color: var(--surface-base);
    border: 1px solid var(--border);
    border-radius: 5px;
    color: var(--text-primary);
    font-family: var(--font-mono, monospace);
    font-size: 0.85em;
  }

  .path-input:focus {
    outline: none;
    border-color: var(--accent);
  }
</style>

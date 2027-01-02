<script lang="ts">
  /**
   * The Settings screen: a category list and the page for the chosen category. Every page is
   * built from the settings kit (`settings/kit/`, docs/design/settings/UX.md): scalar settings
   * apply as you change them and carry a reset-to-default; lists of things use the collection
   * editor. This file only frames the pages and guards unsaved item edits.
   */
  import { secretConsentStore } from '$lib/stores/secret-consent.svelte';
  import { onMount, tick, untrack } from 'svelte';
  import { settingsDialog, type SettingsCategory } from '$lib/stores/settings-dialog.svelte';
  import { unsaved } from './settings/kit/unsaved.svelte';
  import './settings/kit/settings-kit.css';
  import GeneralSettings from './settings/GeneralSettings.svelte';
  import AppearanceSettings from './settings/AppearanceSettings.svelte';
  import PrivacySettings from './settings/PrivacySettings.svelte';
  import SecretsSettings from './settings/SecretsSettings.svelte';
  import ClaudeAccountsSettings from './settings/ClaudeAccountsSettings.svelte';
  import RemoteAccessSettings from './settings/RemoteAccessSettings.svelte';
  import ShellSettings from './settings/ShellSettings.svelte';
  import PreferenceList from './settings/PreferenceList.svelte';
  import ObjectStyleSettings from './settings/ObjectStyleSettings.svelte';
  import ProofSettings from './settings/ProofSettings.svelte';
  import AddonsSettings from './settings/AddonsSettings.svelte';

  interface Props {
    onClose: () => void;
  }

  let { onClose }: Props = $props();

  // Add a category only once it has real settings to show; a visible-but-empty "Coming soon"
  // pane is the first impression of this screen.
  type Category = { id: SettingsCategory; label: string; icon: string };
  const categories: Category[] = [
    { id: 'general', label: 'General', icon: '⚙' },
    { id: 'appearance', label: 'Appearance', icon: '◐' },
    { id: 'privacy', label: 'Privacy', icon: '⛨' },
    // Keys entered once and lent to every host (docs/design/secrets/SPEC.md §8.1).
    { id: 'secrets', label: 'Secrets', icon: '⚿' },
    // Which browser profile each Claude account is signed in to, and when to offer the next one (docs/features/claude-accounts.md).
    { id: 'claude', label: 'Claude accounts', icon: '✳' },
    // What agents hand in with finished work, and how much of it is kept (docs/features/proof.md).
    { id: 'proof', label: 'Finished work', icon: '✓' },
    // A phone on your tailnet, paired by QR (docs/design/web-client/W3-contract.md §4).
    { id: 'remote', label: 'Remote access', icon: '⇄' },
    { id: 'shell', label: 'Shell', icon: '⌫' },
    // Grid / Styled / Text, and the Strata stylesheet styled results are drawn with.
    { id: 'objects', label: 'Object styles', icon: '▤' },
    // Everything hooked up to BeagleTerm, whatever kind it is (docs/features/addons.md, "One page").
    { id: 'addons', label: 'Add-ons', icon: '⊕' },
    // Every setting a command or widget contributes (`contributePreference`), searchable.
    { id: 'commands', label: 'Commands & widgets', icon: '⧉' },
  ];

  let active = $state<SettingsCategory>('general');
  let navEl: HTMLElement | undefined = $state();
  let bodyEl: HTMLElement | undefined = $state();
  /** Search over contributed settings; pre-filled when a widget opens Settings at its own. */
  let prefQuery = $state('');
  /** Leaving (closing, switching page) while an item editor holds changes: what to do on "Discard". */
  let pendingLeave = $state<null | { label: string; then: () => void }>(null);

  /** Run `then` now, or once the user agrees to drop an open editor's changes. */
  function leave(then: () => void) {
    const label = unsaved.pending;
    if (!label) return then();
    pendingLeave = { label, then };
    void tick().then(() => bodyEl?.parentElement?.querySelector<HTMLElement>('.leave-bar .sk-keep')?.focus());
  }

  function discardAndLeave() {
    const next = pendingLeave?.then;
    pendingLeave = null;
    unsaved.discardAll();
    next?.();
  }

  function requestClose() {
    leave(onClose);
  }

  function select(id: SettingsCategory) {
    if (id === active) return;
    leave(() => {
      active = id;
      bodyEl?.scrollTo?.({ top: 0 });
    });
  }

  // Apply each open request — including one made while the screen is already up (a widget's ⚙
  // pressed with Settings open): the request counter is the only dependency.
  $effect.pre(() => {
    void settingsDialog.request;
    untrack(() => {
      if (settingsDialog.category) active = settingsDialog.category;
      if (settingsDialog.query !== undefined) prefQuery = settingsDialog.query;
    });
    if (settingsDialog.query !== undefined) {
      void tick().then(() => bodyEl?.querySelector<HTMLInputElement>('.pref-search')?.focus());
    }
  });

  // Up/Down (and Home/End) move between categories, as in a native settings list; Left/Right as well, for the narrow
  // layout, where the list is a row along the top.
  function onNavKey(event: KeyboardEvent) {
    if (!['ArrowDown', 'ArrowUp', 'ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(event.key)) return;
    event.preventDefault();
    const ids = categories.map((c) => c.id);
    const at = ids.indexOf(active);
    const next =
      event.key === 'ArrowDown' || event.key === 'ArrowRight' ? Math.min(at + 1, ids.length - 1)
      : event.key === 'ArrowUp' || event.key === 'ArrowLeft' ? Math.max(at - 1, 0)
      : event.key === 'Home' ? 0
      : ids.length - 1;
    if (next === at) return;
    select(ids[next]);
    // Unsaved changes: the question has the focus, not the category that was not opened.
    if (pendingLeave) return;
    void tick().then(() => navEl?.querySelectorAll<HTMLButtonElement>('.nav-item')[ids.indexOf(active)]?.focus());
  }

  onMount(() => {
    function onKey(event: KeyboardEvent) {
      if (event.key !== 'Escape') return;
      // A secret question lies above Settings ("Answer now" brings it): Escape is its "Not now".
      if (secretConsentStore.current) return;
      // An open item editor or delete confirmation answers Escape itself (cancel / keep), and
      // asks before dropping typed changes; Settings must not close out from under it.
      const target = event.target as Element | null;
      if (target?.closest?.('[data-sk-editor], [data-sk-confirm]')) return;
      event.preventDefault();
      event.stopPropagation();
      if (pendingLeave) pendingLeave = null;
      else requestClose();
    }
    // Capture phase so xterm/global handlers don't swallow Escape first. A modal holds the keyboard
    // itself: without taking focus, a terminal that had it kept it, and every key the user typed
    // "into Settings" went to the program behind the overlay (terminal-focus.ts).
    window.addEventListener('keydown', onKey, { capture: true });
    (navEl?.querySelector<HTMLButtonElement>('.nav-item.active') ?? navEl?.querySelector<HTMLButtonElement>('.nav-item'))?.focus();
    return () => window.removeEventListener('keydown', onKey, { capture: true });
  });
</script>

<!-- No dismiss on a backdrop click: Settings holds item editors with typed input, and a click that
     lands outside the card (a stray click, or a text selection dragged past its edge) must not close
     them. Close is the × button or Escape, both guarded by `leave`. -->
<div class="overlay">
  <div class="settings-card" role="dialog" aria-modal="true" aria-labelledby="settings-title">
    <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
    <nav class="nav" aria-label="Settings categories" bind:this={navEl} onkeydown={onNavKey}>
      <div class="nav-title" id="settings-title">Settings</div>
      {#each categories as cat (cat.id)}
        <button
          type="button"
          class="nav-item"
          class:active={active === cat.id}
          aria-current={active === cat.id ? 'page' : undefined}
          tabindex={active === cat.id ? 0 : -1}
          onclick={() => select(cat.id)}
        >
          <span class="nav-icon" aria-hidden="true">{cat.icon}</span>
          <span>{cat.label}</span>
        </button>
      {/each}
    </nav>

    <div class="content">
      <header class="content-header">
        <h2>{categories.find((c) => c.id === active)?.label}</h2>
        <button data-panel-close type="button" class="close-btn" onclick={requestClose} aria-label="Close settings" title="Close (Esc)">&#x2715;</button>
      </header>

      {#if pendingLeave}
        <div class="leave-bar" role="alertdialog" aria-label="Unsaved changes">
          <span>You have unsaved changes to <strong>{pendingLeave.label}</strong>.</span>
          <span class="spacer"></span>
          <button type="button" class="sk-btn sk-keep" onclick={() => (pendingLeave = null)}>Keep editing</button>
          <button type="button" class="sk-btn sk-btn-danger" onclick={discardAndLeave}>Discard changes</button>
        </div>
      {/if}

      <div class="content-body" bind:this={bodyEl}>
        {#if active === 'general'}
          <GeneralSettings {onClose} />
        {:else if active === 'appearance'}
          <AppearanceSettings />
        {:else if active === 'privacy'}
          <PrivacySettings />
        {:else if active === 'secrets'}
          <SecretsSettings />
        {:else if active === 'claude'}
          <ClaudeAccountsSettings />
        {:else if active === 'proof'}
          <ProofSettings />
        {:else if active === 'remote'}
          <RemoteAccessSettings />
        {:else if active === 'shell'}
          <ShellSettings />
        {:else if active === 'objects'}
          <ObjectStyleSettings />
        {:else if active === 'addons'}
          <AddonsSettings />
        {:else if active === 'commands'}
          <PreferenceList bind:query={prefQuery} />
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
    width: min(920px, 94vw);
    height: min(640px, 88vh);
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
  .nav-item:hover { background-color: var(--bg-hover); }
  .nav-item:focus-visible { outline: 2px solid var(--accent); outline-offset: -2px; }
  .nav-item.active { background-color: var(--accent); color: var(--text-on-accent); }
  .nav-icon { width: 18px; text-align: center; opacity: 0.9; }

  .content { flex: 1; display: flex; flex-direction: column; min-width: 0; }

  .content-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    padding: 14px 20px;
    border-bottom: 1px solid var(--border);
  }
  .content-header h2 { margin: 0; font-size: 1.05em; font-weight: 600; color: var(--text-primary); }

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
  .close-btn:hover { background-color: var(--bg-hover); color: var(--text-primary); }
  .close-btn:focus-visible { outline: 2px solid var(--accent); }

  .leave-bar {
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 10px 20px;
    font-size: 0.9em;
    background-color: color-mix(in srgb, var(--warning, #c69026) 12%, transparent);
    border-bottom: 1px solid var(--warning, #c69026);
  }
  .spacer { flex: 1; }

  /* The rows switch to one column when the dialog is narrow (SettingRow's container query). */
  .content-body {
    flex: 1;
    overflow-y: auto;
    padding: 16px 20px 24px;
    container: settings-body / inline-size;
  }

  /* A half-width window or a phone: the categories are a row along the top. Beside the page, their 200 px left a
     setting's text two words a line. */
  @media (max-width: 760px) {
    .settings-card { flex-direction: column; width: 96vw; }
    .nav {
      flex: none;
      flex-direction: row;
      padding: 8px;
      border-right: none;
      border-bottom: 1px solid var(--border);
      overflow: auto hidden;
    }
    .nav-title { display: none; }
    .nav-item { flex: none; white-space: nowrap; }
    .content { min-height: 0; }
    .content-header { padding: 8px 14px; }
    .content-body { padding: 10px 14px 20px; }
  }
  /* A short window (a laptop at 200 %, a phone on its side) gives the page what height there is. */
  @media (max-height: 600px) {
    .settings-card { height: 96vh; }
  }
</style>

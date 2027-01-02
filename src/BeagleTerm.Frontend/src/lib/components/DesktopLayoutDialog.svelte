<script lang="ts">
  /**
   * Saving a desktop as a layout file, and opening one of the repository's (docs/features/desktop-layouts.md). Mounted once per
   * question, so its state starts fresh. What it says about trust, errors and what was left out is the daemon's answer.
   */
  import { untrack } from 'svelte';
  import { focusTrap } from '$lib/utils/focus-trap';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { desktopLayouts, layoutNameFrom, tileWords, type LayoutListing, type LayoutSaved } from '$lib/stores/desktop-layouts.svelte';

  interface Props {
    mode: 'save' | 'open';
    desktopId: string;
    desktopName: string;
    onClose: () => void;
  }

  let { mode, desktopId, desktopName, onClose }: Props = $props();

  let name = $state(untrack(() => layoutNameFrom(desktopName)));
  let busy = $state(false);
  let error = $state<string | null>(null);
  /** The name a file exists under already: Save then replaces it, once the user says so. */
  let existing = $state<string | null>(null);
  let saved = $state<LayoutSaved | null>(null);
  let listing = $state<LayoutListing | null>(null);
  let first: HTMLInputElement | HTMLButtonElement | undefined = $state();

  const applies = $derived(listing?.trust === 'trusted');

  $effect(() => {
    const el = first;
    if (!el) return;
    untrack(() => centerFocus.claimDialog(el));
    return () => centerFocus.releaseDialog(el);
  });

  async function load() {
    busy = true;
    const outcome = await desktopLayouts.list(desktopId);
    busy = false;
    listing = outcome.ok ? outcome.value : null;
    error = outcome.ok ? null : outcome.error.message;
  }
  if (untrack(() => mode) === 'open') void load();

  async function save(event: SubmitEvent) {
    event.preventDefault();
    if (busy) return;
    busy = true;
    const outcome = await desktopLayouts.save(desktopId, name, existing === name);
    busy = false;
    if (outcome.ok) {
      saved = outcome.value;
      error = null;
      return;
    }
    const exists = (outcome.error.payload as { reason?: string } | undefined)?.reason === 'exists';
    existing = exists ? name : null;
    error = exists ? `${outcome.error.message}. Press Replace to write over it.` : outcome.error.message;
  }

  async function open(layout: string, another: boolean) {
    if (busy) return;
    busy = true;
    error = await desktopLayouts.open(desktopId, layout, another);
    busy = false;
    if (!error) onClose();
  }

  function handleKeyDown(event: KeyboardEvent) {
    if (event.key !== 'Escape') return;
    event.preventDefault();
    onClose();
  }
</script>

<div
  class="overlay"
  onkeydown={handleKeyDown}
  role="dialog"
  aria-modal="true"
  aria-labelledby="desktop-layout-title"
  tabindex="-1"
  data-testid="desktop-layout-dialog"
  use:focusTrap
>
  <div class="card">
    {#if mode === 'save' && saved}
      <h2 id="desktop-layout-title">Saved as {saved.file}</h2>
      {#if saved.notes.length > 0}
        <p>Not everything was saved:</p>
        <ul class="list" data-testid="layout-notes">
          {#each saved.notes as n, i (i)}<li><span class="name">{n.name}</span> <span class="detail">{n.note}</span></li>{/each}
        </ul>
      {/if}
      <p>Commit the file to share it. {saved.trust === 'trusted' ? ''
        : "It changed this repository's BeagleTerm config, so your Inbox asks you to trust that again."}</p>
      <div class="actions"><button type="button" bind:this={first} data-testid="layout-done" onclick={onClose}>Done</button></div>
    {:else if mode === 'save'}
      <h2 id="desktop-layout-title">Save the layout of “{desktopName}”</h2>
      <p>The panels, their places and the commands go into this repository's <code>.beagleterm</code> folder. Chats, environment
        values and commands that look like they hold a password are left out.</p>
      <form onsubmit={save}>
        <label>Name <input bind:this={first} bind:value={name} maxlength="64" spellcheck="false" data-testid="layout-name" /></label>
        {#if error}<p class="error" role="alert" data-testid="layout-error">{error}</p>{/if}
        <div class="actions">
          <button type="button" onclick={onClose}>Cancel</button>
          <button type="submit" disabled={busy || !name.trim()} data-testid="layout-save">{existing === name ? 'Replace' : 'Save'}</button>
        </div>
      </form>
    {:else}
      <h2 id="desktop-layout-title">Open a layout</h2>
      {#if listing && !applies && listing.layouts.length > 0}
        <p data-testid="layout-untrusted">{listing.trust === 'declined'
          ? "You chose Ignore for this repository's BeagleTerm config, so its layouts do not open."
          : "These open once you trust this repository's BeagleTerm config. The question is in your Inbox."}</p>
      {/if}
      {#if listing}
        {#each listing.layouts as { layout, open: at } (layout.name)}
          <section class="layout" data-testid="layout-entry" data-layout={layout.name}>
            <div class="head">
              <span class="name">{layout.name}</span>
              {#if at}
                <button type="button" disabled={busy || !applies} onclick={() => open(layout.name, true)} data-testid="layout-open-another">Open another</button>
              {/if}
              <button type="button" disabled={busy || !applies} onclick={() => open(layout.name, false)} data-testid="layout-open">
                {at ? `Go to “${at.name}”` : 'Open'}</button>
            </div>
            <ul class="list">
              {#each layout.tiles as t (t.name)}<li><span class="name">{t.name}</span> <span class="detail">{tileWords(t)}</span></li>{/each}
            </ul>
          </section>
        {:else}
          <p>This repository has no layouts. Save one from a desktop's menu.</p>
        {/each}
        {#if listing.errors.length > 0}
          <p>These files have errors, and what is in them does not open:</p>
          <ul class="list" data-testid="layout-errors">{#each listing.errors as e, i (i)}<li class="error">{e}</li>{/each}</ul>
        {/if}
      {:else if busy}
        <p>Reading the repository…</p>
      {/if}
      {#if error}<p class="error" role="alert" data-testid="layout-error">{error}</p>{/if}
      <div class="actions">
        <button type="button" disabled={busy} onclick={load} data-testid="layout-refresh">Look again</button>
        <button type="button" bind:this={first} data-panel-close onclick={onClose}>Close</button>
      </div>
    {/if}
  </div>
</div>

<style>
  .overlay {
    position: fixed;
    inset: 0;
    z-index: 2000;
    display: flex;
    align-items: center;
    justify-content: center;
    background-color: var(--scrim-overlay);
  }

  .card {
    background-color: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 24px 32px;
    max-width: 620px;
    width: 90%;
    max-height: 85vh;
    overflow-y: auto;
    box-shadow: 0 8px 32px var(--scrim-overlay);
  }

  h2 {
    margin: 0 0 12px;
    font-size: 1.1em;
    font-weight: 600;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  p,
  label {
    margin: 0 0 10px;
    font-size: 0.9em;
    color: var(--text-primary);
    overflow-wrap: anywhere;
  }

  input {
    margin-left: 8px;
    padding: 5px 8px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background-color: var(--surface-base);
    color: var(--text-primary);
  }

  .layout {
    margin-bottom: 12px;
  }

  .head {
    display: flex;
    align-items: center;
    gap: 8px;
    margin-bottom: 6px;
  }

  .head .name {
    flex: 1;
  }

  .list {
    list-style: none;
    margin: 0 0 12px;
    padding: 4px 10px;
    border: 1px solid var(--border);
    border-radius: 6px;
  }

  .list li {
    padding: 4px 0;
    font-size: 0.85em;
    overflow-wrap: anywhere;
  }

  .name {
    font-weight: 600;
    color: var(--text-primary);
  }

  .detail {
    color: var(--text-muted);
  }

  p.error {
    margin-top: 10px;
  }

  .error {
    color: var(--tx-error);
  }

  .actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: 8px;
    margin-top: 16px;
  }

  button {
    padding: 6px 14px;
    border-radius: 4px;
    font-size: 0.9em;
    cursor: pointer;
    border: 1px solid var(--border);
    background-color: transparent;
    color: var(--text-primary);
  }

  button:hover:not(:disabled) {
    background-color: var(--surface-hover);
  }

  button:disabled {
    cursor: default;
    opacity: 0.6;
  }
</style>

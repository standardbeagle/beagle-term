<script lang="ts">
  /**
   * The app menu: a ≡ button at the top-left of the rail that opens the window-level acts
   * (app-menu.ts lists them). It follows the WAI-ARIA menu button pattern: Enter, Space or ↓ opens it
   * on the first item, ↑ on the last; arrows, Home and End move; Escape closes and returns focus to
   * the button, or to where the user was when the leader opened it (Ctrl+' Space); Tab closes. Nothing acts
   * from the button itself, and an act that ends work asks first.
   *
   * The update row is acted on here (the update store owns that lifecycle). Every other act is the
   * window's (`onAct`).
   */
  import { tick } from 'svelte';
  import { portal } from '$lib/actions/portal';
  import { updateStore } from '$lib/stores/update.svelte';
  import { buildStatusStore } from '$lib/stores/build-status.svelte';
  import { channelLine, runningBuild } from '$lib/utils/build-status';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { buildAppMenu, updateNeedsUser, type AppMenuActId, type AppMenuItem } from '$lib/utils/app-menu';

  interface Props {
    /** The active desktop's name, for its section; absent when there is none. */
    desktopName?: string | null;
    /** Runs one act. A confirmed act is only called after its question was accepted. */
    onAct: (id: AppMenuActId) => void;
    /** Asks before an act that ends work; window.confirm by default. */
    confirmAction?: (question: string) => boolean;
  }

  let { desktopName = null, onAct, confirmAction = (q) => confirm(q) }: Props = $props();

  let open = $state(false);
  let buttonEl = $state<HTMLButtonElement | undefined>(undefined);
  let menuEl = $state<HTMLDivElement | undefined>(undefined);
  let place = $state<{ top: number; left: number }>({ top: 0, left: 0 });
  /** What the update row said after a copy: the command is on the clipboard. */
  let copied = $state(false);
  /** Where the keyboard was when the leader opened the menu; null when the button did. */
  let cameFrom: HTMLElement | null = null;

  const update = $derived(updateStore.state);
  const sections = $derived(buildAppMenu({
    desktopName,
    update,
    channel: channelLine(runningBuild(buildStatusStore.status)),
    keysFor: (a) => keybindingsStore.getKeysForAction(a)
  }));
  const dot = $derived(updateNeedsUser(update));
  const label = $derived(dot ? 'Menu (an update is ready)' : 'Menu');

  function items(): HTMLButtonElement[] {
    return menuEl ? Array.from(menuEl.querySelectorAll<HTMLButtonElement>('[role="menuitem"]:not(:disabled)')) : [];
  }

  function focusItem(which: 'first' | 'last' | number) {
    const list = items();
    if (list.length === 0) return;
    const at = list.indexOf(document.activeElement as HTMLButtonElement);
    const next = which === 'first' ? 0
      : which === 'last' ? list.length - 1
      : at < 0 ? (which > 0 ? 0 : list.length - 1)
      : (at + which + list.length) % list.length;
    list[next].focus({ preventScroll: true });
  }

  /** Ctrl+' Space: open on the first item, from wherever the keyboard is; closing goes back there. */
  export function openFromKeyboard() {
    if (open) { focusItem('first'); return; }
    const at = document.activeElement as HTMLElement | null;
    cameFrom = at === document.body ? null : at;
    void openMenu('first');
  }

  async function openMenu(focus: 'first' | 'last' = 'first') {
    if (buttonEl) {
      const r = buttonEl.getBoundingClientRect();
      place = { top: Math.round(r.bottom + 4), left: Math.max(4, Math.round(r.left)) };
    }
    copied = false;
    open = true;
    await tick();
    focusItem(focus);
  }

  function closeMenu(returnFocus: boolean) {
    if (!open) return;
    open = false;
    const back = cameFrom?.isConnected ? cameFrom : buttonEl;
    cameFrom = null;
    if (returnFocus) back?.focus({ preventScroll: true });
  }

  function onButtonKeydown(e: KeyboardEvent) {
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      void openMenu(e.key === 'ArrowDown' ? 'first' : 'last');
    }
  }

  function onButtonClick() {
    if (open) closeMenu(false);
    else void openMenu('first');
  }

  function onMenuKeydown(e: KeyboardEvent) {
    // The Space of Ctrl+' Space, still held: its release would press the first item.
    if (e.repeat && (e.key === ' ' || e.key === 'Enter')) { e.preventDefault(); return; }
    switch (e.key) {
      case 'Escape':
        e.preventDefault();
        e.stopPropagation();
        closeMenu(true);
        return;
      case 'Tab':
        closeMenu(false);
        return;
      case 'ArrowDown': e.preventDefault(); focusItem(1); return;
      case 'ArrowUp': e.preventDefault(); focusItem(-1); return;
      case 'Home': e.preventDefault(); focusItem('first'); return;
      case 'End': e.preventDefault(); focusItem('last'); return;
    }
  }

  /** Focus left both the button and the menu (the menu is portaled, so it is not inside the button's parent). */
  function onFocusOut(e: FocusEvent) {
    const to = e.relatedTarget as Node | null;
    if (to && (menuEl?.contains(to) || buttonEl?.contains(to))) return;
    closeMenu(false);
  }

  async function runUpdate() {
    const u = updateStore.state;
    if (u.manualUpgradeCommand) {
      try {
        await navigator.clipboard.writeText(u.manualUpgradeCommand);
        copied = true;
      } catch {
        copied = false;
      }
      return;
    }
    if (u.phase === 'available') updateStore.download();
    else if (u.phase === 'ready') updateStore.apply();
    else if (u.phase === 'idle' || u.phase === 'error') updateStore.check();
  }

  function choose(item: AppMenuItem) {
    if (item.disabled) return;
    // A copied command stays up so the row can say so; everything else closes the menu first.
    if (item.id === 'update' && update.manualUpgradeCommand) { void runUpdate(); return; }
    closeMenu(true);
    if (item.confirm && !confirmAction(item.confirm)) return;
    if (item.id === 'update') void runUpdate();
    else onAct(item.id);
  }
</script>

<button
  type="button"
  class="app-menu-btn"
  class:active={open}
  bind:this={buttonEl}
  data-testid="app-menu"
  aria-haspopup="menu"
  aria-expanded={open}
  aria-controls={open ? 'app-menu-list' : undefined}
  aria-label={label}
  title={label}
  onclick={onButtonClick}
  onkeydown={onButtonKeydown}
  onfocusout={onFocusOut}
>
  <!-- The BeagleTerm mark (the app icon's 16 px drawing) beside the ≡, as on the docs site's header. -->
  <img class="app-menu-mark" src="favicon.svg" alt="" width="16" height="16" />
  <svg width="14" height="14" viewBox="0 0 14 14" aria-hidden="true">
    <path d="M2 3.5h10M2 7h10M2 10.5h10" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" fill="none" />
  </svg>
  {#if dot}<span class="app-menu-dot" data-testid="app-menu-dot"></span>{/if}
</button>

{#if open}
  <div
    use:portal
    bind:this={menuEl}
    id="app-menu-list"
    class="app-menu"
    role="menu"
    tabindex="-1"
    aria-label="BeagleTerm"
    data-testid="app-menu-list"
    style:top="{place.top}px"
    style:left="{place.left}px"
    style:max-height="calc(100vh - {place.top + 8}px)"
    onkeydown={onMenuKeydown}
    onfocusout={onFocusOut}
  >
    {#each sections as section, i (section.id)}
      {#if i > 0}<div class="app-menu-sep" role="separator"></div>{/if}
      <div role="group" aria-label={section.label ?? section.id} data-section={section.id}>
        {#if section.label}<div class="app-menu-heading" aria-hidden="true">{section.label}</div>{/if}
        {#each section.items as item (item.id)}
          <button
            type="button"
            role="menuitem"
            tabindex="-1"
            class="app-menu-item"
            class:destructive={item.destructive && !item.emphasis}
            class:emphasis={item.emphasis}
            data-testid={item.testId}
            disabled={item.disabled}
            aria-keyshortcuts={item.keys ? item.keys.replace(/Ctrl/g, 'Control').replace(/,$/, 'Comma') : undefined}
            onclick={() => choose(item)}
          >
            <span class="app-menu-text">
              <span class="app-menu-label">{item.id === 'update' && copied ? 'Copied: paste it in a terminal' : item.label}{#if item.external}<span aria-hidden="true">{' '}↗</span>{/if}</span>
              {#if item.detail}<small>{item.detail}</small>{/if}
            </span>
            {#if item.keys}<kbd>{item.keys}</kbd>{/if}
          </button>
        {/each}
      </div>
    {/each}
  </div>
{/if}

<style>
  .app-menu-btn {
    position: relative;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    flex-shrink: 0;
    gap: 3px;
    height: 24px;
    padding: 0 4px;
    border: none;
    border-radius: var(--border-radius, 4px);
    background: transparent;
    color: var(--text-muted);
    cursor: pointer;
  }
  .app-menu-btn:hover,
  .app-menu-btn.active {
    background: var(--surface-hover-scrim);
    color: var(--text-primary);
  }
  .app-menu-btn:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 1px;
  }
  .app-menu-mark { display: block; border-radius: 3px; }
  .app-menu-dot {
    position: absolute;
    top: 3px;
    right: 3px;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    background: var(--accent);
  }

  .app-menu {
    position: fixed;
    z-index: 1000;
    min-width: 260px;
    max-width: min(340px, calc(100vw - 8px));
    overflow-y: auto;
    display: flex;
    flex-direction: column;
    padding: 4px;
    background: var(--surface-raised);
    border: 1px solid var(--border);
    border-radius: 6px;
    box-shadow: 0 6px 20px rgba(0, 0, 0, 0.35);
    font-family: var(--font-ui);
    font-size: var(--fs-title);
    color: var(--text-primary);
  }
  .app-menu:focus { outline: none; }
  .app-menu-sep {
    height: 1px;
    margin: 4px 2px;
    background: var(--border);
  }
  .app-menu-heading {
    padding: 2px 10px 2px;
    color: var(--text-subtle);
    font-size: var(--fs-label);
    letter-spacing: 0.04em;
    text-transform: uppercase;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .app-menu-item {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
    width: 100%;
    padding: 5px 10px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: inherit;
    font: inherit;
    text-align: left;
    cursor: pointer;
  }
  .app-menu-item:hover:not(:disabled),
  .app-menu-item:focus-visible {
    background: var(--surface-hover);
    outline: none;
  }
  .app-menu-item:focus-visible { box-shadow: inset 0 0 0 1px var(--focus-ring); }
  .app-menu-item:disabled { color: var(--text-muted); cursor: default; }
  .app-menu-item.destructive .app-menu-label { color: var(--tx-error, var(--intent-error)); }
  .app-menu-item.emphasis .app-menu-label { color: var(--accent); font-weight: 600; }
  .app-menu-text { display: flex; flex-direction: column; min-width: 0; }
  .app-menu-item small { color: var(--text-muted); font-size: var(--fs-meta); }
  .app-menu-item kbd {
    flex-shrink: 0;
    color: var(--text-muted);
    font-family: var(--font-ui);
    font-size: var(--fs-meta);
  }
</style>

<!--
  The listing's popovers — the details card and the action menu — rendered in a portal on
  document.body so no scrolling ancestor clips them. What opens them lives in `FilePopovers`; this
  draws them, places them inside the viewport, and handles their keys.
-->
<script lang="ts">
  import { flushSync, onMount, tick } from 'svelte';
  import type { ObjectActionDef } from '$lib/types';
  import { portal } from '$lib/actions/portal';
  import type { ObjectRowActions } from '../object-row-actions.svelte';
  import { primaryAction, type FileEntry } from './file-entry';
  import type { FilePopovers } from './file-popovers.svelte';
  import FileDetails from './FileDetails.svelte';
  import { withFocusOrigin } from '$lib/utils/focus-return';
  import ServeMenu from '../ServeMenu.svelte';
  import { hasServeEntries, serveStore } from '$lib/stores/serve.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
  import { runAt } from '$lib/stores/ui-actions-wiring';
  import { actionTooltip } from '$lib/utils/ui-actions';

  interface Props {
    pop: FilePopovers;
    now: number;
    rowActions: ObjectRowActions;
    isRemote: boolean;
    /** What "open" means for a folder in the current mode, and what to call it. */
    onOpen: (entry: FileEntry) => void;
    openLabel: (entry: FileEntry) => string;
  }

  let { pop, now, rowActions, isRemote, onOpen, openLabel }: Props = $props();

  interface MenuItem { key: string; icon: string; label: string; title?: string; run: () => void; separated?: boolean }

  // @ts-ignore bound via bind:this
  let menuEl = $state<HTMLDivElement | null>(null);
  // @ts-ignore bound via bind:this
  let peekEl = $state<HTMLDivElement | null>(null);
  let menuPos = $state({ left: 0, top: 0, ready: false });
  let peekPos = $state({ left: 0, top: 0, ready: false });

  /** The Serve submenu, when one is open: the entry's path on the session that listed it. */
  let serveAt = $state<{ sessionManagerId: string; path: string; x: number; y: number } | null>(null);

  // Opening a row's menu asks the host what the row can be served with; "Serve ▸" appears once it answers that
  // something can (the host decides, for a file as for a folder — the page keeps no list of either).
  $effect(() => {
    const m = pop.menu;
    if (m) void serveStore.ensure(rowActions.producingSessionManagerId(), m.entry.fullPath);
    // A folder's actions (docs/features/ui-actions.md): the host says which apply to it; they join the menu then.
    if (m?.entry.isDir) void uiActionsStore.ensure(folderPlace(m.entry));
  });

  function folderPlace(e: FileEntry) {
    return { sessionManagerId: rowActions.producingSessionManagerId(), target: 'folder' as const, path: e.fullPath };
  }

  function openServe(e: FileEntry, anchor: { x: number; y: number }) {
    const sessionManagerId = rowActions.producingSessionManagerId();
    if (sessionManagerId) serveAt = { sessionManagerId, path: e.fullPath, x: anchor.x, y: anchor.y };
  }

  const menuItems = $derived.by<MenuItem[]>(() => {
    const m = pop.menu;
    if (!m) return [];
    const e = m.entry;
    const actions = rowActions.actionsFor(e.obj, isRemote);
    const primary = primaryAction(e);
    const items: MenuItem[] = [];
    const run = (a: ObjectActionDef) => () => rowActions.dispatch(a, e.obj);
    if (e.isDir && e.listPath) items.push({ key: 'open', icon: '▸', label: openLabel(e), run: () => onOpen(e) });
    if (primary) items.push({ key: 'primary', icon: primary.icon, label: primary.label, title: primary.title, run: run(primary) });
    if (hasServeEntries(serveStore.get(rowActions.producingSessionManagerId(), e.fullPath))) {
      const anchor = { x: m.anchor.x, y: m.sheet ? m.anchor.y : m.anchor.bottom };
      items.push({ key: 'serve', icon: '▶', label: 'Serve ▸', title: 'Start a server for this in a new terminal', run: () => openServe(e, anchor) });
    }
    for (const a of actions) {
      if (a === primary) continue;
      items.push({ key: `${a.actionType}:${a.label}`, icon: a.icon, label: a.label, title: a.title, run: run(a) });
    }
    items.push({ key: 'copy-name', icon: '⧉', label: 'Copy name', run: () => void navigator.clipboard?.writeText(e.name) });
    if (!actions.some((a) => a.actionType === 'copy')) {
      items.push({ key: 'copy-path', icon: '⧉', label: 'Copy path', run: () => void navigator.clipboard?.writeText(e.fullPath) });
    }
    items.push({ key: 'details', icon: 'ⓘ', label: 'Details', run: () => pop.pinPeek(e) });
    if (e.isDir) {
      const place = folderPlace(e);
      uiActionsStore.at(place).forEach((a, n) => items.push({
        key: `action:${a.id}`, icon: '⚡', label: a.title, title: actionTooltip(a), separated: n === 0, run: () => runAt(place, a)
      }));
    }
    return items;
  });

  function choose(item: MenuItem) {
    // Details replaces the menu with the pinned card; everything else closes it first, so focus
    // is back on the entry before the action opens an overlay.
    if (item.key === 'details') { item.run(); return; }
    // The action runs while the menu item still has focus (the menu hands focus back on the next
    // frame), so an overlay it opens is told the entry is where focus returns when it closes.
    const opener = pop.opener;
    pop.closeMenu(true);
    withFocusOrigin(opener, () => item.run());
  }

  function menuButtons(): HTMLButtonElement[] {
    return menuEl ? Array.from(menuEl.querySelectorAll<HTMLButtonElement>('[role="menuitem"]')) : [];
  }

  function onMenuKeydown(ev: KeyboardEvent) {
    const items = menuButtons();
    const i = items.indexOf(document.activeElement as HTMLButtonElement);
    const go = (n: number) => items[(n + items.length) % items.length]?.focus();
    switch (ev.key) {
      case 'ArrowDown': go(i + 1); break;
      case 'ArrowUp': go(i < 0 ? items.length - 1 : i - 1); break;
      case 'Home': go(0); break;
      case 'End': go(items.length - 1); break;
      case 'Escape': pop.closeMenu(true); break;
      case 'Tab': pop.closeMenu(true); break;
      default: {
        // Type-ahead: the first item starting with the letter.
        if (ev.key.length === 1 && /\S/.test(ev.key)) {
          const k = ev.key.toLowerCase();
          const hit = items.findIndex((b, n) => n > i && b.textContent?.trim().toLowerCase().startsWith(k));
          const found = hit >= 0 ? hit : items.findIndex((b) => b.textContent?.trim().toLowerCase().startsWith(k));
          if (found >= 0) items[found].focus();
          else return;
          break;
        }
        return;
      }
    }
    ev.preventDefault();
    ev.stopPropagation();
  }

  function onPeekKeydown(ev: KeyboardEvent) {
    if (ev.key === 'Escape') {
      ev.preventDefault();
      ev.stopPropagation();
      pop.closePeek(true);
    }
  }

  /** Keeps a popover inside the viewport: below/right of its anchor, flipped when it would not fit. */
  function place(el: HTMLElement, x: number, yBelow: number, yAbove: number) {
    const r = el.getBoundingClientRect();
    const vw = window.innerWidth, vh = window.innerHeight, m = 8;
    const left = Math.max(m, Math.min(x, vw - r.width - m));
    let top = yBelow;
    if (top + r.height > vh - m) top = Math.max(m, yAbove - r.height);
    return { left, top, ready: true };
  }

  $effect(() => {
    const m = pop.menu;
    if (!m) { menuPos = { left: 0, top: 0, ready: false }; return; }
    menuPos = { left: m.anchor.x, top: m.anchor.y, ready: false };
    void tick().then(() => {
      if (!menuEl || pop.menu !== m) return;
      if (!m.sheet) {
        const pointer = m.anchor.bottom === m.anchor.y;
        menuPos = place(menuEl, m.anchor.x, pointer ? m.anchor.y : m.anchor.bottom + 2, m.anchor.y - 2);
      } else menuPos = { left: 0, top: 0, ready: true };
      // The menu is visibility:hidden until placed, and a hidden element cannot take focus:
      // render the placed state first.
      flushSync();
      menuButtons()[0]?.focus({ preventScroll: true });
    });
  });

  $effect(() => {
    const p = pop.peek;
    if (!p) { peekPos = { left: 0, top: 0, ready: false }; return; }
    peekPos = { left: p.anchor.left, top: p.anchor.bottom + 4, ready: false };
    void tick().then(() => {
      if (!peekEl || pop.peek !== p) return;
      peekPos = p.sheet ? { left: 0, top: 0, ready: true } : place(peekEl, p.anchor.left + 12, p.anchor.bottom + 4, p.anchor.y - 4);
      flushSync();
      if (p.pinned) peekEl.querySelector<HTMLElement>('.fl-pop-close')?.focus({ preventScroll: true });
    });
  });

  onMount(() => {
    // A press outside an open popover closes it (and does whatever the press was for).
    const onPointerDown = (ev: PointerEvent) => {
      const t = ev.target as Node;
      if (pop.menu && menuEl && !menuEl.contains(t)) pop.closeMenu(false);
      if (pop.peek?.pinned && peekEl && !peekEl.contains(t)) pop.closePeek(false);
    };
    const onScroll = (ev: Event) => {
      const t = ev.target as Node;
      if (menuEl?.contains(t) || peekEl?.contains(t)) return;
      pop.onScroll();
      if (pop.menu && !pop.menu.sheet) pop.closeMenu(false);
    };
    const onKey = (ev: KeyboardEvent) => {
      if (ev.key === 'Escape' && (pop.menu || pop.peek)) {
        if (pop.dismiss()) { ev.preventDefault(); ev.stopPropagation(); }
      }
    };
    const onResize = () => { pop.onScroll(); pop.closeMenu(false); };
    document.addEventListener('pointerdown', onPointerDown, true);
    window.addEventListener('scroll', onScroll, true);
    window.addEventListener('keydown', onKey, true);
    window.addEventListener('resize', onResize);
    return () => {
      document.removeEventListener('pointerdown', onPointerDown, true);
      window.removeEventListener('scroll', onScroll, true);
      window.removeEventListener('keydown', onKey, true);
      window.removeEventListener('resize', onResize);
    };
  });
</script>

{#if serveAt}
  {@const at = serveAt}
  {@const beside = rowActions.producingProcess()}
  <ServeMenu sessionManagerId={at.sessionManagerId} path={at.path} x={at.x} y={at.y} onClose={() => (serveAt = null)}
    place={{ desktopId: desktopStore.activeDesktopId, beside: beside?.desktopId === desktopStore.activeDesktopId ? beside.processId : null }} />
{/if}

{#if pop.menu || pop.peek}
  <div class="fl-layer" use:portal>
    {#if pop.menu}
      {@const m = pop.menu}
      {#if m.sheet}
        <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
        <div class="fl-scrim" aria-hidden="true" onclick={() => pop.closeMenu(true)}></div>
      {/if}
      <div
        bind:this={menuEl}
        class="fl-menu"
        class:sheet={m.sheet}
        class:ready={menuPos.ready}
        style:left={m.sheet ? undefined : `${menuPos.left}px`}
        style:top={m.sheet ? undefined : `${menuPos.top}px`}
        role="menu"
        tabindex="-1"
        aria-label="Actions for {m.entry.name}"
        data-testid="file-action-menu"
        onkeydown={onMenuKeydown}
      >
        <div class="fl-menu-head">
          <FileDetails entry={m.entry} {now} compact />
          {#if m.sheet}
            <button data-panel-close type="button" class="fl-pop-close" aria-label="Close" onclick={() => pop.closeMenu(true)}>✕</button>
          {/if}
        </div>
        {#each menuItems as item (item.key)}
          <button type="button" role="menuitem" class="fl-menu-item" class:separated={item.separated} title={item.title}
            data-testid={item.key.startsWith('action:') ? 'ui-action-item' : undefined} onclick={() => choose(item)}>
            <span class="fl-menu-icon" aria-hidden="true">{item.icon}</span>
            <span class="fl-menu-label">{item.label}</span>
          </button>
        {/each}
      </div>
    {/if}

    {#if pop.peek}
      {@const p = pop.peek}
      {#if p.pinned && p.sheet}
        <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_static_element_interactions -->
        <div class="fl-scrim" aria-hidden="true" onclick={() => pop.closePeek(true)}></div>
      {/if}
      <!-- svelte-ignore a11y_no_noninteractive_element_interactions -->
      <div
        bind:this={peekEl}
        class="fl-peek"
        class:pinned={p.pinned}
        class:sheet={p.sheet}
        class:ready={peekPos.ready}
        style:left={p.sheet ? undefined : `${peekPos.left}px`}
        style:top={p.sheet ? undefined : `${peekPos.top}px`}
        role={p.pinned ? 'dialog' : 'tooltip'}
        aria-label={p.pinned ? `Details of ${p.entry.name}` : undefined}
        id="fl-peek"
        data-testid="file-peek"
        onpointerenter={() => pop.holdPeek()}
        onpointerleave={() => pop.hoverEnd()}
        onkeydown={onPeekKeydown}
      >
        {#if p.pinned}
          <button data-panel-close type="button" class="fl-pop-close" aria-label="Close details" onclick={() => pop.closePeek(true)}>✕</button>
        {/if}
        <FileDetails entry={p.entry} {now} thumbSession={rowActions.producingSessionManagerId() ?? null} />
        {#if !p.pinned}
          <div class="fl-peek-hint">right-click or . for actions</div>
        {/if}
      </div>
    {/if}
  </div>
{/if}

<style>
  .fl-layer {
    position: fixed;
    inset: 0;
    z-index: 2000;
    pointer-events: none;
    font-family: var(--font-mono);
    font-size: var(--font-size, 13px);
    color: var(--fg-primary);
  }
  .fl-layer > :global(*) { pointer-events: auto; }

  .fl-scrim {
    position: fixed;
    inset: 0;
    background: var(--scrim-overlay, rgba(0, 0, 0, 0.4));
  }

  .fl-menu,
  .fl-peek {
    position: fixed;
    max-width: min(380px, calc(100vw - 16px));
    background: var(--surface-raised, var(--bg-secondary));
    border: 1px solid var(--border-strong, var(--border-color));
    border-radius: 6px;
    box-shadow: 0 8px 28px rgba(0, 0, 0, 0.45);
    visibility: hidden;
  }
  .fl-menu.ready,
  .fl-peek.ready { visibility: visible; }

  .fl-menu { min-width: 200px; padding: 4px; outline: none; }
  .fl-menu-head {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    padding: 4px 8px 6px;
    margin-bottom: 4px;
    border-bottom: 1px solid var(--border-color);
  }
  .fl-menu-head > :global(:first-child) { flex: 1 1 auto; }
  .fl-menu-item {
    display: flex;
    align-items: center;
    gap: 10px;
    width: 100%;
    padding: 4px 10px;
    background: transparent;
    border: none;
    border-radius: 4px;
    color: var(--fg-primary);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }
  .fl-menu-item:hover,
  .fl-menu-item:focus-visible,
  .fl-menu-item:focus {
    outline: none;
    background: color-mix(in srgb, var(--accent-blue) 22%, transparent);
  }
  .fl-menu-icon { width: 1.4em; text-align: center; color: var(--fg-secondary); flex: none; }

  .fl-peek { padding: 8px 12px; pointer-events: auto; }
  .fl-peek.pinned { padding-right: 40px; }
  .fl-peek-hint { margin-top: 6px; color: var(--fg-muted); font-size: 0.8em; }

  .fl-pop-close {
    flex: none;
    width: 28px;
    height: 28px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 4px;
    color: var(--fg-secondary);
    font: inherit;
    cursor: pointer;
  }
  .fl-peek .fl-pop-close { position: absolute; top: 6px; right: 6px; }
  .fl-pop-close:hover,
  .fl-pop-close:focus-visible { color: var(--fg-primary); border-color: var(--accent-blue); outline: none; }

  /* Touch: a bottom sheet, thumb-reachable, every target at least 48px. */
  .sheet {
    left: 0 !important;
    right: 0;
    bottom: 0;
    top: auto !important;
    max-width: none;
    max-height: 70vh;
    overflow-y: auto;
    border-radius: 14px 14px 0 0;
    padding: 12px 12px calc(12px + env(safe-area-inset-bottom, 0px));
    font-family: var(--font-ui, var(--font-mono));
  }
  .fl-menu-item.separated { margin-top: 4px; border-top: 1px solid var(--border-color); border-radius: 0 0 4px 4px; }
  .fl-menu.sheet .fl-menu-item { min-height: 48px; padding: 8px 14px; font-size: 1.05em; }
  .sheet .fl-pop-close { width: 44px; height: 44px; }

  @media (prefers-reduced-motion: no-preference) {
    .fl-menu.ready:not(.sheet),
    .fl-peek.ready:not(.sheet) { animation: fl-pop 0.09s ease-out; }
    .sheet.ready { animation: fl-sheet 0.16s ease-out; }
  }
  @keyframes fl-pop { from { opacity: 0; transform: translateY(-2px); } }
  @keyframes fl-sheet { from { transform: translateY(24px); opacity: 0.6; } }
</style>

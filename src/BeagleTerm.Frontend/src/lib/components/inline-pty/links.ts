/** The links and paths this terminal shows, live or replayed: where each opens, and its menu. */
import { desktopStore } from '$lib/stores/desktop.svelte';
import { fileTreeReveal } from '$lib/stores/file-tree-reveal.svelte';
import { openLink, linkMenu, targetFromModifiers, type LinkOrigin, type PathMenuContext } from '$lib/stores/link-open.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { getOverlayManager } from '$lib/stores/overlay-manager.svelte';
import { tryRequest } from '$lib/stores/rpc';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { viewerPanels } from '$lib/stores/viewer-panels';
import { linkAt } from '$lib/terminal/screen-text-dom';
import { isAbsolutePath, resolveAgentPath, type PathMatch } from '$lib/utils/agent-path-links';
import { parentDirectory } from '$lib/utils/host-path';
import { linksOnRows, type LinkActionId, type MenuLink } from '$lib/utils/link-actions';
import { linksOnScreen } from '$lib/utils/link-scan';
import { visibleRows } from '$lib/utils/pty-setup';
import { menuLinkOf, saveToComputer } from '$lib/utils/save-local';
import type { PtyBlock, BlockProps } from './block.svelte';

/** What the other parts of the block do for this one. */
export interface LinksDeps {
  /** Fed by a client: nothing can be typed into it. */
  readonly readonly: boolean;
  /** The finished block is shown as text. */
  readonly textShown: boolean;
}

export function createLinks(block: PtyBlock, props: BlockProps, deps: LinksDeps) {
  /** A link printed here is this terminal's host's address: its session forwards a localhost port first. */
  function linkOrigin(): LinkOrigin {
    const source = block.processId ?? props.attachSessionId;
    return { ...(props.sessionManagerId ? { sessionManagerId: props.sessionManagerId } : {}), ...(source ? { processId: source } : {}) };
  }

  /**
   * How this block's links open — live or replayed alike. A link printed on a remote host (a dev
   * server's "Local: http://localhost:5173") is that host's address: forwarded first, then opened
   * in the user's browser. Shift / Ctrl names where it opens; a right click or the keyboard offers
   * both (link-open.svelte.ts).
   */
  // Absent outside the app shell (a mounted test); paths then stay plain text.
  const overlayManager = (() => { try { return getOverlayManager(); } catch { return undefined; } })();

  /**
   * A path printed here names a file on this terminal's host: it opens in the viewer owned by the
   * desktop process holding this terminal's session, so the viewer reads it there. A relative path
   * is resolved against the directory the program last reported (OSC 7), else its session's cwd.
   */
  /** The file a printed path names on this terminal's host: the host decides, else this window's guess. */
  async function resolvePrinted(match: PathMatch): Promise<string> {
    const smId = block.routeManager(block.processId);
    const base = desktopStore.getExecutionRenderState(props.executionId)?.cwd ?? sessionManagerStore.getCwd(smId) ?? props.cwd;
    let target = resolveAgentPath(match.path, base);
    // A relative path is relative to the program that printed it, which may stand somewhere other
    // than the terminal started (an agent working in another repo): the host decides which file it
    // names, from where each process in the terminal is working. An older daemon, or no answer,
    // keeps this window's guess.
    if (!isAbsolutePath(match.path) && smId) {
      const outcome = await tryRequest<{ path?: string | null; exists?: boolean }>('process:resolve-path', {
        sessionManagerId: smId, processId: block.processId, path: match.path, fallbackCwd: base ?? undefined
      }, { timeoutMs: 5_000 });
      if (outcome.ok && outcome.value.exists && outcome.value.path) target = outcome.value.path;
    }
    return target;
  }

  /**
   * `where`: 'panel' shows the file as a pane beside this terminal (a `viewer` process — a video plays
   * on while the user types here), 'folder' shows the folder it is in that way; else the overlay.
   */
  async function openPath(match: PathMatch, editor = false, where: 'overlay' | 'panel' | 'folder' = 'overlay') {
    const overlay = overlayManager?.activeOverlay;
    const smId = block.routeManager(block.processId);
    if (!overlay || !overlayManager) return;
    const owner = smId ? desktopStore.placeOfSession(smId) : null;
    const ownerId = owner?.shell?.processId ?? owner?.processId ?? null;
    const target = await resolvePrinted(match);
    if (!editor && where !== 'overlay') {
      const desktopId = owner?.desktopId ?? desktopStore.activeDesktopId;
      const path = where === 'folder' ? parentDirectory(target) || target : target;
      if (desktopId) viewerPanels.open(desktopId, path, { owner: ownerId, ...(owner ? { beside: owner.processId } : {}) });
      return;
    }
    if (editor) {
      overlayManager.openEditor(overlay, target, {
        ownerProcessId: ownerId,
        ...(match.line !== undefined ? { line: match.line } : {}),
        ...(match.column !== undefined ? { column: match.column } : {})
      });
    } else {
      overlayManager.openViewer(overlay, target, { ownerProcessId: ownerId });
    }
  }

  /** What this terminal can do with a path it printed (link-actions.ts), and doing it. */
  function pathMenuContext(): PathMenuContext {
    const smId = block.routeManager(block.processId);
    return {
      surface: {
        surface: 'desktop',
        canType: !deps.readonly && !block.exited && !props.completed,
        hasOverlays: !!overlayManager,
        hasPanels: !!overlayManager,
        canSave: !!smId,
        hasFileTree: !!smId
      },
      perform: (action, link) => performPathAction(action, link)
    };
  }

  async function performPathAction(action: LinkActionId, link: Extract<MenuLink, { kind: 'path' }>) {
    const match: PathMatch = { path: link.path, start: 0, end: link.path.length,
      ...(link.line !== undefined ? { line: link.line } : {}), ...(link.column !== undefined ? { column: link.column } : {}) } as PathMatch;
    const smId = block.routeManager(block.processId);
    switch (action) {
      case 'open-viewer': return openPath(match);
      case 'open-viewer-panel': return openPath(match, false, 'panel');
      case 'open-folder-panel': return openPath(match, false, 'folder');
      case 'open-editor': return openPath(match, true);
      case 'copy-path':
        await navigator.clipboard?.writeText(link.path).catch(() => {});
        return;
      case 'insert-path':
        // Typed as printed: a path the scanner finds has no spaces or quotes, so it needs none.
        if (block.pty && !block.destroyed) { block.pty.terminal.paste(link.path + ' '); block.pty.terminal.focus(); }
        return;
      case 'save-local': {
        // The file the viewer would open: resolved the same way (the host first, then where this terminal stands).
        const outcome = await saveToComputer({ path: await resolvePrinted(match) }, smId);
        if (outcome) notificationStore.showToast('Saved to this computer', outcome, 'success');
        return;
      }
      case 'reveal': {
        if (!smId) return;
        const request = fileTreeReveal.reveal(smId, await resolvePrinted(match));
        // The tree shown may be another session's, which no node of answers: say so rather than nothing.
        setTimeout(() => {
          if (fileTreeReveal.current?.seq !== request.seq) return;
          fileTreeReveal.settle(request);
          notificationStore.showToast('Not in the file tree', 'The file tree shows another terminal\'s folder. Open the file tree from this terminal\'s desktop.', 'info');
        }, 4_000);
        return;
      }
    }
  }

  function linkContext() {
    return {
      // Shift+click (or a middle click) opens it as a panel beside this terminal, as for a web page.
      ...(overlayManager ? { onPath: (match: PathMatch, event: MouseEvent) => { void openPath(match, false, event?.shiftKey || event?.button === 1 ? 'panel' : 'overlay'); } } : {}),
      onLink: (uri: string, event: MouseEvent) => { void openLink(uri, linkOrigin(), targetFromModifiers(event)); },
      onLinkMenu: (uri: string, at: { x: number; y: number }) => linkMenu.show(uri, linkOrigin(), at),
      onPathMenu: (match: PathMatch, at: { x: number; y: number }) => linkMenu.showPath(menuLinkOf(match), pathMenuContext(), at),
      asker: () => block.processId,
      onLinksRequested: (rows: string[], at: { x: number; y: number }) => showScreenLinks(rows, at)
    };
  }

  function showScreenLinks(rows: string[], at: { x: number; y: number }, returnFocus?: HTMLElement | null) {
    const links = overlayManager ? linksOnRows(rows) : linksOnScreen(rows).map((url) => ({ kind: 'url', url }) as MenuLink);
    if (links.length > 0) linkMenu.pick(links, linkOrigin(), at, returnFocus ?? undefined, pathMenuContext());
    else notificationStore.showToast('No links on screen', 'This terminal shows no web addresses or file paths right now.', 'info');
  }

  /** The links button (touch-first displays: no hover, no right click): the screen's links, then their menu. */
  function linksButton(event: MouseEvent) {
    if (!block.pty) return;
    const r = (event.currentTarget as HTMLElement).getBoundingClientRect();
    showScreenLinks(visibleRows(block.pty.terminal, deps.textShown), { x: r.left, y: r.bottom }, event.currentTarget as HTMLElement);
  }

  /** A link in the text view opens the way the canvas's do (linkContext). */
  function openTextLink(event: MouseEvent) {
    const link = linkAt(event);
    if (!link) return;
    event.preventDefault();
    event.stopPropagation();
    if (link.piece.href) void openLink(link.piece.href, linkOrigin(), targetFromModifiers(event));
    else void openPath(link.piece.path!);
  }
  function textLinkMenu(event: MouseEvent) {
    const link = linkAt(event);
    if (!link) return;
    event.preventDefault();
    event.stopPropagation();
    const at = { x: event.clientX, y: event.clientY };
    if (link.piece.href) linkMenu.show(link.piece.href, linkOrigin(), at);
    else linkMenu.showPath(menuLinkOf(link.piece.path!), pathMenuContext(), at, link.el);
  }

  return {
    linkContext, linksButton, openTextLink, textLinkMenu
  };
}

export type Links = ReturnType<typeof createLinks>;

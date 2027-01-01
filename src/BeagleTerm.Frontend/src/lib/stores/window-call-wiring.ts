/**
 * Wires the `window:call` handlers (window-command-handlers.ts) to the real stores and the bus.
 *
 * Started from window-start.ts rather than beside `browserPanelStore.start` in desktop-placement.ts: the
 * editor, viewer and chat verbs act through the overlay manager, which is a component context
 * created in App.svelte, and the desktop store must not import the overlay manager (it imports the
 * desktop store).
 */
import { flushSync } from 'svelte';
import { on, send } from './messages';
import { desktopStore } from './desktop.svelte';
import { processConnectionKey } from './connection.svelte';
import { processStore } from './process.svelte';
import { environmentStore } from './environment.svelte';
import { widgetPanelStore } from './widget-panels.svelte';
import { panelKinds } from './widget-panel-kinds.svelte';
import { browserPanelStore } from './browser-panels.svelte';
import { viewerPanels } from './viewer-panels';
import { viewerSourceForHostKey } from './viewer-host-lookup';
import { openHttpPanel } from './http-panel';
import { dockStore } from './dock.svelte';
import { attentionStore } from './attention.svelte';
import { centerFocus } from './center-focus.svelte';
import { editRounds } from './edit-rounds.svelte';
import { chatActivityState } from './ai-chat.svelte';
import type { DesktopOverlayState } from './desktop-overlay.svelte';
import type { OverlayManager } from './overlay-manager.svelte';
import { createWindowCommandDomains, type WindowCommandDeps, type WindowOverlay } from './window-command-handlers';
import { subscribeWindowCalls, type WindowCall, type WindowResult } from './window-calls';

/** Starts answering `window:call`. Returns the unsubscribe. */
export function startWindowCalls(overlays: OverlayManager): () => void {
  // The handlers only ever hold overlay states the manager handed out, so this cast is identity.
  const real = (o: WindowOverlay) => o as DesktopOverlayState;

  const deps: WindowCommandDeps = {
    desktops: () => desktopStore.desktops,
    activeDesktopId: () => desktopStore.activeDesktopId,
    hostOf: (p) => processConnectionKey(p),
    sessionManagerOfDaemonProcess: (id) => processStore.getProcess(id)?.sessionManagerId || undefined,
    repoOf: (p) => {
      const info = environmentStore.getSessionInfo(p.sessionId);
      return info?.repo?.state === 'repo' && info.repo.root ? info.repo.root : info?.cwd || null;
    },
    overlayOf: (desktopId) => overlays.overlayStates.get(desktopId),
    answersRound: (desktopId, path) => editRounds.answers(desktopId, path),
    ensureOverlay: (desktopId) => overlays.getOrCreateOverlay(desktopId),
    overlays: {
      openEditor: (o, path, opts) => overlays.openEditor(real(o), path, opts),
      closeEditor: (o) => overlays.closeEditor(real(o)),
      updateEditorBuffer: (o, content, dirty) => overlays.updateEditorBuffer(real(o), content, dirty),
      editorController: (o) => overlays.editorController(real(o)),
      openViewer: (o, path, { hostKey, ...opts }) =>
        overlays.openViewer(real(o), path, { ...opts, host: viewerSourceForHostKey(hostKey) ?? null }),
      closeViewer: (o, opts) => overlays.closeViewer(real(o), opts),
      handlePtyRequest: (o, event, opts) => overlays.handlePtyRequest(real(o), event, opts)
    },
    panels: {
      panelsFor: (desktopId) => widgetPanelStore.panelsFor(desktopId),
      open: (desktopId, kind, target, args, owner) => widgetPanelStore.open(desktopId, kind, target, args, owner),
      refresh: (desktopId, panelId) => widgetPanelStore.refresh(desktopId, panelId),
      close: (desktopId, panelId) => widgetPanelStore.close(desktopId, panelId),
      openHttp: (desktopId, sessionManagerId, request, response, owner) =>
        openHttpPanel(desktopId, sessionManagerId, request, response, owner)
    },
    panelKinds: {
      get kinds() {
        return panelKinds.kinds;
      },
      opensBare: (kind) => panelKinds.refillRequest(kind, null) !== null
    },
    browsers: { panelsFor: (desktopId) => browserPanelStore.panelsFor(desktopId) },
    viewerPanels: {
      open: (desktopId, path, { hostKey, ...opts }) =>
        viewerPanels.open(desktopId, path, { ...opts, host: viewerSourceForHostKey(hostKey) ?? null }),
      close: (desktopId, processId) => desktopStore.killProcess(desktopId, processId)
    },
    dock: {
      dockedFor: (desktopId) => dockStore.dockedFor(desktopId),
      columnsFor: (desktopId) => dockStore.columnsFor(desktopId),
      columnOf: (desktopId, processId) => dockStore.columnOf(desktopId, processId),
      moveToColumn: (desktopId, processId, columnId) => dockStore.moveToColumn(desktopId, processId, columnId),
      get visible() {
        return dockStore.visible;
      },
      open: () => dockStore.open(),
      toggleVisible: () => dockStore.toggleVisible()
    },
    chatState: (slot) => chatActivityState(slot.session, Date.now()),
    // A capture's switch away and back: the user's keyboard is held, not moved (focus.md §c).
    quietSwitch: (desktopId) => centerFocus.noteQuietSwitch(desktopId),
    // desktop-sync's rule for `bctl desktop focus`: switch only when the window already has
    // focus; otherwise light the tab, so a script never takes the keyboard.
    focus: (desktopId, processId) => {
      if (typeof document !== 'undefined' && document.hasFocus()) {
        desktopStore.remote.focus(desktopId, processId);
        return true;
      }
      const name = desktopStore.desktops.find((d) => d.id === desktopId)?.name ?? '';
      attentionStore.request(desktopId, 'window-call', 'Asked for from another terminal', { durable: false, desktopName: name });
      return false;
    }
  };

  return subscribeWindowCalls(createWindowCommandDomains(deps), {
    on: (type, handler) => on<WindowCall>(type, handler),
    send: (type, payload) => send<WindowResult>(type, payload),
    // The handlers write $state from a WebSocket callback: paint it now (flush-sync rule).
    afterEach: () => flushSync()
  });
}

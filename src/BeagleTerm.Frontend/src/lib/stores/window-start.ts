import { startSendRefusals } from '$lib/stores/send-refusals';
import { flushSync } from 'svelte';
import { startProcessLook } from '$lib/stores/process-look.svelte';
import { startProcessPlaces } from '$lib/stores/process-places.svelte';
import { startInputMode } from '$lib/stores/input-mode.svelte';
import { setFocusTrapFallback } from '$lib/utils/focus-trap';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { attentionStore } from '$lib/stores/attention.svelte';
import { processActivity } from '$lib/stores/process-activity.svelte';
import { createProcessAttention } from '$lib/stores/process-attention';
import { turnOutcomes } from '$lib/stores/turn-outcomes.svelte';
import { createBrowserOpen, installWindowOpenGuard, reachUrl, type EnsuredPort, type UrlRequestedPayload } from '$lib/stores/browser-open';
import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
import { request, tryRequest } from '$lib/stores/rpc';
import { installLinkHandling } from '$lib/stores/link-open.svelte';
import { dockStore } from '$lib/stores/dock.svelte';
import { leaderStore } from '$lib/stores/leader.svelte';
import { slotWaitStore } from '$lib/stores/slot-waits.svelte';
import { replaceFlows } from '$lib/stores/replace-flows.svelte';
import { taskOrderStore } from '$lib/stores/task-order.svelte';
import { claudeAccounts } from '$lib/stores/claude-accounts.svelte';
import { localHolder } from '$lib/stores/local-holder.svelte';
import { localServer } from '$lib/stores/local-server.svelte';
import { liveUpgradeStore } from '$lib/stores/live-upgrade.svelte';
import { authPromptStore } from '$lib/stores/auth-prompts.svelte';
import { planView } from '$lib/stores/plan-view.svelte';
import { unplacedStore } from '$lib/stores/unplaced.svelte';
import { reportDialog } from '$lib/stores/report-dialog.svelte';
import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
import { telemetryStore } from '$lib/stores/telemetry.svelte';
import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
import { registerAssistSearch } from '$lib/components/assist/assist-search';
import { registerAppSearch } from '$lib/utils/app-search';
import { registerUiActionSearch } from '$lib/stores/ui-actions-palette';
import type { PowerActionId } from '$lib/utils/power-actions';
import { defaultOpenTarget } from '$lib/stores/browser-preferences.svelte';
import { preferences } from '$lib/stores/preferences.svelte';
import { portForwardStore } from '$lib/stores/port-forward.svelte';
import { transferStore } from '$lib/stores/transfer.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { environmentStore } from '$lib/stores/environment.svelte';
import { ptyStore } from '$lib/stores/pty.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { modelHistoryStore } from '$lib/stores/model-history.svelte';
import { settingsStore } from '$lib/stores/settings.svelte';
import { connectionStore } from '$lib/stores/connection.svelte';
import { hostRecovery } from '$lib/stores/host-recovery.svelte';
import { hostNames, PREF_KEY_HOST_NAMES } from '$lib/stores/host-names.svelte';
import { hostIdentity, PREF_KEY_HOST_COMPUTERS } from '$lib/stores/host-identity.svelte';
import { loadUiPrefs } from '$lib/stores/ui-prefs';
import { pluginRegistry } from '$lib/stores/plugins.svelte';
import { sessionStore } from '$lib/stores/session.svelte';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processStore as smProcessStore } from '$lib/stores/process.svelte';
import { capabilityRegistry } from '$lib/stores/capabilities.svelte';
import { fileTreeStore } from '$lib/stores/filetree.svelte';
import { on, send as sendMessage } from '$lib/stores/messages';
import { applyWindowCommand, type WindowCommand } from '$lib/stores/window-commands';
import { startWindowCalls } from '$lib/stores/window-call-wiring';
import { bindTalkChats } from '$lib/stores/project-talk-open';
import { startDesktopSync } from '$lib/stores/desktop-sync';
import { hostLinks } from '$lib/stores/host-links.svelte';
import { hostKeyOfRouteId } from '$lib/utils/connection';
import type { OverlayManager } from './overlay-manager.svelte';

interface WindowStart {
  /** Whether the saved layout is restored. */
  restore: boolean;
  /** Go to's ways of leaving. */
  power(id: PowerActionId): void;
  overlayManager: OverlayManager;
}

/** Starts the window's stores and what connects them, in this order. Returns the end of it all. */
export function startWindow(opts: WindowStart): () => void {
  registerAssistSearch();
  registerAppSearch({ openSettings: () => settingsDialog.open(), power: opts.power });
  registerUiActionSearch();
  void import('$lib/components/proof/proof-notices').then((m) => m.registerProofNotices()).catch(() => {});
  // A dialog that closes with nowhere to give focus back to hands it to the work (§3.6).
  setFocusTrapFallback(() => centerFocus.request(desktopStore.activeDesktopId));
  // The focus owner's window listeners: what had focus on each desktop, and keys typed while a
  // focus is still on its way (docs/features/focus.md).
  const uninstallFocusOwner = centerFocus.install(window);
  // Per-host recovery state, before anything that recovers against a host subscribes.
  const stopHostRecovery = hostRecovery.init({ lookupManager: (id) => sessionManagerStore.getSessionManager(id) });
  // The user's names for their hosts: loaded before anything is named, saved on each rename.
  const hostNamesLoad = new AbortController();
  const stopHostNames = hostNames.init({
    load: (apply) => {
      void loadUiPrefs([PREF_KEY_HOST_NAMES], (_k, value) => apply(value),
        { signal: hostNamesLoad.signal, label: 'host-names' });
    },
    save: (value) => sendMessage('ui:pref:set', { key: PREF_KEY_HOST_NAMES, value })
  });
  // The computers the backend named for each connection key, so a host the page is not
  // connected to (a pin, a notice) is still printed by its name.
  const stopHostIdentity = hostIdentity.init({
    load: (apply) => {
      void loadUiPrefs([PREF_KEY_HOST_COMPUTERS], (_k, value) => apply(value),
        { signal: hostNamesLoad.signal, label: 'host-computers' });
    },
    save: (value) => sendMessage('ui:pref:set', { key: PREF_KEY_HOST_COMPUTERS, value })
  });
  const stopLeader = leaderStore.initialize();
  desktopStore.initialize({ restore: opts.restore });
  environmentStore.initialize();
  // The toast's and the drawer's "Go to source" — resolved where the source is now.
  notificationStore.setSourceFocus({
    resolve: (n) => desktopStore.resolveNotificationTarget(n),
    // "Go to source" is the user asking to be shown it: the keyboard goes with them. It used to
    // stay on the toast, which then closed, leaving focus on the body.
    focus: (target) => {
      planView.close();
      desktopStore.focusNotificationTarget(target);
      centerFocus.request(target.desktopId);
    }
  });
  notificationStore.initialize();
  modelHistoryStore.initialize();
  dockStore.initialize();
  taskOrderStore.initialize();
  connectionStore.initialize();
  const stopSendRefusals = startSendRefusals();
  sessionStore.initialize();
  sessionManagerStore.initialize();
  capabilityRegistry.initialize();
  fileTreeStore.initialize();
  smProcessStore.initialize();
  portForwardStore.initialize();
  settingsStore.initialize();
  // Settings contributed by commands and widgets (`contributePreference`): read what is stored.
  preferences.ensureLoaded();
  pluginRegistry.initialize();
  // Every transfer's progress, its row and panel entries, its Cancel and its link-drop ending live
  // here. Nothing initialized it, so a download showed nothing while it ran and `run()` reported
  // a finished one as untracked.
  transferStore.initialize();
  // A terminal waiting for an agent slot (fleet allocation) shows the wait and a Cancel on its block.
  const stopSlotWaits = slotWaitStore.initialize();
  // Drain → Replace → Continue: a host whose server is replaced once idle holds new terminals; their blocks, the
  // Inbox and the host row show the phase. Read whole on load, so a reload mid-flow loses nothing.
  const stopReplaceFlows = replaceFlows.initialize();
  // This computer's session socket held by a daemon the window will not use (elevated / another session): say so.
  const stopLocalHolder = localHolder.initialize();
  // A Claude account running out: the card that offers the next one.
  const stopClaudeAccounts = claudeAccounts.initialize();
  const stopLocalServer = localServer.initialize();
  // A host's session server upgraded live with nothing cut off: a status on its badge, never a message.
  const stopLiveUpgrades = liveUpgradeStore.initialize();
  // Terminals raise attention like the agent chats do: `claude` typed at the command bar asks
  // and finishes on its tab too, whether it is a tile, a docked card or a block's terminal.
  const terminalAttention = createProcessAttention({
    locate: (id) => desktopStore.locateDaemonProcess(id),
    request: attentionStore.request,
    clear: attentionStore.clear,
    subscribe: processActivity.subscribe,
    ignored: (id) => processActivity.attentionOf(id)?.ignored === true,
    outcomes: turnOutcomes
  });
  terminalAttention.start();
  // What each connected host has for this window, with a tab on it or not.
  hostLinks.start();
  // What the user is looking at goes to each host as a fact; the daemon decides what a look reads (InboxRule).
  const stopProcessLook = startProcessLook();
  // Where each terminal was last seen working goes on its layout row, so it keeps its project while its host is down.
  const stopProcessPlaces = startProcessPlaces();
  // Touch or pointer by the last input (input-mode.svelte.ts): the tile headers' hit areas follow it.
  const stopInputMode = startInputMode();
  // Reading an ended turn settles it where it is kept, the daemon, so it does not return on the next reload.
  turnOutcomes.setSettler((o) => {
    // `at` names the outcome read: a turn that ended since is not settled with it.
    void tryRequest('process:settle-outcome', { processId: o.daemonProcessId, sessionManagerId: o.sessionManagerId, at: o.at });
  });
  // A program on a host opened a web page (bctl as $BROWSER): forward its localhost port when
  // the host needs it, then open it in the user's browser or a browser panel — the request's own
  // target if it names one, else the user's "Open web pages in" setting (decided in browser-open.ts).
  // A page, a card or a notice names its host; a port is forwarded by a session on it.
  const ensureBrowserPort = (sessionManagerId: string, remotePort: number) => {
    const host = hostKeyOfRouteId(sessionManagerId);
    return request<EnsuredPort>('forward:ensure',
      { sessionManagerId: (host && hostLinks.managerOn(host)) ?? sessionManagerId, remotePort }, { timeoutMs: 30_000 });
  };
  const browserOpen = createBrowserOpen({
    subscribe: (handler) => on('process:urlRequested', (p) => handler(p as UrlRequestedPayload)),
    ensurePort: ensureBrowserPort,
    openExternal: async (url) => { await request('browser:openExternal', { url }); },
    // Which panel and beside whom is the daemon's decision; with none (an in-app link), the desktop given.
    openPanel: async (url, where) => {
      if (where.reusePanelId || where.besideProcessId) await browserPanelStore.show(url, where);
      else await browserPanelStore.open(where.desktopId, url);
    },
    defaultTarget: defaultOpenTarget,
    desktopFor: (processId) =>
      (processId ? desktopStore.locateDaemonProcess(processId)?.desktopId : undefined)
        ?? desktopStore.activeDesktopId ?? undefined,
    sessionManagerOf: (sourceId) => desktopStore.sessionManagerOfSource(sourceId),
    notify: (title, body, severity) => notificationStore.showToast(title, body, severity)
  });
  browserOpen.start();
  // A terminal's `bctl open --panel` / `browser open|navigate` (window.call, its caller proven by
  // token): the panel goes on that terminal's desktop and loads the port this machine can reach,
  // forwarded exactly as a $BROWSER open is (reachUrl).
  const unwireBrowserPlacement = browserPanelStore.setCallerPlacement({
    paneOf: (processId) => desktopStore.locateDaemonProcessPane(processId),
    reach: (url, processId) => reachUrl(url, desktopStore.sessionManagerOfSource(processId), ensureBrowserPort)
  });
  // Every HTML link in the window: click, modifiers, middle click, right click, Menu key.
  const uninstallLinks = installLinkHandling(document);
  // And every window.open: a library's own link handling is routed the same way.
  const uninstallOpenGuard = installWindowOpenGuard(window);

  const unsubs = [
    // These handlers run from the WebSocket, outside any Svelte event: each $state write is
    // followed by a bare flushSync() so it paints now rather than on the next unrelated event
    // (flush-sync rule — mutate first, then flush, so the write also happens under vitest).
    on<WindowCommand>('window:command', (payload) => {
      const why = applyWindowCommand(payload, {
        desktops: () => desktopStore.desktops,
        activeDesktopId: () => desktopStore.activeDesktopId,
        renameProcess: desktopStore.renameProcess,
        splitWith: desktopStore.splitWith,
        closeSplit: desktopStore.closeSplit,
        openReport: () => reportDialog.show(),
        openFeedback: (text) => feedbackDialog.show(text)
      });
      if (why) console.warn('[window:command]', why);
      flushSync();
    }),
    // Credential and replace-the-server questions (auth-prompts.svelte.ts).
    ...authPromptStore.subscribe(),
    // What other clients (a CLI on any host, another window) did to the desktops (desktop-sync.ts).
    startDesktopSync(),
    // What a CLI or agent on any host asks of the window's editor, viewer, panels, chats and
    // dock (`window:call`, window-call-wiring.ts).
    startWindowCalls(opts.overlayManager),
    // The chats "Plan work" opens for a project.
    bindTalkChats(opts.overlayManager),
    // Usage statistics: the backend's answer, and the first-run card while it says "ask".
    telemetryStore.start(),
    // Terminals on no desktop: the Inbox lists the ones waiting on you, dock open or not.
    unplacedStore.start()
  ];

  // Jobs are listed per manager as each connects (background-jobs.svelte.ts); the `job:list` replies
  // reach the handler above.
  authPromptStore.resync();

  return () => {
    stopLeader();
    uninstallFocusOwner();
    terminalAttention.stop();
    hostLinks.stop();
    browserOpen.stop();
    unwireBrowserPlacement();
    uninstallLinks();
    uninstallOpenGuard();
    unsubs.forEach((u) => u());
    ptyStore.cleanup();
    desktopStore.cleanup();
    stopHostRecovery();
    stopSendRefusals();
    hostNamesLoad.abort();
    stopHostNames();
    stopHostIdentity();
    stopSlotWaits();
    stopReplaceFlows();
    stopLocalHolder();
    stopClaudeAccounts();
    stopLocalServer();
    stopLiveUpgrades();
    stopProcessLook();
    stopProcessPlaces();
    stopInputMode();
    sessionStore.cleanup();
    sessionManagerStore.cleanup();
    smProcessStore.cleanup();
    capabilityRegistry.cleanup();
    fileTreeStore.cleanup();
    settingsStore.cleanup();
    pluginRegistry.cleanup();
    dockStore.cleanup();
    taskOrderStore.cleanup();
    notificationStore.destroy();
    transferStore.destroy();
  };
}

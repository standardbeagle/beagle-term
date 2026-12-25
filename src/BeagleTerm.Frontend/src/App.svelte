<script module lang="ts">
  // Features add their own commands to the leader's tree (leader/tree.ts `contributeLeaderGroup`).
  import.meta.glob('./lib/components/*/leader-entry.ts', { eager: true });
</script>

<script lang="ts">
  import { startSendRefusals } from '$lib/stores/send-refusals';
  import { loadAddWork, loadSettingsOverlay, loadPlanHost, loadProjectPanel } from '$lib/components/lazy-components';
  import { onMount, tick, flushSync, untrack } from 'svelte';
  import { closeDesktopQuestion } from '$lib/utils/desktop-menu';
  import { startProcessLook } from '$lib/stores/process-look.svelte';
  import { startProcessPlaces } from '$lib/stores/process-places.svelte';
  import { startInputMode } from '$lib/stores/input-mode.svelte';
  import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
  import { setFocusTrapFallback } from '$lib/utils/focus-trap';
  import { menuKeys } from '$lib/utils/menu-keys';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { openNode } from '$lib/utils/rail-open';
  import { workFocusOf, type ActivateRef } from '$lib/utils/rail-nodes';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { isTerminalEscapeChord, isTerminalFocused, shouldYieldToTerminal } from '$lib/utils/terminal-focus';
  import { attentionStore } from '$lib/stores/attention.svelte';
  import { processActivity } from '$lib/stores/process-activity.svelte';
  // Self-starting: each terminal's unread messages, as its daemon counts them.
  import '$lib/stores/process-messages.svelte';
  import { createProcessAttention } from '$lib/stores/process-attention';
  import { turnOutcomes } from '$lib/stores/turn-outcomes.svelte';
  import { createBrowserOpen, installWindowOpenGuard, reachUrl, type EnsuredPort, type UrlRequestedPayload } from '$lib/stores/browser-open';
  import { browserPanelStore } from '$lib/stores/browser-panels.svelte';
  import { request, tryRequest } from '$lib/stores/rpc';
  import OverlayStack from '$lib/components/OverlayStack.svelte';
  import StatusBar from '$lib/components/StatusBar.svelte';
  import BuildChip from '$lib/components/BuildChip.svelte';
  import { buildStatusStore } from '$lib/stores/build-status.svelte';
  import TransfersTray from '$lib/components/TransfersTray.svelte';
  import EnvVarsPanel from '$lib/components/EnvVarsPanel.svelte';
  import ModulesPanel from '$lib/components/ModulesPanel.svelte';
  import PluginsPanel from '$lib/components/PluginsPanel.svelte';
  import NotificationToast from '$lib/components/NotificationToast.svelte';
  import ClaudeAccountCard from '$lib/components/ClaudeAccountCard.svelte';
  import LinkMenu from '$lib/components/LinkMenu.svelte';
  import { fileTreeReveal } from '$lib/stores/file-tree-reveal.svelte';
  import { installLinkHandling } from '$lib/stores/link-open.svelte';
  import DockSidebar from '$lib/components/DockSidebar.svelte';
  import ProcessDragGhost from '$lib/components/ProcessDragGhost.svelte';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { createEndedLeave } from '$lib/stores/ended-leave';
  import { userPresent } from '$lib/stores/user-present.svelte';
  import { DOCK_VIEWS, DOCK_VIEW_LABEL } from '$lib/utils/dock-columns';
  import { entrySelection } from '$lib/utils/dock-nav';
  import { leaderStore } from '$lib/stores/leader.svelte';
  import { contributedRun } from '$lib/leader/tree';
  import LeaderMenu from '$lib/components/leader/LeaderMenu.svelte';
  import LeaderCheatSheet from '$lib/components/leader/LeaderCheatSheet.svelte';
  import LeaderReoptimize from '$lib/components/leader/LeaderReoptimize.svelte';
  import { closeActFor } from '$lib/stores/process-close';
  import { activateSearchHit } from '$lib/utils/search-activate';
  import { assistTourControl } from '$lib/components/assist/assist-tour.svelte';
  import { xrayEnabled } from '$lib/stores/object-preferences.svelte';
  import { processTitle } from '$lib/stores/process-title';
  import { daemonFolderOf } from '$lib/stores/process-identity';
  import { slotWaitStore } from '$lib/stores/slot-waits.svelte';
  import { replaceFlows } from '$lib/stores/replace-flows.svelte';
  import { taskOrderStore } from '$lib/stores/task-order.svelte';
  import ProcessPicker from '$lib/components/ProcessPicker.svelte';
  import GotoOverlay from '$lib/components/GotoOverlay.svelte';
  import AgentSummary from '$lib/components/AgentSummary.svelte';
  import type { GotoState } from '$lib/utils/goto-entries';
  import { inboxStore } from '$lib/stores/inbox.svelte';
  import { currentCodeProject } from '$lib/utils/code-project';
  import { ensureBuiltinSearchSources } from '$lib/utils/code-search-source';
  import DesktopOverview from '$lib/components/DesktopOverview.svelte';
  import ConnectionAutocomplete from '$lib/components/ConnectionAutocomplete.svelte';
  import ActionBar from '$lib/components/ActionBar.svelte';
  import DesktopSidebar from '$lib/components/DesktopSidebar.svelte';
  import ErrorFallback from '$lib/components/ErrorFallback.svelte';
  import IsolatedRegion from '$lib/components/IsolatedRegion.svelte';
  import { recordDiagnostic } from '$lib/utils/client-diagnostics';
  import StoreDebug from '$lib/components/StoreDebug.svelte';
  import { commandInputTakesF1 } from '$lib/utils/command-help-key';
  import KeybindingsHelp from '$lib/components/KeybindingsHelp.svelte';
  import CredentialPromptHost from '$lib/components/CredentialPromptHost.svelte';
  import ConfirmReplaceServerDialog from '$lib/components/ConfirmReplaceServerDialog.svelte';
  import ShutdownDesktopDialog from '$lib/components/ShutdownDesktopDialog.svelte';
  import ReplaceServerChoiceDialog from '$lib/components/ReplaceServerChoiceDialog.svelte';
  import { replaceChoice } from '$lib/stores/replace-choice.svelte';
  import { claudeAccounts } from '$lib/stores/claude-accounts.svelte';
  import { localHolder } from '$lib/stores/local-holder.svelte';
  import { localServer } from '$lib/stores/local-server.svelte';
  import { liveUpgradeStore } from '$lib/stores/live-upgrade.svelte';
  import SecretConsentDialog from '$lib/components/SecretConsentDialog.svelte';
  import WebDeviceApprovalDialog from '$lib/components/WebDeviceApprovalDialog.svelte';
  import {
    serverReplacePromptStore, REPLACE_ANSWER_AFTER_WARNING, REPLACE_ANSWER_WHEN_IDLE, REPLACE_ANSWER_YES
  } from '$lib/stores/server-replace-prompt.svelte';
  import { interruptions } from '$lib/stores/interruptions.svelte';
  import { authPromptStore } from '$lib/stores/auth-prompts.svelte';
  import { subscribeIframeRouting } from '$lib/stores/iframe-routing';
  import AttachSessionDialog from '$lib/components/AttachSessionDialog.svelte';
  import CommandFormOverlay from '$lib/components/forms/CommandFormOverlay.svelte';
  import MessagesPopover from '$lib/components/marks/MessagesPopover.svelte';
  import InterviewPopup from '$lib/components/surfaces/interview/InterviewPopup.svelte';
  import QuestionsPill from '$lib/components/QuestionsPill.svelte';
  import QuestionQueueDialog from '$lib/components/QuestionQueueDialog.svelte';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import FleetPanel from '$lib/components/fleet/FleetPanel.svelte';
  import { fleetPanel } from '$lib/stores/fleet-allocation.svelte';
  import { projectPanel } from '$lib/stores/project-summary.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import { showTerminal } from '$lib/stores/show-terminal';
  import { unplacedStore } from '$lib/stores/unplaced.svelte';
  import type { FleetAgent } from '$lib/types/fleet';
  import ReportProblem from '$lib/components/ReportProblem.svelte';
  import ClipboardPrompt from '$lib/components/ClipboardPrompt.svelte';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
  import { telemetryStore } from '$lib/stores/telemetry.svelte';
  import FeedbackDialog from '$lib/components/FeedbackDialog.svelte';
  import TelemetryConsentCard from '$lib/components/TelemetryConsentCard.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  // Contributes the terminal's settings so they are listed before the first (lazy) terminal opens.
  import '$lib/stores/terminal-preferences.svelte';
  import '$lib/stores/object-preferences.svelte';
  import '$lib/stores/assist-preferences.svelte';
  import AssistTour from '$lib/components/assist/AssistTour.svelte';
  import { registerAssistSearch } from '$lib/components/assist/assist-search';
  import { registerAppSearch } from '$lib/utils/app-search';
  import { registerUiActionSearch } from '$lib/stores/ui-actions-palette';
  import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
  import { questionFromRun } from '$lib/utils/ui-actions';
  import { POWER_ACTIONS, type PowerActionId } from '$lib/utils/power-actions';
  import AppMenu from '$lib/components/AppMenu.svelte';
  import { DOCS_URL, type AppMenuActId } from '$lib/utils/app-menu';
  import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
  import { defaultOpenTarget } from '$lib/stores/browser-preferences.svelte';
  import { preferences } from '$lib/stores/preferences.svelte';
  import FileTree from '$lib/components/FileTree.svelte';
  import PortsDrawer from '$lib/components/PortsDrawer.svelte';
  import NoticeFrame from '$lib/components/NoticeFrame.svelte';
  import { portForwardStore } from '$lib/stores/port-forward.svelte';
  import { transferStore } from '$lib/stores/transfer.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { environmentStore } from '$lib/stores/environment.svelte';
  import { ptyStore } from '$lib/stores/pty.svelte';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import NewDesktopPrompt from '$lib/components/NewDesktopPrompt.svelte';
  import { newDesktop } from '$lib/stores/new-desktop.svelte';
  import { consoleStore, cliOf } from '$lib/stores/console.svelte';
  import { newTerminalPlaceFor, splitOptionsFor } from '$lib/stores/pane-actions';
  import { consoleMoves } from '$lib/stores/console-moves.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { modelHistoryStore } from '$lib/stores/model-history.svelte';
  import { keybindingsStore } from '$lib/stores/keybindings.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { routeRailKey } from '$lib/utils/rail-keys';
  import { settingsStore } from '$lib/stores/settings.svelte';
  import { connectionStore, desktopsOnConnection } from '$lib/stores/connection.svelte';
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
  import { createOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { on, send as sendMessage } from '$lib/stores/messages';
  import { applyWindowCommand, type WindowCommand } from '$lib/stores/window-commands';
  import { startWindowCalls } from '$lib/stores/window-call-wiring';
  import { startDesktopSync } from '$lib/stores/desktop-sync';
  import { hostLinks } from '$lib/stores/host-links.svelte';
  import { connectionKindFromString, hostKeyOfRouteId } from '$lib/utils/connection';
  import type { ConnectionEntry } from '$lib/utils/connection-autocomplete';
  import { connectedShellHosts, openWindowsShell } from '$lib/stores/windows-shells';

  // --- Panel toggles (the right rail's visibility is dockStore's) ---
  let showEnvVars = $state(false);
  /** The side panels in the order they were opened: in a narrow window they lie over each other, the last one in front. */
  type SidePanel = 'files' | 'env' | 'modules' | 'plugins' | 'ports';
  let panelOrder = $state<SidePanel[]>([]);
  const raisePanel = (p: SidePanel) => { panelOrder = [...untrack(() => panelOrder).filter((x) => x !== p), p]; };
  const panelLayer = (p: SidePanel) => Math.max(0, panelOrder.indexOf(p));
  $effect(() => { if (showFileTree) raisePanel('files'); });
  $effect(() => { if (showEnvVars) raisePanel('env'); });
  $effect(() => { if (showModules) raisePanel('modules'); });
  $effect(() => { if (showPlugins) raisePanel('plugins'); });
  $effect(() => { if (showPorts) raisePanel('ports'); });
  let showModules = $state(false);
  let showPlugins = $state(false);
  let showFileTree = $state(false);
  let showPorts = $state(false);
  // "Reveal in file tree" (a terminal link's menu) shows the tree; the tree then opens its way to the file.
  $effect(() => {
    // Raised also when it is open already: another panel may lie over it.
    if (fileTreeReveal.current) { showFileTree = true; raisePanel('files'); }
  });

  // The Modules panel is app-level chrome but its contents are one session's: the active
  // desktop's foreground process, the same session the file tree and ports drawer follow.
  const modulesSessionManagerId = $derived.by(() => {
    const desktop = desktopStore.activeDesktop;
    if (!desktop) return undefined;
    const fg = (desktop.foregroundProcessId
      ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId)
      : undefined) ?? desktop.processes[0];
    return fg?.sessionManagerId;
  });

  // --- Overlay manager (provides context to OverlayStack and descendants) ---
  // A chat sent to the background lands on the dock, so bring the dock out of hiding.
  // Ended programs leave the dock and the rail by themselves; a failed one once the user has seen it (ended-leave.ts).
  const endedLeave = createEndedLeave({
    desktops: () => desktopStore.desktops,
    onScreen: (desktopId, processId) => !dockStore.isDocked(desktopId, processId)
      && (desktopStore.desktops.find((d) => d.id === desktopId)?.foregroundProcessId === processId || desktopStore.isPaneOf(desktopId, processId)),
    watched: (desktopId) => userPresent.present && desktopStore.activeDesktopId === desktopId,
    dismiss: (desktopId, processId) => { desktopStore.dismissProcess(desktopId, processId); }
  });
  $effect(() => userPresent.start());
  $effect(() => { endedLeave.sync(); });
  $effect(() => () => endedLeave.stop());

  const overlayManager = createOverlayManager(() => { dockStore.reveal(); });
  /** Every question waiting on the user, from every source: the pill and the queue read it. */
  const questions = questionsStore();
  // A question asked by a UI action this window ran a moment ago opens at once: the user just chose the action, and its
  // form is the next step (docs/features/ui-actions.md). Once per question; one the user closes stays in the queue.
  const openedForRun = new Set<string>();
  $effect(() => {
    const key = questionFromRun(questions.items, uiActionsStore.runs, Date.now(), openedForRun);
    if (!key) return;
    openedForRun.add(key);
    untrack(() => questions.show(key));
  });

  // New background work (a backgrounded command, a discovered job, a backgrounded PTY) does NOT
  // bring a put-away dock back: the dock shows itself when it holds something unless the user hid
  // it, and a hidden dock stays hidden until the user asks (dock.svelte.ts). The status bar's ⋯
  // carries a dot to say there is something there.

  // The attention store decides visibility from which desktop is the open tab, so it has to be
  // told when that changes: looking at a desktop puts its indicator down, and leaving one whose
  // agent is still waiting puts it back up. Passed in rather than read by the store so the store
  // keeps no view of the desktop list.
  $effect(() => {
    attentionStore.noteActiveDesktop(desktopStore.activeDesktopId);
  });

  // A desktop switch (tab, Ctrl+Tab, Ctrl+1..9, reattach) hands the keyboard to the new desktop's
  // foreground when it was in the old one's center or nowhere — never out of the rail or a field.
  $effect(() => {
    const id = desktopStore.activeDesktopId;
    untrack(() => centerFocus.noteActiveDesktop(id));
  });
  // A planning page lies over the desktop: going to another one takes it away.
  $effect(() => {
    const id = desktopStore.activeDesktopId;
    untrack(() => planView.noteDesktop(id));
  });

  let isEmptyDesktop = $derived(
    desktopStore.activeDesktop !== undefined && desktopStore.activeDesktop.processes.length === 0
  );

  // --- Sidebar collapse (exposed for the leader's sidebar command) ---
  let sidebarRef: DesktopSidebar | undefined = $state();
  let appMenuRef: AppMenu | undefined = $state();

  // --- Modal overlays (not per-desktop --- they are transient popups, not persistent overlay state) ---
  let showKeybindingsHelp = $state(false);
  /** The status bar's ⋯ menu: what the bar carried before it was pared down to state and the main entries. */
  let showMoreMenu = $state(false);
  let moreButton: HTMLButtonElement | undefined = $state();
  /** The foreground process's PowerShell, for the ⋯ menu's version line. */
  const foregroundEnv = $derived(environmentStore.getInfo(desktopStore.activeForegroundProcess?.sessionId));

  // The window's own life, owned by the host (AppHost): Exit leaves sessions running in the
  // daemon; Close all stops the local daemon too, so it asks first.
  /**
   * The connect-time replace question was answered: a straight yes is expected to restart what it ends; the two safe
   * replaces attach first and are shown as the replace they started (waiting for idle, or warned and counting down).
   */
  function noteConnectTimeReplace(keys: readonly string[], credential: string) {
    if (credential === REPLACE_ANSWER_YES) interruptions.expectReplacement(keys);
    else if (credential === REPLACE_ANSWER_WHEN_IDLE) for (const k of keys) connectionStore.noteReplaceChosen(k, 'idle');
    else if (credential === REPLACE_ANSWER_AFTER_WARNING) for (const k of keys) connectionStore.noteReplaceChosen(k, 'now');
  }

  /** One of the ways of leaving (power-actions.ts). A destructive one has been confirmed by the caller. */
  function runPowerAction(id: PowerActionId) {
    if (id === 'exit') sendMessage('app:exit', {});
    else if (id === 'close-all') sendMessage('app:closeAll', {});
    else if (id === 'reload') location.reload();
  }
  /** One of the app menu's acts (app-menu.ts). A confirmed act has been asked by the menu. */
  function runAppMenuAct(id: AppMenuActId) {
    const desktop = desktopStore.activeDesktop;
    switch (id) {
      case 'settings': settingsDialog.open(); break;
      case 'shortcuts': showKeybindingsHelp = true; break;
      case 'help': void tryRequest('browser:openExternal', { url: DOCS_URL }); break;
      case 'report': reportDialog.show(); break;
      case 'build': buildStatusStore.openPanel(); break;
      case 'feedback': feedbackDialog.show(); break;
      // The rail row's own Close and Shut down, for the desktop on screen.
      case 'desktop-close': if (desktop) desktopStore.closeDesktop(desktop.id); break;
      case 'desktop-shutdown':
        if (desktop) void desktopShutdowns.one(desktop);
        break;
      case 'reload': case 'exit': case 'close-all': runPowerAction(id); break;
    }
  }
  /** Go to's entry: asks exactly as the menu does before an act that ends work. */
  function powerFromPalette(id: PowerActionId) {
    const action = POWER_ACTIONS.find((a) => a.id === id);
    if (action?.confirm && !confirm(action.confirm)) return;
    runPowerAction(id);
  }
  let showProcessPicker = $state(false);
  let showGoto = $state(false);
  let gotoStates = $state<GotoState[]>([]);
  let gotoQuery = $state('');
  /** The Fleet panel's agent row: its terminal, wherever this window shows it. */
  function focusFleetAgent(agent: FleetAgent): boolean {
    if (!agent.processId) return false;
    const pane = desktopStore.locateDaemonProcessPane(agent.processId);
    if (!pane) return false;
    planView.close();
    desktopStore.setActiveDesktop(pane.desktopId);
    desktopStore.foregroundProcess(pane.desktopId, pane.processId);
    centerFocus.request(pane.desktopId, { executionId: pane.executionId });
    fleetPanel.close();
    return true;
  }

  /** The project panel's terminal and prompt rows: the terminal, put on this desktop when it is on none. */
  function focusProjectTerminal(processId: string): boolean {
    if (!showTerminal(processId)) return false;
    projectPanel.close();
    if (planView.isOpen) {
      // The panel was opened from a planning page, which hides the desktop: the terminal takes the keyboard once that is gone.
      planView.close();
      void tick().then(() => showTerminal(processId));
    }
    return true;
  }

  /** Go to and the desktop overview: the terminal or chat a row names, with the keyboard in it. */
  function openPlace(activate: ActivateRef) {
    openNode(activate, overlayManager);
    centerFocus.request(activate.desktopId, workFocusOf(activate));
  }
  function openGoto(states: GotoState[], query = '') { gotoStates = states; gotoQuery = query; showGoto = true; }
  /**
   * Ctrl+Alt+J: the next item that needs you, in Inbox order (spec v11 §3.8) — the same walk the
   * rail's pulse takes, so the shortcut, the pulse and the Inbox count cannot disagree.
   */
  async function jumpToBlocked() {
    // A question that appeared while the user was typing waited for them (center-focus claimDialog):
    // this is them asking for it.
    if (centerFocus.takeDeferredDialog()) return;
    const went = await sidebarRef?.goNextNeeding();
    if (went === false && inboxStore().eligible.length === 0) {
      notificationStore.showToast('Nothing needs you', 'Nothing is waiting on you on the desktops open here.', 'info');
    }
  }
  let showDesktopOverview = $state(false);
  let showConnectionPopup = $state(false);

  let showAttachSessionDialog = $state(false);

  // --- Terminal ref for focus management ---
  let terminalRef = $derived(overlayManager.activeOverlay?.terminalRef);

  // --- Connection handling ---
  /** The Connection picker: a popup, or on an empty desktop the one the desktop itself shows, which a planning page would hide. */
  function pickConnection() {
    if (isEmptyDesktop) planView.close();
    showConnectionPopup = true;
  }

  function handleSelectConnection(connection: ConnectionEntry) {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;
    showConnectionPopup = false;
    planView.close();
    if (connection.shell) {
      openWindowsShell(desktopId, connection.shell);
      return;
    }

    const kind = connectionKindFromString(connection.kind);
    if (kind === 'local') {
      desktopStore.createPowerShellProcess(desktopId);
    } else {
      desktopStore.createAndConnectProcess(desktopId, kind, connection.uri ?? '', connection.name, { byUser: true });
    }
    // The user chose it, so it has the keyboard from now on. Its input is disabled until the session is up; the
    // request holds what is typed meanwhile and hands it over (center-focus), where it used to go nowhere.
    centerFocus.request(desktopId);
  }

  async function handleRunCommand(command: string) {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;

    // Detect connection URIs (wsl://Distro, ssh://host, workspace://host, psremote://host)
    // and route them through the connection handler instead of raw execution.
    const uriMatch = command.match(/^(wsl|ssh|workspace|psremote):\/\/(.+)$/i);
    if (uriMatch) {
      const kind = uriMatch[1].toLowerCase();
      const name = uriMatch[2];
      handleSelectConnection({ kind, name, uri: command });
      return;
    }
    // "local" names the local target, as the URIs above name remote ones. It used to reach the
    // shell as a command and vanish with every other launcher command; now that those run, it
    // has to be recognised for what it is.
    if (/^local$/i.test(command)) {
      handleSelectConnection({ kind: 'local', name: 'local' });
      return;
    }

    showConnectionPopup = false;
    planView.close();

    // The tab this command is for, fixed now: the one in front, or — on an empty desktop — a
    // new local one whose id is minted here so the command can be addressed to it before it
    // exists.
    const desktop = desktopStore.activeDesktop;
    let target = desktopStore.captureExecutionTarget();
    if (!desktop || desktop.processes.length === 0) {
      const pid = crypto.randomUUID();
      target = { desktopId, processId: pid };
      try {
        // Same sequence as createPowerShellProcess(desktopId), awaited here so the tab is known
        // to exist before the command is queued against it — and so a failure is reported
        // against the command instead of leaving it to vanish.
        const result = await sessionManagerStore.createSessionManager('local', null, undefined, pid);
        if (!desktopStore.desktops.some((d) => d.id === desktopId)) {
          // The desktop was closed while the connect was out; nothing will ever use this session.
          sessionManagerStore.disconnect(result.sessionManagerId);
          desktopStore.reportDroppedCommand(command);
          return;
        }
        desktopStore.createPowerShellProcess(desktopId, result.sessionManagerId, pid);
      } catch (err: unknown) {
        notificationStore.showToast(
          'Connection failed',
          `"${command}" was not run: ${err instanceof Error ? err.message : String(err)}`,
          'error',
          { demand: 'Decide', groupKey: 'connection:failed', origin: { desktopId } }
        );
        return;
      }
    }
    if (!target) {
      desktopStore.reportDroppedCommand(command);
      return;
    }

    // Run it when THAT tab's session is up (see the pendingLaunches effect) — not after a fixed
    // delay, which fired long before a cold connect finished and dropped the command.
    // PTY routing is not consulted here: this dispatches the same plain execute it always did.
    pendingLaunches = [...pendingLaunches, { target, command }];
  }

  /**
   * Launcher commands waiting for the session of the tab they were launched into. A tab is ready
   * when it has a session id — the same gate the command input uses — and that takes seconds on
   * a cold connect.
   */
  let pendingLaunches = $state.raw<{ target: ExecutionTarget; command: string }[]>([]);

  $effect(() => {
    if (pendingLaunches.length === 0) return;
    const waiting: typeof pendingLaunches = [];
    for (const launch of pendingLaunches) {
      const proc = desktopStore.resolveExecutionTarget(launch.target);
      if (proc?.type === 'powershell' && !proc.sessionId) {
        // Its connect failed and the tab was kept (marked failed, with a retry — see
        // desktopStore's failPendingConnect, restore's connectProcess and process-state's
        // createAndConnectProcess). No session is on its way, so the command would wait here
        // for good: drop it, and say so — as a failed connection, since the tab is still there.
        // Read from the store that records the failure, which also re-runs this effect when
        // one is recorded.
        if (restoreStatus.connectFailure(proc.id)) {
          untrack(() => desktopStore.reportDroppedCommand(launch.command, 'connect-failed'));
          continue;
        }
        waiting.push(launch);
        continue;
      }
      // Ready: run it on that tab, wherever the user is now. Gone (its session failed to start
      // and the stub was removed, or the tab was closed): executeOn reports the dropped command.
      // Untracked — executing writes process state this effect must not subscribe to.
      untrack(() => {
        const sent = desktopStore.executeOn(launch.target, launch.command);
        // A tab that exists but takes no commands (a terminal tile in front): say so too.
        if (!sent && proc) desktopStore.reportDroppedCommand(launch.command);
      });
    }
    if (waiting.length !== pendingLaunches.length) pendingLaunches = waiting;
  });

  // The target dialog's `Connect to another machine…` is the Connection picker's Host box.
  consoleUi.setConnectOther(pickConnection);

  /**
   * New process (Shift+Alt+N, the leader's New terminal) with one CLI per desktop (docs/features/cli.md,
   * Decision 7): a terminal pane beside the CLI, running pwsh on the CLI's target machine in the folder its shell
   * there is in — never a second console. False when the desktop has no CLI yet (the Connection picker opens, as before).
   */
  function openTerminalPane(command = 'pwsh'): boolean {
    const desktop = desktopStore.activeDesktop;
    const cli = cliOf(desktop);
    if (!desktop || !cli) return false;
    planView.close();
    const target = consoleStore.targetOf(cli);
    const smId = consoleStore.sessionManagerOf(target, cli);
    const sm = smId ? sessionManagerStore.getSessionManager(smId) : undefined;
    const place = newTerminalPlaceFor(
      { sessionManagerId: smId, startCwd: target?.home ? cli.startCwd : undefined }, sm, (id) => sessionManagerStore.getCwd(id)
    );
    desktopStore.createPtyProcess(desktop.id, command, [], undefined, {
      name: command, byUser: true, ...place, beside: cli.id, split: splitOptionsFor('right')
    });
    return true;
  }

  /**
   * Ctrl+T / Ctrl+Shift+N (docs/features/cli.md, Decision 7): the desktop is made at once, its CLI starts on this
   * computer with its default shell, and a prompt asks only for a name. No machine question: the user retargets
   * from the CLI afterwards.
   */
  function newDesktopNow(): void {
    newDesktop.create();
  }
  function finishNamePrompt(name: string | null): void {
    if (!newDesktop.finish(name)) return;
    // The keyboard goes to the new CLI's entry either way: a skipped prompt costs one key.
    void tick().then(() => terminalRef?.focusInput());
  }

  // --- Keybinding dispatch ---
  function handleKeybindingAction(action: string) {
    const desktop = desktopStore.activeDesktop;
    switch (action) {
      case 'desktop:new': newDesktopNow(); break;
      case 'app:settings': settingsDialog.open(); break;
      case 'desktop:close':
        if (desktop) {
          if (desktop.processes.length > 0 && !confirm(closeDesktopQuestion(desktop.name, desktop.processes.length))) break;
          desktopStore.closeDesktop(desktop.id);
        }
        break;
      case 'desktop:prev': desktopStore.cycleDesktop(-1); break;
      case 'desktop:next': desktopStore.cycleDesktop(1); break;
      case 'desktop:cycle-next': desktopStore.cycleDesktop(1); break;
      case 'desktop:cycle-prev': desktopStore.cycleDesktop(-1); break;
      case 'dock:send': sendFrontToDock(); break;
      case 'dock:focus': focusDock(); break;
      case 'process:kill': desktopStore.killForegroundProcess(); break;
      case 'process:picker': showProcessPicker = true; break;
      case 'process:new': if (!openTerminalPane()) pickConnection(); break;
      case 'desktop:overview': showDesktopOverview = true; break;
      case 'goto:open': openGoto([]); break;
      case 'goto:blocked': void jumpToBlocked(); break;
      case 'shelf:jump':
        if (!terminalRef?.jumpToLive?.()) {
          notificationStore.showToast('Nothing out of view', 'Nothing running in this pane has scrolled out of sight.', 'info');
        }
        break;
      case 'console:running':
        if (!terminalRef?.openLiveList?.()) notificationStore.showToast('Nothing running', 'Nothing this console started is running, or the console is not in front.', 'info');
        break;
      case 'console:move':
        if (!terminalRef?.openMoveMenu?.()) notificationStore.showToast('Nothing to move', 'Focus a running terminal in the console, then press Ctrl+Alt+M.', 'info');
        break;
      case 'console:undo-move':
        if (!consoleMoves.undoLast()) notificationStore.showToast('Nothing to undo', 'The last move can be undone for 10 seconds.', 'info');
        break;
      case 'console:target':
        if (!consoleUi.openTarget()) {
          notificationStore.showToast('No console here', 'Bring the desktop\'s console to the front to change where commands run.', 'info');
        }
        break;
      case 'pane:split':
        if (desktopStore.activeDesktopId) {
          desktopStore.toggleSplit(desktopStore.activeDesktopId);
          // The user split it: the keyboard goes with the split (an agent's split does not ask).
          centerFocus.request(desktopStore.activeDesktopId);
        }
        break;
      case 'pane:next-tab': {
        const d = desktopStore.activeDesktopId;
        const front = desktopStore.activeForegroundProcess?.id;
        if (!d || !front || !paneTabs.cycle(d, front)) {
          notificationStore.showToast('No other tab', 'This pane shows only its command line: no panel is open in it.', 'info');
        }
        break;
      }
      case 'desktop:kill-all': desktopStore.killAllProcesses(); break;
      case 'sidebar:toggle-collapse': sidebarRef?.toggleCollapse(); break;
      case 'command:focus': terminalRef?.focusInput(); break;
      case 'rail:focus-toggle': toggleRailFocus(); break;
      case 'help:toggle': showKeybindingsHelp = !showKeybindingsHelp; break;
      case 'questions:open': {
        if (questions.count > 0) { questions.show(); break; }
        // No question: the notice column, when one is open, takes the keyboard (its panel keys).
        const column = document.querySelector<HTMLElement>('[data-testid="notice-column"]');
        if (column) column.focus();
        else notificationStore.showToast('All caught up', 'Nothing is waiting on you.', 'info');
        break;
      }
    }
    if (action.startsWith('console:machine-')) {
      void consoleUi.retarget(parseInt(action.slice('console:machine-'.length), 10));
    }
    if (action.startsWith('desktop:switch-')) {
      const n = parseInt(action.split('-')[1], 10);
      desktopStore.setActiveDesktopByIndex(n);
    }
  }

  // --- The leader (leader.svelte.ts; docs/features/leader-key.md) ---
  /**
   * What a command of the leader tree does. Where a chord already does it, this is the same handler;
   * the rest are the window's own acts, which the menus and Go to also reach.
   */
  function runLeaderAction(id: string) {
    leaderStore.record(id);
    const desktop = desktopStore.activeDesktop;
    switch (id) {
      case 'pane:focus-left': terminalRef?.movePaneFocusToward?.('ArrowLeft'); break;
      case 'pane:focus-right': terminalRef?.movePaneFocusToward?.('ArrowRight'); break;
      case 'pane:focus-up': terminalRef?.movePaneFocusToward?.('ArrowUp'); break;
      case 'pane:focus-down': terminalRef?.movePaneFocusToward?.('ArrowDown'); break;
      case 'pane:zoom': terminalRef?.toggleZoom?.(); break;
      case 'process:close':
        if (desktop?.foregroundProcessId) closeActFor(desktop.id, desktop.foregroundProcessId)?.run();
        break;
      case 'process:kill': {
        const front = desktop?.processes.find((p) => p.id === desktop.foregroundProcessId);
        if (front && confirm(`Kill "${processTitle(front)}"? This ends what it is running.`)) desktopStore.killForegroundProcess();
        break;
      }
      case 'desktop:kill-all':
        if (desktop && confirm(`Kill every process on "${desktop.name}"? This ends what they are running.`)) desktopStore.killAllProcesses();
        break;
      case 'desktop:shutdown': if (desktop) void desktopShutdowns.one(desktop); break;
      case 'agent:claude': if (!openTerminalPane('claude')) pickConnection(); break;
      case 'files:tree': showFileTree = !showFileTree; break;
      case 'files:ports': showPorts = !showPorts; break;
      case 'files:env': showEnvVars = !showEnvVars; break;
      case 'files:modules': showModules = !showModules; break;
      case 'plugins:open': showPlugins = !showPlugins; break;
      case 'build:open': buildStatusStore.openPanel(); break;
      case 'code:checks': void openCodePanel('checks'); break;
      case 'code:summary': void openCodePanel('codeSummary'); break;
      case 'code:modules': void openCodePanel('codeModules'); break;
      case 'assist:tour': assistTourControl.start(); break;
      case 'assist:xray': xrayEnabled.set(!xrayEnabled.value); break;
      case 'app:menu': appMenuRef?.openFromKeyboard(); break;
      case 'leader:cheatsheet': leaderStore.openCheatSheet(); break;
      case 'leader:reoptimize': leaderStore.proposeReoptimize(); break;
      case 'app:report': reportDialog.show(); break;
      case 'app:feedback': feedbackDialog.show(); break;
      case 'app:docs': void tryRequest('browser:openExternal', { url: DOCS_URL }); break;
      case 'app:reload': powerFromPalette('reload'); break;
      case 'app:exit': powerFromPalette('exit'); break;
      case 'app:close-all': powerFromPalette('close-all'); break;
      default: {
        // A contributed command brings its own act.
        const own = contributedRun(id);
        if (own) own();
        else handleKeybindingAction(id);
      }
    }
  }

  /** A panel of the active desktop's code project, as Go to opens it. */
  async function openCodePanel(kind: string) {
    const project = await currentCodeProject();
    if (!project) {
      notificationStore.showToast('No project here', 'Change to a folder with a project, then try again.', 'info');
      return;
    }
    activateSearchHit({ to: 'panel', kind, args: null }, project, overlayManager);
  }

  // --- The dock from the keyboard (keybindings.svelte.ts dock:send / dock:focus / `dock`) ---
  /**
   * Ctrl+Shift+D, and the leader's Send to dock: the terminal with the keyboard goes to the dock, else the one
   * in front (dock-chord.ts), and the keyboard goes to whatever is in front now (its input, terminal
   * or chat) — the docked one just left the screen, and focus must not be left on nothing. Nothing to
   * dock is said, never answered by moving something else. On finished output it clears instead.
   */
  function sendFrontToDock() {
    const focused = document.activeElement;
    const block = focused?.closest?.('.execution-block');
    const blockId = block?.getAttribute('data-execution-id') ?? null;
    const focusedTerminal = block?.querySelector('.inline-pty:not(.exited)') ? blockId : null;
    const outcome = desktopStore.sendToDock({
      cardProcessId: focused?.closest?.<HTMLElement>('.dock-card')?.dataset.processId ?? null,
      executionId: focusedTerminal ?? terminalRef?.frontTerminal?.() ?? null,
      blockId: focusedTerminal ? null : blockId
    });
    if (outcome.docked || outcome.cleared) centerFocus.request(outcome.desktopId);
    else notificationStore.showToast(outcome.title, outcome.detail, 'info', { groupKey: 'dock:send' });
  }

  /**
   * Ctrl+Shift+F: into the active desktop's dock, on its most recently docked card. Remembers
   * where the keyboard was so Esc goes back there. An empty dock only says so.
   */
  function focusDock() {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;
    // Only ids with a card: the dock record is reconciled against the desktop after render.
    const live = desktopStore.activeDesktop?.processes ?? [];
    const ids = dockStore.dockedFor(desktopId).filter((id) => live.some((p) => p.id === id));
    const active = document.activeElement as HTMLElement | null;
    const fromInside = !!active?.closest?.('.dock-sidebar');
    if (!dockStore.requestFocus(desktopId, entrySelection(ids, dockStore.lastDockedFor(desktopId)))) {
      notificationStore.showToast('Nothing docked', 'Ctrl+Shift+D sends the process in front to the dock.', 'info',
        { demand: 'Ambient', groupKey: 'dock:empty' });
      return;
    }
    if (!fromInside) dockStore.rememberReturn(active);
  }

  /** Esc in the dock: back to where the keyboard was, else this desktop's front. */
  function leaveDock() {
    const back = dockStore.takeReturn();
    if (back?.isConnected) back.focus();
    if (!back || document.activeElement !== back) centerFocus.request(desktopStore.activeDesktopId);
  }

  // --- The rail and the work surface (spec v11 §5.1 Rule 3) ---
  /** Back from the rail to where the user came from, else this desktop's command input. */
  function leaveRail() {
    const back = railStore.takeReturn();
    if (back?.isConnected) back.focus();
    if (!back || document.activeElement !== back) centerFocus.request(desktopStore.activeDesktopId);
  }

  /** Ctrl+Shift+B: into the rail, remembering where from; from the rail, back there. */
  function toggleRailFocus() {
    if (sidebarRef?.hasRailFocus()) {
      leaveRail();
      return;
    }
    railStore.rememberReturn(document.activeElement as HTMLElement | null);
    sidebarRef?.focusRail();
  }

  /**
   * Enter on a rail row (or a click on one): the desktop it opened is where the keyboard goes
   * next. A desktop with no command input yet (the connection picker) still takes focus OUT of
   * the rail, so the global keys (Ctrl+Up/Down, Ctrl+W) mean what they did before a click.
   */
  function focusWork(opts: { restore?: boolean; executionId?: string } = {}) {
    railStore.rememberReturn(null);
    planView.close();
    // The center takes it once the opened desktop's front is mounted (a chat moved into its pane,
    // a docked terminal's block re-attached) — whatever kind of process is in front. A desktop
    // row (rather than one of its processes) goes back to where focus last was on it. A terminal
    // named by its block gets it itself, not the newest one beside it.
    centerFocus.request(desktopStore.activeDesktopId, { restore: opts.restore === true, executionId: opts.executionId });
    void tick().then(() => {
      if (sidebarRef?.hasRailFocus()) (document.activeElement as HTMLElement | null)?.blur();
    });
  }

  // --- Insert a command from an agent chat (OverlayStack backgrounds the originating chat) ---
  function handleInsertCommand(command: string) {
    desktopStore.setInput(command);
  }

  // --- Process foreground switching ---
  function handleProcessForeground(processId: string) {
    const desktopId = desktopStore.activeDesktopId;
    if (!desktopId) return;

    const desktop = desktopStore.activeDesktop;
    const proc = desktop?.processes.find(p => p.id === processId);
    if (!proc) return;

    desktopStore.foregroundProcess(desktopId, processId);
    // Whatever it is — console, terminal, chat — the process brought to the front takes the
    // keyboard (a dock card's Show / Restore, a taskbar pick).
    centerFocus.request(desktopId);
  }

  // --- Initialization ---
  const autoSessionUri = typeof window !== 'undefined'
    ? new URLSearchParams(window.location.search).get('auto-session')
    : null;
  let autoSessionDone = false;
  if (autoSessionUri !== null) {
    $effect(() => {
      if (autoSessionDone) return;
      const did = desktopStore.activeDesktopId;
      if (did) {
        autoSessionDone = true;
        if (!autoSessionUri) {
          // One console per desktop (docs/features/cli.md): a desktop that has its console uses it instead of growing
          // a second shell beside it. Only a desktop with no console gets one.
          // With `?auto-session` the layout is not restored (no reconnects), so the console is connected here.
          const cli = cliOf(desktopStore.desktops.find((d) => d.id === did));
          if (!cli) {
            desktopStore.createPowerShellProcess(did);
          } else {
            // The front stays where the page left it (a reload keeps the tab the user had in front); the console is
            // only connected, so it is ready whenever it is in front.
            if (!cli.sessionManagerId) {
              void desktopStore.rebindProcess(cli.id).then((sm) => {
                // It could not be connected: a fresh console shell, as a desktop without one gets.
                if (!sm) desktopStore.createPowerShellProcess(did);
              });
            }
          }
        } else {
          // Derive the kind from the URI's own scheme through the shared helper, rather than
          // re-deciding it here. This used to map wsl:// to wsl and EVERYTHING else to ssh, so
          // `workspace://` and `docker://` both arrived labelled ssh — and `docker://` is raw
          // PTY only (see SmHandler: "ssh:// and docker:// are raw PTY only"), so it can never
          // produce a session at all.
          const scheme = /^([a-z]+):\/\//i.exec(autoSessionUri)?.[1]?.toLowerCase() ?? 'local';

          // An UNRECOGNISED scheme is refused, not quietly turned into a local shell.
          // connectionKindFromString maps anything it does not know to 'local', which is right
          // for its other callers (they pass a kind from a known list) and wrong for a URI
          // scheme: `ftp://host` would open a shell on THIS machine while naming a remote one.
          // That is the same silent degradation the ssh:// scheme is on record for, and the
          // failure it produces is the worst kind — commands run somewhere the user did not ask
          // for, with the address they typed still on screen.
          const KNOWN_SCHEMES = ['local', 'wsl', 'ssh', 'workspace', 'docker'];
          if (!KNOWN_SCHEMES.includes(scheme)) {
            notificationStore.showToast(
              'Could not open session',
              `${autoSessionUri}: unsupported connection scheme '${scheme}://'`,
              'error',
              { demand: 'Decide' }
            );
            return;
          }

          const kind = connectionKindFromString(scheme);

          // A remote auto-session is a visible tab from the first frame: a "Connecting..." stub,
          // made the foreground NOW, whose own session binds when the connect lands
          // (createAndConnectProcess — what /ssh and /wsl do). It used to be added only AFTER
          // the connect resolved, seconds later; until then the restored layout's foreground —
          // any process on Desktop 1, local or another host — was the one in front, ready and
          // typeable. A command typed in that window ran on that other session, and the late
          // addProcess then took the foreground, hiding the block it had just produced.
          // A failed connect removes the stub: the open did not happen, the toast says why.
          if (kind !== 'local') {
            desktopStore.createAndConnectProcess(did, kind, autoSessionUri, '', {
              removeOnFailure: true,
              failureTitle: 'Could not open session'
            });
            return;
          }

          // Mint the process id up front so it can be the session key, exactly as the local
          // path does: this tab owns its own runspace and reattaches to it across a reload.
          // Connecting without a key joined whatever session already existed on that host.
          const pid = crypto.randomUUID();
          sessionManagerStore.createSessionManager(kind, autoSessionUri, undefined, pid).then((result) => {
            // The desktop was closed while the connect was out: createPowerShellProcess would
            // return without adding anything, leaving the new session running for nobody.
            if (!desktopStore.desktops.some((d) => d.id === did)) {
              sessionManagerStore.disconnect(result.sessionManagerId);
              return;
            }
            desktopStore.createPowerShellProcess(did, result.sessionManagerId, pid);
          }).catch((err: unknown) => {
            // Never silent. The backend answers a bad target immediately and precisely —
            // `docker://` returns "No bridge manager available for docker connections" in 9ms
            // — and swallowing it left the user back at the picker with no idea why nothing
            // happened, which is indistinguishable from the app ignoring them.
            const message = err instanceof Error ? err.message : String(err);
            notificationStore.showToast(
              'Could not open session',
              `${autoSessionUri}: ${message}`,
              'error',
              { demand: 'Decide' }
            );
          });
        }
      }
    });
  }

  // What a console started and moved away is followed here, not in the console: its own desktop may be closed by then.
  $effect(() => consoleMoves.followTerminals(desktopStore.desktops, desktopStore.locateDaemonProcessPane));

  // Auto-watch remote listeners for every connected non-local session manager. Covers both
  // freshly connected sessions and restored/adopted ones (sm:connected doesn't fire for the
  // latter). ensureWatching is idempotent; the backend ignores non-SSH connections.
  $effect(() => {
    for (const [id, sm] of sessionManagerStore.sessionManagers) {
      if (sm.state === 'connected' && sm.connectionKind !== 'local') {
        portForwardStore.ensureWatching(id);
      }
    }
  });

  onMount(() => {
    registerAssistSearch();
    registerAppSearch({ openSettings: () => settingsDialog.open(), power: powerFromPalette });
    registerUiActionSearch();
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
    desktopStore.initialize({ restore: autoSessionUri === null });
    environmentStore.initialize();
    ptyStore.initialize();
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

    function globalKeyDown(event: KeyboardEvent) {
      // The leader first, before the terminal check: it is the one chord read inside a focused
      // terminal, and the keys after it are the app's. Idle, every other key passes.
      const leader = leaderStore.handle(event);
      // The leader twice: this keydown goes on to the focused program, which receives the chord.
      // Nothing else acts on it.
      if (leader.kind === 'literal') return;
      if (leader.kind !== 'pass') {
        event.preventDefault();
        event.stopPropagation();
        if (leader.kind === 'run') runLeaderAction(leader.id);
        return;
      }
      if (leaderStore.takeMovedNotice(event)) {
        notificationStore.showToast("The app's prefix is now Ctrl+'",
          'Ctrl+B now goes to the program. Settings can restore it.', 'info');
      }
      // A focused terminal owns the keyboard. This listener is in the CAPTURE phase, so without
      // this check it consumed keys before xterm could see them at all — Ctrl+W, Ctrl+B, Ctrl+T,
      // Ctrl+/ and Ctrl+1..9 are bound here and every one of them means something to a terminal.
      // TERMINAL_ESCAPE_CHORD is the deliberate exception so focus is never a keyboard trap.
      if (shouldYieldToTerminal(event)) return;
      // F1 in a typed command line brings back that command's help (CommandInput), not the keyboard help.
      if (commandInputTakesF1(event)) return;
      // The eject: from inside a terminal the chord releases the keyboard to this desktop's command
      // input. Only from there does it mean its binding (previous desktop) — so the way out of a
      // terminal never also throws the user onto another desktop.
      if (isTerminalEscapeChord(event) && isTerminalFocused() && terminalRef) {
        event.preventDefault();
        event.stopPropagation();
        (document.activeElement as HTMLElement | null)?.blur?.();
        terminalRef.focusInput();
        return;
      }

      const action = keybindingsStore.processKeyEvent(event);
      // The rail's keys first while focus is on a rail row (§5.1): Ctrl+W on a child row must
      // never reach "close the active desktop". In the rail's rename field Ctrl+W does nothing and
      // Ctrl+arrows keep moving by word.
      const route = routeRailKey(
        event.target as Element | null,
        event,
        keybindingsStore.matchRailAction(event),
        action
      );
      if (route === 'rail' || route === 'native') return;
      if (route === 'swallow') {
        event.preventDefault();
        return;
      }
      if (action !== null) {
        event.preventDefault();
        event.stopPropagation();
        leaderStore.record(action);
        handleKeybindingAction(action);
      }
    }
    // Window focus drives the attention indicators: an agent that stops for input while the user
    // is in another application has to reach them outside the window, and coming back has to put
    // the signal down again. The active desktop is passed at call time rather than read by the
    // store so the store keeps no view of the desktop list.
    function handleWindowFocus() {
      attentionStore.noteWindowFocus(true, desktopStore.activeDesktopId);
      // Back from another application with focus nowhere: the center takes it.
      centerFocus.noteWindowFocus(desktopStore.activeDesktopId);
    }
    function handleWindowBlur() {
      attentionStore.noteWindowFocus(false, null);
      leaderStore.reset();
    }
    window.addEventListener('focus', handleWindowFocus);
    window.addEventListener('blur', handleWindowBlur);

    window.addEventListener('keydown', globalKeyDown, { capture: true });
    const openHelp = () => { showKeybindingsHelp = true; };
    window.addEventListener('beagle:open-help', openHelp);

    function handleFocusIn(event: FocusEvent) {
      const o = overlayManager.activeOverlay;
      const overlayActive =
        o?.editingFilePath != null ||
        o?.viewerFilePath != null ||
        o?.database != null ||
        // A pane showing a chat (main or split): a click on the chat's background must not hand
        // the keyboard to the terminal's input.
        o?.anyChatShown ||
        o?.iframeState != null ||
        planView.isOpen;
      if (overlayActive) return;
      const target = event.target as HTMLElement | null;
      if (target === document.body || target === document.documentElement) {
        centerFocus.request(desktopStore.activeDesktopId);
      }
    }
    document.addEventListener('focusin', handleFocusIn);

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
      // An embedded page a PTY asked for goes on the overlay of the desktop that PTY is on.
      ...subscribeIframeRouting(() => desktopStore.desktops, overlayManager),
      // Credential and replace-the-server questions (auth-prompts.svelte.ts).
      ...authPromptStore.subscribe(),
      // What other clients (a CLI on any host, another window) did to the desktops (desktop-sync.ts).
      startDesktopSync(),
      // What a CLI or agent on any host asks of the window's editor, viewer, panels, chats and
      // dock (`window:call`, window-call-wiring.ts).
      startWindowCalls(overlayManager),
      // Usage statistics: the backend's answer, and the first-run card while it says "ask".
      telemetryStore.start(),
      // Terminals on no desktop: the Inbox lists the ones waiting on you, dock open or not.
      unplacedStore.start()
    ];

    // Jobs are listed per manager as each connects (background-jobs.svelte.ts); the `job:list` replies
    // reach the handler above.
    authPromptStore.resync();

    return () => {
      window.removeEventListener('keydown', globalKeyDown, { capture: true });
      stopLeader();
      window.removeEventListener('beagle:open-help', openHelp);
      window.removeEventListener('focus', handleWindowFocus);
      window.removeEventListener('blur', handleWindowBlur);
      document.removeEventListener('focusin', handleFocusIn);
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
  });
</script>

<div class="app">
  <StoreDebug />
  <div class="content">
    <IsolatedRegion name="rail">
    <DesktopSidebar
      bind:this={sidebarRef}
      onAttachSession={() => { showAttachSessionDialog = true; }}
      onNewProcess={pickConnection}
      onFocusWork={focusWork}
      onLeaveRail={leaveRail}
      onGoto={(q) => openGoto([], q)}
    >
      {#snippet menuButton()}
        <AppMenu bind:this={appMenuRef} desktopName={desktopStore.activeDesktop?.name} onAct={runAppMenuAct} />
      {/snippet}
    </DesktopSidebar>
    </IsolatedRegion>
    <main class="main">
      <!-- The page's one heading, for screen readers (a page with none fails axe's page-has-heading-one). -->
      <h1 class="visually-hidden">BeagleTerm</h1>
      <!-- Questions waiting on the user, from every terminal and host: the highest-priority line, first. -->
      <!-- The one Action bar: what waits on the user's decision about a host or the window (a held local server,
           a shutdown countdown, older servers, a restore that did not finish), most urgent first. -->
      <ActionBar />
      <!-- The desktop's tiles and its dock side by side: the dock's columns take their width from the
           tiles, like a split, inside the content area (DockSidebar). -->
      <div class="work-area">
      <!-- Hidden, not removed, under a planning page: its terminals keep their size and go on. Inert as well, since a browser
           panel makes itself visible again (OverlayStack .browser-slot) and would take the keyboard under the page. -->
      <div class="desktops-row" class:covered={planView.isOpen} inert={planView.isOpen}>
      {#each desktopStore.desktops as desktop (desktop.id)}
        {@const overlay = overlayManager.getOrCreateOverlay(desktop.id)}
        {@const isActive = desktop.id === desktopStore.activeDesktopId}
        {@const fgProc = (desktop.foregroundProcessId
          ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId)
          : undefined) ?? desktop.processes[0]}
        {@const ftSmId = fgProc?.sessionManagerId}
        <!-- Session-scoped cwd ONLY (no latestInfo fallback): a fallback would root a real tree on
             another session's cwd — the wrong path, possibly the wrong host — and issue list/watch
             RPCs there. Until this session's own env arrives, show the placeholder instead. A terminal has no
             PowerShell session to report one: its folder is where its own daemon saw it (daemonFolderOf:
             none for a terminal that went on to another host over ssh). -->
        {@const ftWaits = !!fgProc && fgProc.type === 'powershell'}
        {@const ftRoot = ftWaits ? environmentStore.getSessionInfo(fgProc?.sessionId)?.cwd
          : fgProc?.type === 'pty' ? daemonFolderOf(fgProc) : undefined}
        <div class="desktop-content" class:hidden={!isActive} data-desktop-id={desktop.id}>
          {#if showFileTree}
            <div class="filetree-panel" class:among-panels={showPorts || showEnvVars || showModules || showPlugins} style:--layer={panelLayer('files')}>
              <!-- Over every state of the tree, waiting and unavailable ones too. -->
              <button data-panel-close type="button" class="filetree-close" data-testid="filetree-close"
                title="Close the file tree" aria-label="Close the file tree" onclick={() => (showFileTree = false)}>×</button>
              {#if ftSmId && ftRoot}
                <!-- Keyed remount: FileTree treats (sessionManagerId, rootPath) as its identity;
                     a foreground switch or cd re-roots the tree via a clean unwatch/rewatch. -->
                {#key `${ftSmId}\u0000${ftRoot}`}
                  <FileTree sessionManagerId={ftSmId} rootPath={ftRoot} />
                {/key}
              {:else}
                <!-- Same .filetree/.status shape as the real tree so E2E/openFileTree can wait on
                     one selector across the session-still-connecting window. -->
                <div class="filetree">
                  <div class="status">{ftWaits || !fgProc ? 'Waiting for session…' : 'What is in front has no folder to show. Bring the console or a terminal to the front.'}</div>
                  <!-- The session exists but its environment (the tree's root) never arrived: ask
                       for it again rather than wait on a report that may not come. A session that
                       is still connecting is governed by its tab's own connect deadline. -->
                  {#if ftWaits && fgProc?.sessionId}
                    <button type="button" class="filetree-ask-again" data-testid="filetree-ask-again"
                      onclick={() => environmentStore.refresh(fgProc?.sessionId)}>Ask again</button>
                  {/if}
                </div>
              {/if}
            </div>
          {/if}
          <!-- The tiles and the desktop's question panel: beside them, or above them when the room is
               narrow or portrait. -->
          <NoticeFrame desktopId={desktop.id}>
            <div class="desktop-main">
              <svelte:boundary onerror={(error) => recordDiagnostic('render', '[desktop]', error)}>
                <OverlayStack
                  {overlay}
                  isEmptyDesktop={desktop.processes.length === 0}
                  {isActive}
                  desktopId={desktop.id}
                  onSelectConnection={handleSelectConnection}
                  onRunCommand={handleRunCommand}
                  onInsertCommand={handleInsertCommand}
                />
                {#snippet failed(error: unknown, reset)}
                  <ErrorFallback error={error instanceof Error ? error : new Error(String(error))} {reset} />
                {/snippet}
              </svelte:boundary>
            </div>
          </NoticeFrame>
          {#if showPorts}
            <!-- Right-edge sibling of .filetree-panel: one drawer per desktop, scoped to that
                 desktop's foreground session, so a port always names a host you are attached to. -->
            <div class="ports-panel" style:--layer={panelLayer('ports')}>
              <PortsDrawer sessionManagerId={ftSmId} onClose={() => (showPorts = false)} />
            </div>
          {/if}
        </div>
      {/each}
      {#if desktopStore.activeDesktop}
        <IsolatedRegion name="dock">
        <DockSidebar
          desktop={desktopStore.activeDesktop}
          onForeground={handleProcessForeground}
          onLeave={leaveDock}
        />
        </IsolatedRegion>
      {/if}
      </div>
      {#if planView.isOpen}
        <!-- The desktop is hidden meanwhile, so a page that fails says so and has a way out. -->
        {#snippet planFailed()}
          <div class="plan-failed" role="alert">
            <p>This page could not be shown.</p>
            <button type="button" onclick={() => planView.close()}>Back to the desktop</button>
          </div>
        {/snippet}
        {#await loadPlanHost() then { default: PlanHost }}
          <svelte:boundary onerror={(error) => recordDiagnostic('render', '[projects]', error)} failed={planFailed}>
            <PlanHost />
          </svelte:boundary>
        {:catch}
          {@render planFailed()}
        {/await}
      {/if}
      </div>
    </main>
    <ProcessDragGhost />
    {#if showEnvVars}
      <div class="env-panel-container" style:--layer={panelLayer('env')}>
        <EnvVarsPanel onClose={() => (showEnvVars = false)} />
      </div>
    {/if}
    {#if showModules}
      <div class="modules-panel-container" style:--layer={panelLayer('modules')}>
        <!-- Scoped like the file tree and the ports drawer: the active desktop's foreground session. -->
        <ModulesPanel sessionManagerId={modulesSessionManagerId} onClose={() => (showModules = false)} />
      </div>
    {/if}
    {#if showPlugins}
      <div class="plugins-panel-container" style:--layer={panelLayer('plugins')}>
        <PluginsPanel onClose={() => (showPlugins = false)} />
      </div>
    {/if}
  </div>
  <!-- No process taskbar: a desktop's processes are rows under it in the left rail (click to bring
       one to the front; right-click for rename, dock, detach and close; "New Process…" is on the
       desktop's menu), and the ones put away are cards on the dock. -->
  <!-- Every running transfer, whatever started it, with its progress and a Cancel. -->
  <TransfersTray />
  <IsolatedRegion name="status bar">
  <StatusBar>
    {#snippet middleSlot()}
      <!-- A port waiting to be forwarded is a status item until it is answered (Decision 6). -->
      {#if portForwardStore.prompts.length > 0}
        {@const first = portForwardStore.prompts[0]}
        <button type="button" class="status-btn port-prompt" data-testid="status-port-prompt"
          title="A program is listening on a port that is not forwarded yet. Click to answer."
          onclick={() => { showPorts = true; raisePanel('ports'); }}>
          <span class="port-dot" aria-hidden="true"></span>port {first.remotePort} wants forwarding{portForwardStore.prompts.length > 1 ? ` +${portForwardStore.prompts.length - 1}` : ''}
        </button>
      {/if}
    {/snippet}
    {#snippet rightSlot()}
      <!-- `! N need you` (every question, any host: the old top pill's words are in its tooltip) · `N working`. -->
      <QuestionsPill onFocusWork={focusWork} />
      <AgentSummary desktops={desktopStore.desktops} activeDesktopId={desktopStore.activeDesktopId} onOpen={openGoto} />
      <!-- The running build and what is coming: the app's update state, and a deploy pipeline's when one is set up. -->
      <BuildChip />
      <!-- The panels the bar used to carry, one click away. Settings and leaving are on the app menu (≡, rail). -->
      {#if dockStore.visible && dockStore.hiddenDocked.count > 0}
        {@const h = dockStore.hiddenDocked}
        <!-- Docked terminals in a column that is closed: how many, whether one needs you, and the way back. -->
        <button type="button" class="status-btn dock-hidden-btn" class:needs={h.needsUser > 0} data-testid="status-dock-hidden"
          data-count={h.count} data-needs={h.needsUser || undefined}
          title="Docked terminals, background work and tasks you hid in the dock. Click to show them again."
          onclick={() => { if (desktopStore.activeDesktopId) dockStore.showHidden(desktopStore.activeDesktopId); }}
        >{h.needsUser > 0 ? `${h.needsUser} in the dock ${h.needsUser === 1 ? 'needs' : 'need'} you` : `${h.count} hidden in the dock`}</button>
        <span class="status-separator">|</span>
      {/if}
      <span
        class="power-wrap"
        role="presentation"
        onfocusout={(e) => { if (!e.currentTarget.contains(e.relatedTarget as Node | null)) showMoreMenu = false; }}
      >
        <button
          type="button"
          class="status-btn more-btn"
          class:active={showMoreMenu || showFileTree || showPlugins || showModules || showEnvVars}
          data-testid="status-more"
          bind:this={moreButton}
          onclick={() => { showMoreMenu = !showMoreMenu; }}
          title="More: new session, switch process, ports, projects, file tree, dock, plugins, modules, environment"
          aria-label="More"
          aria-haspopup="menu"
          aria-expanded={showMoreMenu}
        >
          &#x22EF;
          {#if !dockStore.visible && dockStore.contentCount > 0}
            <span class="more-dot" data-testid="status-more-dock-dot" title="The hidden dock holds {dockStore.contentCount}"></span>
          {/if}
        </button>
        {#if showMoreMenu}
          <div class="power-menu more-menu" role="menu" tabindex="-1" aria-label="More" data-testid="status-more-menu"
            use:menuKeys={{ close: () => { showMoreMenu = false; moreButton?.focus(); } }}>
            <button type="button" role="menuitem" class="new-session-btn" data-testid="status-menu-new"
              onclick={() => { showMoreMenu = false; pickConnection(); }}>
              New session… <small>a terminal on this computer, WSL or SSH</small>
            </button>
            <button type="button" role="menuitem" data-testid="status-menu-switch-process"
              onclick={() => { showMoreMenu = false; showProcessPicker = true; }}>
              Switch process… <small>Ctrl+Shift+P</small>
            </button>
            <button type="button" role="menuitemcheckbox" aria-checked={showPorts} class="ports-btn" data-testid="status-menu-ports"
              onclick={() => { showMoreMenu = false; showPorts = !showPorts; }}>
              Forwarded ports{#if portForwardStore.prompts.length > 0} <span class="ports-badge">{portForwardStore.prompts.length}</span>{/if}
              <small>this desktop</small>
            </button>
            <!-- Fleet and Projects are rail lenses (their one view; DesktopSidebar): the bar's buttons moved here. -->
            <button type="button" role="menuitem" class="projects-btn" data-testid="status-projects"
              onclick={() => { showMoreMenu = false; railStore.showLens('projects'); }}
              title="Projects: your work by repository, with each project's live gauges">
              Projects <small>rail</small>
            </button>
            <button
              type="button"
              role="menuitem"
              class="status-btn fleet-btn"
              data-testid="status-fleet"
              onclickcapture={() => (showMoreMenu = false)}
              onclick={() => railStore.showLens('fleet')}
              title="Fleet: shared machines, their load, and what agents hold or wait for"
            >
              FLEET
            </button>
            <button type="button" role="menuitemcheckbox" aria-checked={showFileTree} class="filetree-btn" data-testid="status-menu-filetree"
              onclick={() => { showMoreMenu = false; showFileTree = !showFileTree; }}>
              {showFileTree ? 'Hide' : 'Show'} file tree <small>FS</small>
            </button>
            <button type="button" role="menuitemcheckbox" aria-checked={dockStore.visible} class="dock-toggle" data-testid="status-menu-dock"
              onclick={() => { showMoreMenu = false; dockStore.toggleVisible(); }}>
              {dockStore.visible ? 'Hide' : 'Show'} the dock <small>docked terminals, tasks, background work · Ctrl+Shift+F</small>
            </button>
            {#each DOCK_VIEWS as v (v)}
              <button type="button" role="menuitemradio" aria-checked={dockStore.view === v} data-testid={`status-menu-dock-view-${v}`}
                onclick={() => { showMoreMenu = false; dockStore.setView(v); }}>
                Dock: {DOCK_VIEW_LABEL[v].toLowerCase()} {#if dockStore.view === v}<small>now</small>{/if}
              </button>
            {/each}
            <!-- Commands, jobs and terminals with no tile, among the docked terminals (dock-work.svelte.ts). -->
            <button type="button" role="menuitemcheckbox" class="dock-background-toggle" data-testid="status-menu-background"
              aria-checked={dockStore.visible && !dockStore.workHidden}
              onclick={() => {
                showMoreMenu = false;
                if (dockStore.visible && !dockStore.workHidden) dockStore.setWorkHidden(true);
                else { dockStore.setWorkHidden(false); if (!dockStore.visible) dockStore.open(); }
              }}>
              {dockStore.visible && !dockStore.workHidden ? 'Hide' : 'Show'} background work in the dock
              <small>commands, jobs, terminals with no tile{dockStore.backgroundItems > 0 ? ` · ${dockStore.backgroundItems}` : ''}</small>
            </button>
            <button type="button" role="menuitemcheckbox" aria-checked={showPlugins} class="plg-btn" data-testid="status-menu-plugins"
              onclick={() => { showMoreMenu = false; showPlugins = !showPlugins; }}>
              Widget plugins <small>PLG</small>
            </button>
            <button type="button" role="menuitemcheckbox" aria-checked={showModules} class="mod-btn" data-testid="status-menu-modules"
              onclick={() => { showMoreMenu = false; showModules = !showModules; }}>
              PowerShell modules <small>MOD</small>
            </button>
            <button type="button" role="menuitemcheckbox" aria-checked={showEnvVars} class="env-btn" data-testid="status-menu-env"
              onclick={() => { showMoreMenu = false; showEnvVars = !showEnvVars; }}>
              Environment variables <small>ENV</small>
            </button>
            <div class="more-info" role="none" data-testid="status-menu-ps-version">
              PowerShell {foregroundEnv?.powerShellVersion ?? '…'}
            </div>
          </div>
        {/if}
      </span>
    {/snippet}
  </StatusBar>
  </IsolatedRegion>
  <IsolatedRegion name="claude account"><ClaudeAccountCard /></IsolatedRegion>
  <IsolatedRegion name="notifications"><NotificationToast /></IsolatedRegion>
  <LinkMenu />
  {#if leaderStore.state.shown}
    <LeaderMenu onRun={runLeaderAction} />
  {/if}
  {#if leaderStore.cheatSheetOpen}
    <LeaderCheatSheet />
  {/if}
  {#if leaderStore.proposal}
    <LeaderReoptimize />
  {/if}

  {#if showKeybindingsHelp}
    <KeybindingsHelp onClose={() => (showKeybindingsHelp = false)} />
  {/if}
  {#if showProcessPicker && desktopStore.activeDesktop}
    <ProcessPicker
      desktop={desktopStore.activeDesktop}
      onSelect={(pid) => { planView.close(); desktopStore.foregroundProcess(desktopStore.activeDesktopId!, pid); showProcessPicker = false; }}
      onKill={(pid) => desktopStore.killProcess(desktopStore.activeDesktopId!, pid)}
      onClose={() => { showProcessPicker = false; }}
    />
  {/if}
  {#if addWork.isOpen}
    {#await loadAddWork() then { default: AddWork }}<AddWork />
    {:catch}
      <div class="add-failed" role="alert">
        <p>The form for adding work could not be shown.</p>
        <button type="button" data-panel-close onclick={() => addWork.close()}>Close</button>
      </div>
    {/await}
  {/if}
  {#if newDesktop.asking}
    <NewDesktopPrompt defaultName={newDesktop.asking.defaultName} startsOn="Starts on this computer · ps-bash. Change it from its console."
      onDone={finishNamePrompt} />
  {/if}
  {#if showConnectionPopup && !isEmptyDesktop}
    <ConnectionAutocomplete
      mode="popup"
      onSelectConnection={handleSelectConnection}
      onRunCommand={handleRunCommand}
      onClose={() => { showConnectionPopup = false; }}
      shellHosts={connectedShellHosts()}
    />
  {/if}
  {#if showGoto}
    <GotoOverlay
      desktops={desktopStore.desktops}
      activeDesktopId={desktopStore.activeDesktopId}
      initialStates={gotoStates}
      initialQuery={gotoQuery}
      onGoto={(activate) => { openPlace(activate); showGoto = false; }}
      onClose={() => { showGoto = false; }}
      resolveProject={() => { ensureBuiltinSearchSources(); return currentCodeProject(); }}
      onActivate={(activate, project) => activateSearchHit(activate, project, overlayManager)}
    />
  {/if}
  {#if showDesktopOverview}
    <DesktopOverview
      desktops={desktopStore.desktops}
      activeDesktopId={desktopStore.activeDesktopId}
      onSelectDesktop={(did) => { planView.close(); desktopStore.setActiveDesktop(did); centerFocus.request(did); showDesktopOverview = false; }}
      onOpen={(activate) => { openPlace(activate); showDesktopOverview = false; }}
      onNewDesktop={() => desktopStore.createDesktop()}
      onCloseDesktop={(did) => desktopStore.closeDesktop(did)}
      onKillProcess={(did, pid) => desktopStore.killProcess(did, pid)}
      onClose={() => { showDesktopOverview = false; }}
    />
  {/if}
  <CredentialPromptHost />
  <!-- §3.6: put off with Decide later / Esc, it leaves without refusing; never mounted behind
       the password dialog, whose countdown and card keep running meanwhile. -->
  {#if serverReplacePromptStore.pending.length > 0 && serverReplacePromptStore.dialogOpen && !authPromptStore.credential}
    <ConfirmReplaceServerDialog
      prompts={serverReplacePromptStore.pending}
      attachedTo={(key) => desktopsOnConnection(desktopStore.desktops, key)}
      onAnswer={(id, credential) => {
        // Approved: what this replace ends restarts on its own, without a toast per part of it.
        const asked = serverReplacePromptStore.pending.find((p) => p.requestId === id);
        if (asked) noteConnectTimeReplace([asked.connectionKey], credential);
        serverReplacePromptStore.answerOne(id, credential);
      }}
      onAnswerAll={(credential) => {
        noteConnectTimeReplace(serverReplacePromptStore.pending.map((p) => p.connectionKey), credential);
        serverReplacePromptStore.answerAll(credential);
      }}
      onExpire={(id) => serverReplacePromptStore.dismissOne(id)}
      onPutOff={() => serverReplacePromptStore.putOff()}
    />
  {/if}
  <!-- Replace / Replace all on hosts kept on an older server: what each would stop, and when (replace-choice). -->
  {#if replaceChoice.hosts}
    <ReplaceServerChoiceDialog
      hosts={replaceChoice.hosts}
      onChoose={(c) => replaceChoice.choose(c)}
      onClose={() => replaceChoice.close()}
    />
  {/if}
  <!-- What shutting down one desktop, or a group of closed ones, would end (desktop-shutdowns). -->
  {#if desktopShutdowns.question}
    {#key desktopShutdowns.question}
      <ShutdownDesktopDialog question={desktopShutdowns.question} onAnswer={(yes) => desktopShutdowns.answer(yes)} />
    {/key}
  {/if}
  <!-- Secrets reaching a host only through hosts:* (SPEC §6.2). Subscribes its own store. -->
  <SecretConsentDialog />
  <WebDeviceApprovalDialog />
  {#if showAttachSessionDialog}
    <AttachSessionDialog
      onClose={() => { showAttachSessionDialog = false; }}
    />
  {/if}
  <!-- An interview's questions, over the window (opened from its pane's button, its dock card or the Inbox). -->
  <InterviewPopup />
  <!-- A terminal's unread messages, from any view's mark. -->
  <MessagesPopover />
  {#if questions.open}
    <IsolatedRegion name="questions queue"><QuestionQueueDialog onFocusWork={focusWork} /></IsolatedRegion>
  {/if}
  <!-- A command as a form (Ctrl+Shift+F, a block's Form action, the help popup, an agent's command surface). -->
  <CommandFormOverlay />
  <!-- The first-run tour (Settings → Help & assist). -->
  <AssistTour />
  <!-- Loaded on first open (lazy-components.ts); cached after, so a reopen never shows a pending state. -->
  {#if settingsDialog.isOpen}
    {#await loadSettingsOverlay() then { default: SettingsOverlay }}
      <SettingsOverlay onClose={() => settingsDialog.close()} />
    {/await}
  {/if}
  {#if fleetPanel.isOpen}
    <FleetPanel onClose={() => fleetPanel.close()} onFocusAgent={focusFleetAgent} />
  {/if}
  {#if projectPanel.key}
    {#await loadProjectPanel() then { default: ProjectPanel }}
      <ProjectPanel projectKey={projectPanel.key} onClose={() => projectPanel.close()}
        onFocusTerminal={(processId) => focusProjectTerminal(processId)} />
    {/await}
  {/if}
  {#if reportDialog.open}
    <ReportProblem onClose={() => reportDialog.hide()} />
  {/if}
  {#if feedbackDialog.open}
    <FeedbackDialog initialText={feedbackDialog.initialText} onClose={() => feedbackDialog.hide()} />
  {/if}
  {#if telemetryStore.askNow}
    <TelemetryConsentCard />
  {/if}
  <ClipboardPrompt />
</div>

<style>
  /*
   * The window never scrolls sideways. Two things made it, and each is closed where it starts:
   *
   * - `.main` is a flex item of the `.content` row, and a flex item's automatic minimum width is its
   *   min-content width. A terminal's xterm has a fixed pixel width (cols x cell width, from the last
   *   fit), and min-content contributions climb through every flex ancestor whatever their own
   *   `min-width: 0` says — so `.main` could not shrink below the widest terminal it held. When the
   *   room narrowed (the dock, the file tree, a restore from maximized, a rotation) `.main` overflowed
   *   the row, pushed the dock past the edge, and the terminal re-fit to that too-wide parent, which
   *   kept it too wide. `min-width: 0` lets `.main` take the width the row gives it.
   * - `overflow: hidden` clips, but the box is still a scroll container: `focus()` and
   *   `scrollIntoView()` on anything inside it pan it, and with no scrollbar the user cannot pan it
   *   back. `overflow: clip` clips without being scrollable, so the shell's boxes can never be panned.
   *   Real scrollers (panes, the output, the rail's lists) are further in and are unaffected.
   */
  .app {
    height: 100%;
    min-width: 0;
    display: flex;
    flex-direction: column;
    background-color: var(--bg-primary);
    overflow: clip;
  }

  .content {
    flex: 1;
    min-width: 0;
    min-height: 0;
    overflow: clip;
    /* The rail opened over the work in a narrow window is placed against this row (DesktopSidebar .overlaid). */
    position: relative;
    display: flex;
    flex-direction: row;
  }

  .main {
    flex: 1;
    min-width: 0;
    overflow: clip;
    display: flex;
    flex-direction: column;
    position: relative;
  }

  .work-area { position: relative; flex: 1; min-width: 0; min-height: 0; display: flex; }

  .desktops-row.covered { visibility: hidden; }

  .add-failed { position: fixed; inset: 0; z-index: 60; display: grid; place-content: center; justify-items: center; gap: 8px; background: var(--surface-base); }
  .plan-failed { position: absolute; inset: 0; display: grid; place-content: center; justify-items: center; gap: 8px; background: var(--surface-base); }

  .desktops-row {
    flex: 1;
    min-width: 0;
    min-height: 0;
    display: flex;
    flex-direction: row;
    overflow: clip;
  }

  .desktop-content {
    flex: 1;
    min-width: 0;
    min-height: 0;
    overflow: clip;
    display: flex;
    flex-direction: row;
  }

  .desktop-content.hidden {
    display: none;
  }

  /* Wraps OverlayStack with the column layout .desktop-content had before the
     file-tree panel turned it into a row. position: relative re-anchors OverlayStack's
     absolute .overlay-layer (inset: 0) here instead of .main, so overlays never paint
     over (and steal clicks from) the file-tree panel. */
  .desktop-main {
    flex: 1;
    min-width: 0;
    min-height: 0;
    overflow: clip;
    display: flex;
    flex-direction: column;
    position: relative;
  }

  .filetree-panel {
    width: 280px;
    flex-shrink: 0;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    border-right: 1px solid var(--border);
    background: var(--surface-base);
    position: relative;
  }

  .filetree-close {
    position: absolute;
    top: 3px;
    right: 4px;
    z-index: 1;
    width: 26px;
    height: 26px;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--text-muted);
    font-size: calc(var(--font-size) * 1.15);
    line-height: 1;
    cursor: pointer;
  }
  .filetree-close:hover { background: var(--surface-hover); color: var(--text-primary); }
  :global([data-input-mode='touch']) .filetree-close { width: 40px; height: 32px; top: 0; }
  /* The path in the tree's own header ends before the ×. */
  .filetree-panel :global(.filetree > .header) { padding-right: 34px; }
  :global([data-input-mode='touch']) .filetree-panel :global(.filetree > .header) { padding-right: 48px; }

  .filetree-ask-again {
    margin: 0 12px;
    align-self: flex-start;
    padding: 2px 10px;
    background: none;
    border: 1px solid var(--border);
    border-radius: 3px;
    color: var(--text-muted);
    cursor: pointer;
    font-size: 0.85em;
  }

  /* Placeholder shown while the desktop's session/cwd is still resolving; mirrors the
     .filetree/.status classes FileTree.svelte renders so selectors stay uniform. */
  .filetree-panel .filetree {
    height: 100%;
    overflow: auto;
  }

  .filetree-panel .filetree .status {
    padding: 6px 10px;
    color: var(--text-muted);
    font-size: 12px;
  }

  .ports-panel {
    width: 300px;
    flex-shrink: 0;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    border-left: 1px solid var(--border);
    background: var(--surface-base);
  }

  .port-prompt { display: inline-flex; align-items: center; gap: 6px; border: none; color: var(--fg-secondary); font-size: 1em; }
  .port-dot { width: 6px; height: 6px; border-radius: 50%; background: var(--intent-info); flex: none; }

  .ports-badge {
    margin-left: 4px;
    padding: 0 5px;
    border-radius: 999px;
    background: var(--accent-blue);
    color: var(--bg-primary);
    font-weight: 600;
    font-size: 0.85em;
  }

  .env-panel-container {
    width: 400px;
    flex-shrink: 0;
    overflow: hidden;
  }

  .modules-panel-container {
    width: 450px;
    flex-shrink: 0;
    overflow: hidden;
  }

  .plugins-panel-container {
    width: 420px;
    flex-shrink: 0;
    overflow: hidden;
  }

  /* A window too narrow for the panel beside the work: it lies over the work's edge, as the opened rail does
     (DesktopSidebar .overlaid), and the work keeps its width, so its terminals are not resized. Beside it, a 450 px
     panel left a 960 px window under 250 px of work, and pushed half of itself out of a 683 px one. Its × puts it away. */
  @media (max-width: 1400px) {
    .desktop-content { position: relative; }
    /* Beside the work, but in the panels' order: with a wide rail and the dock out, one of them reaches over it. */
    .filetree-panel.among-panels { z-index: calc(35 + var(--layer)); }
    .ports-panel, /* on the same edge as the others: beside the work, one of them would cover it whole */
    .env-panel-container,
    .modules-panel-container,
    .plugins-panel-container {
      position: absolute;
      top: 0;
      right: 0;
      bottom: 0;
      z-index: calc(35 + var(--layer)); /* five panels: under the opened rail (40) */
      max-width: max(calc(100% - 48px), min(100%, 300px)); /* a strip of the work beside it, where there is room for one */
      box-shadow: -8px 0 24px var(--scrim-overlay);
    }
  }
  /* The file tree likewise, on the other edge, from the width where the rail, the tree and the dock leave the work
     under about 200 px: beside it, half a 1920 px screen had a 76 px console. */
  @media (max-width: 1100px) {
    .filetree-panel {
      position: absolute;
      top: 0;
      left: 0;
      bottom: 0;
      z-index: calc(35 + var(--layer)); /* five panels: under the opened rail (40) */
      max-width: max(calc(100% - 48px), min(100%, 300px)); /* a strip of the work beside it, where there is room for one */
      box-shadow: 0 0 24px var(--scrim-overlay);
    }
  }

  .power-wrap { position: relative; display: inline-block; }
  .power-menu {
    position: absolute;
    right: 0;
    bottom: calc(100% + 6px);
    z-index: 50;
    min-width: 230px;
    max-width: calc(100vw - 16px);
    /* Its 15 rows are taller than a laptop's window at 200 % or a phone on its side: it scrolls, never leaves the top. */
    max-height: calc(100vh - 56px);
    overflow-y: auto;
    display: flex;
    flex-direction: column;
    background: var(--bg-secondary, #252526);
    border: 1px solid var(--border-color);
    border-radius: 4px;
    box-shadow: 0 4px 16px rgba(0, 0, 0, 0.4);
    padding: 4px;
  }
  .power-menu button {
    flex: none;
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 1px;
    padding: 6px 10px;
    background: transparent;
    border: none;
    border-radius: 3px;
    color: var(--fg-primary, inherit);
    font-size: 0.9em;
    cursor: pointer;
    text-align: left;
  }
  .power-menu button:hover,
  .power-menu button:focus-visible { background: var(--bg-hover, rgba(255, 255, 255, 0.08)); outline: none; }
  .power-menu small { color: var(--fg-muted); font-size: 0.8em; }
  .more-btn { position: relative; }
  .dock-hidden-btn.needs { color: var(--st-needs); font-weight: 600; }
  .more-dot {
    position: absolute;
    top: 1px;
    right: 1px;
    width: 6px;
    height: 6px;
    border-radius: 50%;
    background: var(--accent-blue);
  }
  .more-info {
    padding: 6px 10px 4px;
    border-top: 1px solid var(--border-color);
    margin-top: 2px;
    color: var(--fg-muted);
    font-size: 0.85em;
  }

  .status-separator {
    color: var(--border-color);
    margin: 0 var(--spacing-xs);
  }

  /* Shared with the components the bar holds (BuildChip). */
  :global(.status-btn) {
    padding: 2px 8px;
    background: transparent;
    border: 1px solid var(--border-color);
    border-radius: 3px;
    color: var(--fg-muted);
    font-family: inherit;
    font-size: 0.8em;
    font-weight: 500;
    cursor: pointer;
    transition: all 0.15s;
  }

  :global(.status-btn:hover) {
    background-color: var(--bg-hover);
    color: var(--fg-primary);
  }

  :global(.status-btn.active) {
    background-color: var(--bg-tertiary);
    color: var(--fg-primary);
    border-color: var(--accent-blue);
  }

</style>

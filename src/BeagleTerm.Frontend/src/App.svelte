<script module lang="ts">
  // Features add their own commands to the leader's tree (leader/tree.ts `contributeLeaderGroup`).
  import.meta.glob('./lib/components/*/leader-entry.ts', { eager: true });
</script>

<script lang="ts">
  import { loadAddWork, loadSettingsOverlay, loadPlanHost } from '$lib/components/lazy-components';
  import { onMount, tick, untrack } from 'svelte';
  import { closeDesktopQuestion } from '$lib/utils/desktop-menu';
  import type { ExecutionTarget } from '$lib/stores/execution-actions.svelte';
  import { centerFocus } from '$lib/stores/center-focus.svelte';
  import { openNode } from '$lib/utils/rail-open';
  import { workFocusOf, type ActivateRef } from '$lib/utils/rail-nodes';
  import { paneTabs } from '$lib/stores/pane-tabs.svelte';
  import { attentionStore } from '$lib/stores/attention.svelte';
  // Self-starting: each terminal's unread messages, as its daemon counts them.
  import '$lib/stores/process-messages.svelte';
  import { tryRequest } from '$lib/stores/rpc';
  import OverlayStack from '$lib/components/OverlayStack.svelte';
  import { buildStatusStore } from '$lib/stores/build-status.svelte';
  import TransfersTray from '$lib/components/TransfersTray.svelte';
  import EnvVarsPanel from '$lib/components/EnvVarsPanel.svelte';
  import ModulesPanel from '$lib/components/ModulesPanel.svelte';
  import NotificationToast from '$lib/components/NotificationToast.svelte';
  import ClaudeAccountCard from '$lib/components/ClaudeAccountCard.svelte';
  import LinkMenu from '$lib/components/LinkMenu.svelte';
  import DockSidebar from '$lib/components/DockSidebar.svelte';
  import ProcessDragGhost from '$lib/components/ProcessDragGhost.svelte';
  import { dockStore } from '$lib/stores/dock.svelte';
  import { createEndedLeave } from '$lib/stores/ended-leave';
  import { userPresent } from '$lib/stores/user-present.svelte';
  import { leaderStore } from '$lib/stores/leader.svelte';
  import { contributedRun } from '$lib/leader/tree';
  import LeaderMenu from '$lib/components/leader/LeaderMenu.svelte';
  import LeaderCheatSheet from '$lib/components/leader/LeaderCheatSheet.svelte';
  import LeaderReoptimize from '$lib/components/leader/LeaderReoptimize.svelte';
  import { closeActFor } from '$lib/stores/process-close';
  import { activateSearchHit } from '$lib/utils/search-activate';
  import { xrayEnabled } from '$lib/stores/object-preferences.svelte';
  import { processTitle } from '$lib/stores/process-title';
  import { panelSession } from '$lib/stores/panel-place';
  import GotoOverlay from '$lib/components/GotoOverlay.svelte';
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
  import KeybindingsHelp from '$lib/components/KeybindingsHelp.svelte';
  import CommandFormOverlay from '$lib/components/forms/CommandFormOverlay.svelte';
  import MessagesPopover from '$lib/components/marks/MessagesPopover.svelte';
  import { questionsStore } from '$lib/stores/questions.svelte';
  import FleetPanel from '$lib/components/fleet/FleetPanel.svelte';
  import { fleetPanel } from '$lib/stores/fleet-allocation.svelte';
  import { addWork } from '$lib/stores/add-work.svelte';
  import { planView } from '$lib/stores/plan-view.svelte';
  import type { FleetAgent } from '$lib/types/fleet';
  import ReportProblem from '$lib/components/ReportProblem.svelte';
  import ClipboardPrompt from '$lib/components/ClipboardPrompt.svelte';
  import { reportDialog } from '$lib/stores/report-dialog.svelte';
  import { feedbackDialog } from '$lib/stores/feedback-dialog.svelte';
  import { telemetryStore } from '$lib/stores/telemetry.svelte';
  import FeedbackDialog from '$lib/components/FeedbackDialog.svelte';
  import ChangelogDialog from '$lib/components/ChangelogDialog.svelte';
  import TelemetryConsentCard from '$lib/components/TelemetryConsentCard.svelte';
  import { settingsDialog } from '$lib/stores/settings-dialog.svelte';
  // Contributes the terminal's settings so they are listed before the first (lazy) terminal opens.
  import '$lib/stores/terminal-preferences.svelte';
  import '$lib/stores/object-preferences.svelte';
  import '$lib/stores/assist-preferences.svelte';
  import { uiActionsStore } from '$lib/stores/ui-actions.svelte';
  import { questionFromRun } from '$lib/utils/ui-actions';
  import { POWER_ACTIONS, type PowerActionId } from '$lib/utils/power-actions';
  import AppMenu from '$lib/components/AppMenu.svelte';
  import { DOCS_URL, type AppMenuActId } from '$lib/utils/app-menu';
  import { desktopShutdowns } from '$lib/stores/desktop-shutdowns.svelte';
  import PortsDrawer from '$lib/components/PortsDrawer.svelte';
  import NoticeFrame from '$lib/components/NoticeFrame.svelte';
  import { portForwardStore } from '$lib/stores/port-forward.svelte';
  import { desktopStore } from '$lib/stores/desktop.svelte';
  import { runTypedLine } from '$lib/stores/pty-route';
  import { notificationStore } from '$lib/stores/notifications.svelte';
  import { consoleUi } from '$lib/stores/console-ui.svelte';
  import NewDesktopPrompt from '$lib/components/NewDesktopPrompt.svelte';
  import { newDesktop } from '$lib/stores/new-desktop.svelte';
  import { consoleStore, cliOf } from '$lib/stores/console.svelte';
  import { newTerminalPlaceFor, splitOptionsFor } from '$lib/stores/pane-actions';
  import { consoleMoves } from '$lib/stores/console-moves.svelte';
  import { restoreStatus } from '$lib/stores/restore-status.svelte';
  import { railStore } from '$lib/stores/rail.svelte';
  import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
  import { createSidePanels } from '$lib/stores/side-panels.svelte';
  import { startAutoSession } from '$lib/stores/auto-session.svelte';
  import { createKeyboardPlaces } from '$lib/stores/keyboard-places';
  import { startWindow } from '$lib/stores/window-start';
  import { startWindowKeys } from '$lib/stores/window-keys';
  import WindowStatusBar from '$lib/components/window/WindowStatusBar.svelte';
  import FileTreePanel from '$lib/components/window/FileTreePanel.svelte';
  import DecisionDialogs from '$lib/components/window/DecisionDialogs.svelte';
  import { createOverlayManager } from '$lib/stores/overlay-manager.svelte';
  import { send as sendMessage } from '$lib/stores/messages';
  import { connectionKindFromString } from '$lib/utils/connection';
  import type { ConnectionEntry } from '$lib/utils/connection-autocomplete';
  import { connectedShellHosts, openWindowsShell } from '$lib/stores/windows-shells';

  // --- Panel toggles (the right rail's visibility is dockStore's) ---
  const panels = createSidePanels();

  // The Modules panel is app-level chrome but its contents are one session's: the active
  // desktop's foreground process, the same session the file tree and ports drawer follow.
  const modulesSessionManagerId = $derived.by(() => {
    const desktop = desktopStore.activeDesktop;
    if (!desktop) return undefined;
    const fg = (desktop.foregroundProcessId
      ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId)
      : undefined) ?? desktop.processes[0];
    return panelSession(fg);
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
  /** Every question waiting on the user, from every source: the status bar's count and the panel read it. */
  const questions = questionsStore();
  // A question asked by a UI action this window ran a moment ago opens at once: the user just chose the action, and its
  // form is the next step (docs/features/ui-actions.md). Once per question; one the user closes stays in the panel's list.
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
  let showChangelog = $state(false);

  // The window's own life, owned by the host (AppHost): Exit leaves sessions running in the
  // daemon; Close all stops the local daemon too, so it asks first.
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
      case 'changelog': showChangelog = true; break;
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
      notificationStore.showToast('Nothing needs you', 'Nothing is waiting on you.', 'info');
    }
  }
  let showDesktopOverview = $state(false);
  let showConnectionPopup = $state(false);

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

    // Detect connection URIs (wsl://Distro, ssh://host, workspace://host, mosh://host, psremote://host)
    // and route them through the connection handler instead of raw execution.
    const uriMatch = command.match(/^(wsl|ssh|workspace|mosh|psremote):\/\/(.+)$/i);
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
        // The desktop can have got its console meanwhile: the command is that one's then.
        target = { desktopId, processId: desktopStore.createPowerShellProcess(desktopId, result.sessionManagerId, pid) ?? pid };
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
        const sent = runTypedLine(launch.target, launch.command);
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
      case 'command:focus': terminalRef?.goToCommandInput?.(); break;
      case 'rail:focus-toggle': toggleRailFocus(); break;
      case 'help:toggle': showKeybindingsHelp = !showKeybindingsHelp; break;
      case 'questions:open': {
        if (questions.count > 0) { questions.show(); break; }
        // No question: the panel, when it is open, takes the keyboard (its panel keys).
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
      case 'files:tree': panels.toggle('files'); break;
      case 'files:ports': panels.toggle('ports'); break;
      case 'files:env': panels.toggle('env'); break;
      case 'files:modules': panels.toggle('modules'); break;
      case 'build:open': buildStatusStore.openPanel(); break;
      case 'code:checks': void openCodePanel('checks'); break;
      case 'code:summary': void openCodePanel('codeSummary'); break;
      case 'code:modules': void openCodePanel('codeModules'); break;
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

  const { sendFrontToDock, focusDock, leaveDock, leaveRail, toggleRailFocus, focusWork } = createKeyboardPlaces({
    terminal: () => terminalRef, rail: () => sidebarRef
  });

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

  const autoSession = startAutoSession();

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
    const stop = startWindow({ restore: !autoSession.asked, power: powerFromPalette, overlayManager });
    // After it: the focus owner's key listener comes before this one.
    const stopKeys = startWindowKeys({
      runLeaderAction, handleKeybindingAction,
      openHelp: () => { showKeybindingsHelp = true; },
      terminal: () => terminalRef,
      activeOverlay: () => overlayManager.activeOverlay
    });
    return () => { stopKeys(); stop(); };
  });
</script>

<div class="app">
  <StoreDebug />
  <div class="content">
    <IsolatedRegion name="rail">
    <DesktopSidebar
      bind:this={sidebarRef}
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
      <!-- The desktops and the window's one panel for questions and pages: beside them, a sheet over them when the
           room is narrow, or popped out over the window. -->
      <NoticeFrame onFocusWork={focusWork} taken={(panels.isOpen('files') ? 280 : 0) + (panels.isOpen('ports') ? 300 : 0)}>
      {#each desktopStore.desktops as desktop (desktop.id)}
        {@const overlay = overlayManager.getOrCreateOverlay(desktop.id)}
        {@const isActive = desktop.id === desktopStore.activeDesktopId}
        {@const fgProc = (desktop.foregroundProcessId
          ? desktop.processes.find((p) => p.id === desktop.foregroundProcessId)
          : undefined) ?? desktop.processes[0]}
        {@const ftSmId = panelSession(fgProc)}
        <div class="desktop-content" class:hidden={!isActive} data-desktop-id={desktop.id}>
          {#if panels.isOpen('files')}
            <FileTreePanel process={fgProc} layer={panels.layer('files')} onClose={() => panels.close('files')}
              amongPanels={panels.isOpen('ports') || panels.isOpen('env') || panels.isOpen('modules')} />
          {/if}
          <div class="desktop-main">
            <svelte:boundary onerror={(error) => recordDiagnostic('render', '[desktop]', error)}>
              <OverlayStack
                {overlay}
                isEmptyDesktop={desktop.processes.length === 0}
                {isActive}
                desktopId={desktop.id}
                onSelectConnection={handleSelectConnection}
                onRunCommand={handleRunCommand}
              />
              {#snippet failed(error: unknown, reset)}
                <ErrorFallback error={error instanceof Error ? error : new Error(String(error))} {reset} />
              {/snippet}
            </svelte:boundary>
          </div>
          {#if panels.isOpen('ports')}
            <!-- Right-edge sibling of .filetree-panel: one drawer per desktop, scoped to that
                 desktop's foreground session, so a port always names a host you are attached to. -->
            <div class="ports-panel" style:--layer={panels.layer('ports')}>
              <PortsDrawer sessionManagerId={ftSmId} onClose={() => panels.close('ports')} />
            </div>
          {/if}
        </div>
      {/each}
      </NoticeFrame>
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
    {#if panels.isOpen('env')}
      <div class="env-panel-container" style:--layer={panels.layer('env')}>
        <EnvVarsPanel onClose={() => panels.close('env')} />
      </div>
    {/if}
    {#if panels.isOpen('modules')}
      <div class="modules-panel-container" style:--layer={panels.layer('modules')}>
        <!-- Scoped like the file tree and the ports drawer: the active desktop's foreground session. -->
        <ModulesPanel sessionManagerId={modulesSessionManagerId} onClose={() => panels.close('modules')} />
      </div>
    {/if}
  </div>
  <!-- No process taskbar: a desktop's processes are rows under it in the left rail (click to bring
       one to the front; right-click for rename, dock, detach and close; "New Process…" is on the
       desktop's menu), and the ones put away are cards on the dock. -->
  <!-- Every running transfer, whatever started it, with its progress and a Cancel. -->
  <TransfersTray />
  <IsolatedRegion name="status bar">
  <WindowStatusBar {panels} onNewSession={pickConnection} onFocusWork={focusWork} onGoto={openGoto}>
    {#snippet moreItems(close)}
      <button
        type="button"
        role="menuitem"
        class="status-btn fleet-btn"
        data-testid="status-fleet"
        onclickcapture={close}
        onclick={() => railStore.showLens('fleet')}
        title="Fleet: shared machines, their load, and what agents hold or wait for"
      >
        FLEET
      </button>
    {/snippet}
  </WindowStatusBar>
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
  <DecisionDialogs />
  <!-- A terminal's unread messages, from any view's mark. -->
  <MessagesPopover />
  <!-- A command as a form (Ctrl+Shift+F, a block's Form action, the help popup, an agent's command surface). -->
  <CommandFormOverlay />
  <!-- Loaded on first open (lazy-components.ts); cached after, so a reopen never shows a pending state. -->
  {#if settingsDialog.isOpen}
    {#await loadSettingsOverlay() then { default: SettingsOverlay }}
      <SettingsOverlay onClose={() => settingsDialog.close()} />
    {/await}
  {/if}
  {#if fleetPanel.isOpen}
    <FleetPanel onClose={() => fleetPanel.close()} onFocusAgent={focusFleetAgent} />
  {/if}
  {#if reportDialog.open}
    <ReportProblem onClose={() => reportDialog.hide()} />
  {/if}
  {#if feedbackDialog.open}
    <FeedbackDialog initialText={feedbackDialog.initialText} onClose={() => feedbackDialog.hide()} />
  {/if}
  {#if showChangelog}
    <ChangelogDialog onClose={() => (showChangelog = false)} />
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

  .ports-panel {
    width: 300px;
    flex-shrink: 0;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    border-left: 1px solid var(--border);
    background: var(--surface-base);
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

  /* A window too narrow for the panel beside the work: it lies over the work's edge, as the opened rail does
     (DesktopSidebar .overlaid), and the work keeps its width, so its terminals are not resized. Beside it, a 450 px
     panel left a 960 px window under 250 px of work, and pushed half of itself out of a 683 px one. Its × puts it away. */
  @media (max-width: 1400px) {
    .desktop-content { position: relative; }
    .ports-panel, /* on the same edge as the others: beside the work, one of them would cover it whole */
    .env-panel-container,
    .modules-panel-container {
      position: absolute;
      top: 0;
      right: 0;
      bottom: 0;
      z-index: calc(35 + var(--layer)); /* four panels: under the opened rail (40) */
      max-width: max(calc(100% - 48px), min(100%, 300px)); /* a strip of the work beside it, where there is room for one */
      box-shadow: -8px 0 24px var(--scrim-overlay);
    }
  }
</style>

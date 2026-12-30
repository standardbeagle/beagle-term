/**
 * Process state store — process CRUD, PTY session management, and process lifecycle.
 *
 * This is a sub-store of the desktop facade. It receives shared state accessors
 * via the context object and must not own any $state signals directly.
 */
import { panelTileId } from '$lib/utils/pane-tabs';
import { clipName } from '$lib/utils/clip-name';
import { refusedWhileLinkDown } from '$lib/stores/send-refusals';
import { connectFailedStatus, setupOf } from '$lib/utils/host-setup';
import { isFirstInstall } from '$lib/utils/first-install-text';
import { connectOptions } from './user-open';
import { centerFocus } from './center-focus.svelte';
import { send } from '$lib/stores/messages';
import { sendLayoutCommand } from './layout-commands';
import { hostLinks } from './host-links.svelte';
import { connectionKeyFromUri } from '$lib/utils/connection';
import { environmentStore } from '$lib/stores/environment.svelte';
import { isRemoteSessionManager, uriHost } from '$lib/utils/source';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { processSuspension } from '$lib/stores/process-suspension.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import type { AgentProcessKind, DesktopProcess, ProcessSource } from '$lib/types/desktop';
import { agentProcesses } from './agent-processes.svelte';
import { browserPanelStore } from './browser-panels.svelte';
import { servedPageLinks } from './served-page-links.svelte';
import { viewerSourceOf } from './viewer-host-lookup';
import { cliOf, type MachineConnectHooks, type OtherMachine } from './console.svelte';
import type { ConnectStanding, DesktopContext } from './desktop-shared';
import { endingOf, inlinePtyProcessOf, processPresence, successorForegroundProcessId } from './desktop-shared';
import type { ConnectionKind } from '$lib/types/session-models';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import type { OpenSessionRequest } from './process-session';
import type { SplitOptions } from '$lib/utils/pane-layout';

export interface ProcessStateDeps {
  /**
   * Makes a desktop-level PTY tile's terminal — the renderer restore also uses
   * (execution-actions `createDesktopPtyTerminal`), so a created tile and a restored one are the
   * same thing on screen.
   */
  createDesktopPtyTerminal(
    processId: string,
    tile: TileCommandSource,
    opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string; cwdOf?: string; submittedAt?: number; untyped?: true; rerun?: true }
  ): string | null;
  /** Show `processId` beside the desktop's foreground process (desktop.svelte `splitWith`). */
  splitWith?(desktopId: string, processId: string): void;
  /**
   * Show `processId` as a pane beside `targetId` (desktop-panes `addPane`); false past the pane
   * limit, when it stays a tab.
   */
  addPane?(desktopId: string, processId: string, targetId: string | null, opts?: SplitOptions): boolean;
  /** Whether `processId` is one of the desktop's panes now (desktop-panes `layoutOf`). */
  isPane?(desktopId: string, processId: string): boolean;
  /** A shell asked for on a desktop that has its console `cli`: a machine of that console (console-add.ts). */
  openInConsole(desktopId: string, cli: DesktopProcess, other: OtherMachine, opts?: MachineConnectHooks): void;
  /** Opens a PowerShell process's session as a correlated request (process-session.ts). */
  openSession(processId: string, request: OpenSessionRequest): void;
  /**
   * Ends the inline terminals a process's blocks hold: live ones are killed and their records
   * forgotten, spawns still in flight are abandoned (a late reply is killed, not bound).
   * `spawnsOnly` leaves live ones alone — a PTY tile's own process is killed by its tile.
   */
  endInlinePtys(processId: string, opts?: { spawnsOnly?: boolean }): void;
  /** The user closed a tile. True when its session is still being connected: that connect then ends its terminal. */
  closedWhileConnecting?(tile: DesktopProcess): boolean;
  /** A connect of `processId` is out, and has settled: a second one can overlap it (desktop-restore `connectsOut`). */
  connectStarted?(processId: string): { bound: boolean };
  connectSettled?(processId: string, connected: boolean): 'open' | 'overtaken' | 'ends' | 'closed';
  /** Where a process is once a connect started for it on `desktopId` settles (desktop-restore). */
  standingOf(desktopId: string, processId: string): ConnectStanding;
  /**
   * Puts a process on the dock (dock.svelte). Backgrounding is docking: a process sent out of the
   * way lands on the rail, where its card shows what it is doing, rather than in a second panel.
   */
  dock(desktopId: string, processId: string, opts?: { reveal?: boolean }): void;
  /** On the dock now (dock.svelte `isDocked`). Absent: nothing is ever docked. */
  isDocked?(desktopId: string, processId: string): boolean;
  /** Off the dock; its place in its desktop's list stays (dock.svelte `undock`). */
  undock?(desktopId: string, processId: string): void;
  /** The pane a process is folded into as a tab (pane-tabs), or null. Absent: nothing is ever folded. */
  foldedHostOf?(desktopId: string, processId: string): string | null;
  /** Brings a folded process's tab to the front of its pane. */
  showFolded?(desktopId: string, host: string, processId: string): void;
  /**
   * A page or viewer opened beside `beside`: true when that pane is a tab group and took it in as a tab (in front),
   * so it gets no pane of its own. A plain pane answers false and the tile is a pane beside it, as always.
   */
  joinTabs?(desktopId: string, beside: string, processId: string): boolean;
}

/**
 * A closed tile's terminal nobody confirmed the end of: the tile is gone, so nothing else would tell the user. "May":
 * a lost reply or an unreachable host does not say which.
 */
export function sayStillRunning(why: string): void {
  notificationStore.showToast('The terminal may still be running', why, 'warning');
}

/** After a disconnect that ended a closed tile's session: its terminal ends with it, or the user is told. */
export function settleClosedTerminal(proc: Pick<DesktopProcess, 'source'>,
  { terminalKept, terminalUnasked }: { terminalKept?: string; terminalUnasked?: string }): void {
  if (terminalKept) sayStillRunning(terminalKept);
  else if (terminalUnasked) endThroughItsHost({ source: proc.source, daemonProcessId: terminalUnasked }, 'Its computer is not connected, so it could not be ended.');
}

/** Ends a closed tile's terminal that has no session here: asked through its host, never through another one's. */
export function endThroughItsHost(proc: Pick<DesktopProcess, 'daemonProcessId' | 'source'>, whyNoRoute: string): void {
  if (!proc.daemonProcessId) return;
  const hostKey = proc.source?.uri ? connectionKeyFromUri(proc.source.uri) : 'local';
  const route = hostKey ? hostLinks.routeTo(hostKey) : undefined;
  if (!route) { sayStillRunning(whyNoRoute); return; }
  void processStore.killProcess(proc.daemonProcessId, { sessionManagerId: route })
    .then((o) => { if (!o.ok) sayStillRunning(o.message); });
}

export function createProcessState(ctx: DesktopContext, deps: ProcessStateDeps) {

  /** The connect of a tab just made, on the record of those that are out: closing the tab and opening it again sends another. */
  function firstConnect(processId: string) {
    const out = deps.connectStarted?.(processId);
    let landed = false;
    return {
      landed() { landed = true; deps.connectSettled?.(processId, true); },
      bound() { if (out) out.bound = true; },
      /** It failed, and the other one is still out or gave the tab its session: nothing to report. */
      overtaken: () => !landed && deps.connectSettled?.(processId, false) === 'overtaken'
    };
  }

  /**
   * Opens a shell on this computer, or shows the session `sessionManagerId`: the console of a desktop that has none.
   * A desktop has one console, so one that has it uses it (docs/features/cli.md): this computer is then a machine of
   * that console, and a session made for the call, in which nothing ran, ends. Answers the console's process id.
   */
  function createPowerShellProcess(desktopId: string, sessionManagerId?: string, processId?: string): string | undefined {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return undefined;
    const cli = cliOf(desktop);
    if (cli) {
      if (sessionManagerId) {
        void sessionManagerStore.disconnect(sessionManagerId, { desktopId, processId: processId ?? sessionManagerId, type: 'powershell' });
      }
      deps.openInConsole(desktopId, cli, { kind: 'local', uri: '', label: 'This computer', detail: 'this computer' });
      return cli.id;
    }

    if (!sessionManagerId) {
      // Generate the process id up front so it doubles as the local session's stable
      // key (see createSessionManager): the desktop's runspace stays isolated AND
      // reattaches to the same runspace after a page reload.
      const pid = processId ?? crypto.randomUUID();
      // The tab is the foreground from the first frame, as a "Connecting..." stub its session
      // binds to when the connect lands — the same shape as a remote open
      // (createAndConnectProcess). It used to be added only once the connect resolved (~0.5s for
      // a fresh local runspace, longer under load), and until then the desktop's previous
      // foreground was in front, ready and typeable: a command typed in that window ran there,
      // and the late add then took the foreground and hid the block it had just produced.
      ctx.addProcess(desktopId, {
        id: pid,
        type: 'powershell',
        name: 'PowerShell',
        command: 'pwsh',
        state: 'running',
        startedAt: new Date().toISOString(),
        connectionStatus: 'Connecting...'
      });
      const first = firstConnect(pid);
      sessionManagerStore.createSessionManager('local', null, undefined, pid).then((result) => {
        first.landed();
        // The stub was killed, or its desktop closed or shut down, while the connect was out:
        // nothing will address this manager again, so stop it instead of orphaning its runspace.
        const now = deps.standingOf(desktopId, pid);
        if (now.elsewhere) return;
        if (now.presence !== 'present') {
          // The stub this connect was for: its own shell is the only thing it could own.
          void sessionManagerStore.disconnect(result.sessionManagerId, { desktopId, processId: pid, type: 'powershell' });
          return;
        }
        ctx.updateProcess(now.desktopId, pid, (p) => ({ ...p, sessionManagerId: result.sessionManagerId, connectionStatus: undefined }));
        first.bound();
        deps.openSession(pid, { sessionManagerId: result.sessionManagerId, host: null });
      }).catch((err: Error) => {
        console.error('[process-state] createSessionManager failed:', err.message);
        if (first.overtaken()) return;
        // A local open that did not happen leaves nothing behind but the toast, as before.
        const now = deps.standingOf(desktopId, pid);
        if (now.presence === 'present') ctx.removeProcess(now.desktopId, pid);
        notificationStore.showToast('Connection failed', err.message, 'error',
          // Decide: the connection the user asked for did not happen, and whether to
          // retry, pick another host or carry on is their call — so it does not fade.
          // Grouped because starting up against several unreachable hosts is one
          // problem, not one per host.
          { demand: 'Decide', groupKey: 'connection:failed' });
      });
      return pid;
    }

    const resolvedProcessId = processId ?? crypto.randomUUID();
    const isRemote = isRemoteSessionManager(sessionManagerId);
    const sm = sessionManagerStore.getSessionManager(sessionManagerId);

    const hostname = sm?.connectionUri ? uriHost(sm.connectionUri) : undefined;
    const process: DesktopProcess = {
      id: resolvedProcessId,
      sessionManagerId,
      type: 'powershell',
      name: isRemote ? (hostname ?? 'Remote') : 'PowerShell',
      command: 'pwsh',
      state: 'running',
      startedAt: new Date().toISOString(),
      // Persist the connection so restore reconnects to the SAME remote host after
      // a restart/reload. Without this, sourceKind/sourceUri persist as null and a
      // restored remote desktop silently falls back to a local session.
      ...(isRemote && sm?.connectionUri
        ? { source: { kind: sm.connectionKind, uri: sm.connectionUri, cwd: sm.cwd } }
        : {}),
      // And the profile it came through, so the restore connects with the profile's policy.
      ...(sm?.profileId ? { connectionProfileId: sm.profileId } : {})
    };

    ctx.addProcess(desktopId, process);
    // Opened after the process exists, so its answer has a tab to land on. Remote: the backend
    // keys the legacy session context on the SAME id as the bridge session manager, which
    // converges proc.sessionId and proc.sessionManagerId; local: it registers the session's
    // context under that id too, so a SessionScope naming it resolves to this session.
    deps.openSession(resolvedProcessId, {
      sessionManagerId,
      host: isRemote && sm?.connectionUri ? sm.connectionUri : null
    });
    return resolvedProcessId;
  }

  // On a desktop that has its console the host becomes a machine of it; the id answered is then the console's.
  // Creates a visible process stub immediately, then connects the session manager in the
  // background. This keeps the Terminal on screen during the connection so progress steps
  // are visible rather than being hidden behind ConnectionAutocomplete.
  function createAndConnectProcess(
    desktopId: string,
    kind: ConnectionKind,
    uri: string,
    displayName: string,
    /**
     * `removeOnFailure`: the stub is a REQUEST (an `?auto-session` open), so a connect that fails
     * removes it rather than keeping a failed tab in the layout, and the toast says so under
     * `failureTitle`. Without it the stub is kept with a retry, as for a tab the user opened.
     *
     * `profileId`: the saved profile this tab opens. It is recorded on the process (so the
     * restore and the retry connect through it too) and sent with the connect, which the
     * backend then serves from the profile rather than from `uri`.
     *
     * `onConnected`: called once the connect succeeded and the tab holds its session (the Host
     * box records a typed host in the history then, so a typo that never connected is not kept).
     * `onFailed`: called when the connect failed for a tab still open (the Host box opens the
     * connection test on it, so a failure says which step broke and what to do).
     *
     * `byUser`: the user asked for this tab on this host (user-open.ts).
     */
    opts: {
      removeOnFailure?: boolean;
      failureTitle?: string;
      profileId?: string;
      onConnected?: () => void;
      onFailed?: () => void;
      byUser?: boolean;
    } = {}
  ): string {
    const cli = kind === 'mosh' ? undefined : cliOf(ctx.getDesktops().find((d) => d.id === desktopId));
    if (cli) {
      deps.openInConsole(desktopId, cli, {
        kind, uri, label: displayName || uriHost(uri), detail: kind === 'wsl' ? 'WSL' : 'SSH',
        ...(opts.profileId ? { profileId: opts.profileId } : {})
      }, { ...(opts.onConnected ? { onConnected: opts.onConnected } : {}), ...(opts.onFailed ? { onFailed: opts.onFailed } : {}) });
      return cli.id;
    }
    const processId = crypto.randomUUID();
    const hostname = uriHost(uri);
    const stub: DesktopProcess = {
      id: processId,
      // A Mosh host has no console, only terminals: the tab is one, with the login shell (as bare `/x`, see tileArgv).
      ...(kind === 'mosh'
        ? { type: 'pty' as const, command: '', args: [], sessionKey: processId }
        : { type: 'powershell' as const, command: 'pwsh' }),
      name: displayName || hostname,
      state: 'running',
      source: { kind, uri },
      ...(opts.profileId ? { connectionProfileId: opts.profileId } : {}),
      startedAt: new Date().toISOString(),
      connectionStatus: 'Connecting...'
    };

    ctx.addProcess(desktopId, stub);
    console.debug(`[connect-stub] ${processId} added to ${desktopId} for ${uri}`);

    // The process id doubles as the session key, exactly as the local paths above do: this tab
    // gets its OWN runspace on the host (its own cwd and variables) and reattaches to that same
    // runspace after a reload. Passing nothing here is what made every tab on a host share one.
    const first = firstConnect(processId);
    const connect = sessionManagerStore.createSessionManager(kind, uri, undefined, processId,
      ...connectOptions(opts.profileId, opts.byUser));
    connect.then((result) => {
      first.landed();
      const now = deps.standingOf(desktopId, processId);
      console.debug(`[connect-stub] ${processId} connected (${result.sessionManagerId}); presence=${now.presence}`);
      if (now.elsewhere) return;
      // The stub was killed (or its desktop closed) while the connect was out. Nothing will ever
      // address this session manager again — it is keyed on a process id no record holds — so
      // stop it rather than open a tab for a removed stub or leave its runspace running.
      if (now.presence !== 'present') {
        void sessionManagerStore.disconnect(result.sessionManagerId, { desktopId, processId, type: stub.type });
        return;
      }
      ctx.updateProcess(now.desktopId, processId, (p) => ({ ...p, sessionManagerId: result.sessionManagerId, connectionStatus: undefined }));
      first.bound();
      if (stub.type === 'pty') {
        deps.createDesktopPtyTerminal(processId, { command: stub.command, args: stub.args ?? [] },
          { sessionManagerId: result.sessionManagerId });
      } else {
        deps.openSession(processId, { sessionManagerId: result.sessionManagerId, host: uri });
      }
      opts.onConnected?.();
    }).catch((err: Error) => {
      const now = deps.standingOf(desktopId, processId);
      console.debug(`[connect-stub] ${processId} connect failed: ${err.message}; presence=${now.presence}`);
      // Its tab was closed and opened again meanwhile: the connect that made is out, or gave the tab its session.
      if (first.overtaken()) return;
      // The user closed the tab while it was connecting: they cancelled it. Its connect then
      // failing (or timing out) is not news, and a "Connection failed" toast for a tab they
      // already dismissed reads as a second, unrelated problem.
      if (now.presence === 'killed' || now.elsewhere) return;
      // A host that waits for the user's answer has not failed: its tab asks (FirstInstallCard).
      const asks = isFirstInstall(setupOf(err)) && !opts.removeOnFailure;
      if (!asks) opts.onFailed?.();
      if (opts.removeOnFailure) {
        // A request that did not happen leaves nothing behind but the toast that says why.
        if (now.presence === 'present') ctx.removeProcess(now.desktopId, processId);
        notificationStore.showToast(opts.failureTitle ?? 'Connection failed', `${uri}: ${err.message}`, 'error',
          { demand: 'Decide', groupKey: 'connection:failed' });
        return;
      }
      ctx.updateProcess(now.desktopId, processId, (p) => ({ ...p, connectionStatus: connectFailedStatus(err) }));
      // Recorded where every other failed connect is (desktop.svelte.ts `failPendingConnect`,
      // restore's `connectProcess`). The status text alone told nothing else that no session is
      // coming: a launcher command queued against this tab waited for good, and the tab had no
      // retry. The retry is the same rebind — the stub carries its source, and the process id is
      // the session key the first attempt used.
      if (now.presence === 'present') {
        restoreStatus.reportConnectFailure({
          processId,
          desktopId: now.desktopId,
          message: err.message,
          setup: setupOf(err),
          host: displayName || hostname,
          retry: (byUser) => { void ctx.rebindProcess?.(processId, byUser); }
        });
      }
      if (!asks) notificationStore.showToast('Connection failed', err.message, 'error',
          // Decide: the connection the user asked for did not happen, and whether to
          // retry, pick another host or carry on is their call — so it does not fade.
          // Grouped because starting up against several unreachable hosts is one
          // problem, not one per host. The tab stays, with its Retry — so the toast can go there.
          { demand: 'Decide', groupKey: 'connection:failed', origin: { desktopId: now.desktopId, processId } });
    });
    return processId;
  }

  /**
   * Creates a desktop-level PTY tile: a desktop process whose content is one terminal running
   * `command` + `args`, in its own session (keyed by the tile's id, so a reload reattaches it).
   *
   * Exactly one spawn. The tile's terminal is a PTY block made by the renderer restore uses
   * (`deps.createDesktopPtyTerminal`), and that block's InlinePtyTerminal spawns the argv on
   * mount — sized to the pane it actually has. Nothing here sends `process:spawn`: a second spawn
   * would leave one of the two running unseen. The spawn's `process:spawned` records the daemon
   * linkage on this tile (recordInlinePtySession → bindDesktopPtyDaemon), which is what restore
   * verifies after a reload.
   *
   * `options.source` places the tile on a host: a WSL or SSH source connects the tile's session
   * there, so a tile opened from a remote tab runs on that host, not locally.
   *
   * Returns the tile's process id.
   */
  function createPtyProcess(
    desktopId: string,
    command?: string,
    args?: string[],
    sessionManagerId?: string,
    options?: {
      name?: string;
      source?: { kind: ConnectionKind; uri: string };
      /** The directory the shell starts in, on the tile's host. */
      cwd?: string;
      /**
       * The daemon id of the terminal this one is opened beside (a pane's Split): the daemon starts the new shell
       * where THAT terminal is now, and `cwd` is only the fallback when it cannot say (WorkCwd.ForSpawn).
       */
      cwdOf?: string;
      /**
       * Open the tile BESIDE this process instead of in front of it: the process keeps the
       * foreground (and the keyboard) and the tile takes the split — "Terminal here" from a chat.
       */
      beside?: string;
      /**
       * With `beside`: split THAT pane this way (desktop-panes `addPane`, tmux split-window's path)
       * and give the new terminal the focus, as split-window does — a pane header's Split right /
       * Split down — unless a command was submitted after `submittedAt`. Without it, `beside` keeps the old two-way split and the keyboard where it was.
       */
      split?: SplitOptions;
      /**
       * Start it on the dock, leaving the desktop as it was: work that runs for something else (the
       * static server behind a served HTML page) and should be visible and stoppable, not in front.
       */
      docked?: boolean;
      /** The user asked for this terminal on this host (user-open.ts). */
      byUser?: boolean;
      /** It may be run again by itself after the session server went (see `TileStart.rerun`): a server started from Serve. */
      rerun?: true;
      /** When the line that opens it was submitted (ExecutionTarget.submittedAt). Left out: no typed line does. */
      submittedAt?: number;
      /** Set here for the connect's second pass, where `submittedAt` is filled in: no typed line opens it. */
      untyped?: true;
    },
    processId?: string,
    /** The key `sessionManagerId` was connected under, when this module chose it. */
    sessionKey?: string
  ): string {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return '';

    if (!sessionManagerId) {
      // Pass the process id as the SM's stable session key (mirrors
      // createPowerShellProcess): without it, session-manager.svelte gives keyless
      // local connects a random key, so the PTY's daemon runspace is unreattachable
      // AND never disconnected on kill — one orphaned runspace leaks per PTY.
      const pid = processId ?? crypto.randomUUID();
      const src = options?.source;
      // Asked for now, however long the connect takes: a command submitted meanwhile is a later one (claimSpawn).
      const asked = {
        ...options,
        ...(options?.submittedAt === undefined ? { submittedAt: Date.now(), untyped: true as const } : {})
      };
      sessionManagerStore.createSessionManager(src?.kind ?? 'local', src?.uri ?? null, undefined, pid,
        ...connectOptions(undefined, options?.byUser)).then((result) => {
        // The desktop was closed (detached) or shut down while the connect was out. The tile was
        // never added, so nothing will ever reach this session again: it is keyed on a pid no
        // record holds. Stop it rather than leave its runspace running for nobody.
        if (!ctx.getDesktops().some((d) => d.id === desktopId)) {
          void sessionManagerStore.disconnect(result.sessionManagerId, { desktopId, processId: pid, type: 'pty', sessionKey: pid });
          return;
        }
        createPtyProcess(desktopId, command, args, result.sessionManagerId, asked, pid, pid);
      }).catch((err: Error) => {
        console.error('[process-state] createSessionManager failed (PTY):', err.message);
        notificationStore.showToast('Connection failed', err.message, 'error',
          // Decide: the connection the user asked for did not happen, and whether to
          // retry, pick another host or carry on is their call — so it does not fade.
          // Grouped because starting up against several unreachable hosts is one
          // problem, not one per host.
          { demand: 'Decide', groupKey: 'connection:failed' });
      });
      return pid;
    }

    const resolvedProcessId = processId ?? crypto.randomUUID();
    const sm = sessionManagerStore.getSessionManager(sessionManagerId);
    const process: DesktopProcess = {
      id: resolvedProcessId,
      sessionManagerId,
      type: 'pty',
      name: options?.name ?? command ?? 'shell',
      nameSource: options?.name ? 'user' : 'auto',
      // Empty when omitted: the host's default shell, exactly as bare `/x` (see tileArgv).
      command: command ?? '',
      // Persisted with the record, so a restart relaunches the same argv (see tileArgv).
      args: args ?? [],
      state: 'running',
      startedAt: new Date().toISOString(),
      // Only when this call chose the key. A caller-supplied session manager's key is unknown
      // here, and restore asking the wrong session for the PTY would read it as exited.
      ...(sessionKey ? { sessionKey } : {}),
      ...(options?.cwd ? { startCwd: options.cwd } : {}),
      // The host, so restore reconnects the session on the same one (as for PowerShell tabs).
      ...((isRemoteSessionManager(sessionManagerId) || sm?.connectionKind === 'mosh') && sm?.connectionUri
        ? { source: { kind: sm.connectionKind, uri: sm.connectionUri } }
        : {})
    };

    const previousForeground = desktop.foregroundProcessId;
    // addProcess makes the tile the desktop's foreground process, so its terminal is on screen.
    ctx.addProcess(desktopId, process);
    if (options?.docked) {
      if (previousForeground) ctx.setForeground(desktopId, previousForeground);
      dockProcess(desktopId, resolvedProcessId);
    }
    const beside = options?.docked ? undefined : options?.beside;
    if (beside && ctx.getDesktops().find((d) => d.id === desktopId)?.processes.some((p) => p.id === beside)) {
      ctx.setForeground(desktopId, beside);
      if (options?.split) {
        // Past the pane limit the layout refuses, and the tile is a tab of its own, in front.
        deps.addPane?.(desktopId, resolvedProcessId, beside, options.split);
        // The front is what the command input types into: after a later command it goes back to what it was, which can
        // be another shell than `beside`.
        const later = options.submittedAt !== undefined && centerFocus.submittedAfter(desktopId, options.submittedAt);
        ctx.setForeground(desktopId, later ? (previousForeground ?? beside) : resolvedProcessId);
      } else {
        deps.splitWith?.(desktopId, resolvedProcessId);
      }
    }
    deps.createDesktopPtyTerminal(resolvedProcessId, { command: process.command, args: process.args }, {
      sessionManagerId,
      ...(options?.cwd ? { cwd: options.cwd } : {}),
      ...(options?.cwdOf ? { cwdOf: options.cwdOf } : {}),
      ...(options?.submittedAt !== undefined ? { submittedAt: options.submittedAt } : {}),
      ...(options?.untyped ? { untyped: true } : {}),
      ...(options?.rerun ? { rerun: true } : {})
    });

    return resolvedProcessId;
  }

  /**
   * Sends a process to the dock — the app's one place for work running out of the way. This was
   * called "background" (and the Shift+Alt+Down binding "Background current process") while it
   * already docked; the process state `backgrounded` still only means "not in front".
   */
  function dockProcess(desktopId: string, processId: string, opts?: { reveal?: boolean }): void {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    const proc = desktop.processes.find((p) => p.id === processId);
    if (!proc) return;

    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, state: 'backgrounded' }));
    deps.dock(desktopId, processId, opts);

    // Read again: docking a pane that had the front hands it to a neighbouring pane (desktop.svelte
    // onPlacement), and that choice must not be overridden here.
    if (ctx.getDesktops().find((d) => d.id === desktopId)?.foregroundProcessId === processId) {
      // Never null: docking a tab's only process used to empty the front, and the input then
      // read "Connecting..." for good with nothing connecting (successorForegroundProcessId).
      const nextId = successorForegroundProcessId(desktop.processes, processId,
        (id) => deps.isDocked?.(desktopId, id) ?? false);
      if (nextId !== processId) {
        ctx.setForeground(desktopId, nextId);
        const next = desktop.processes.find((p) => p.id === nextId);
        if (next?.sessionId) environmentStore.refresh(next.sessionId);
      }
    }

    if (proc.type === 'pty' && proc.sessionId) {
      send('pty:background', { sessionId: proc.sessionId });
    }
  }

  function foregroundProcess(desktopId: string, processId: string): void {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    const proc = desktop.processes.find((p) => p.id === processId);
    if (!proc) return;
    // A process folded into a pane is that pane's tab: in front means its pane in front, its tab selected.
    const host = deps.foldedHostOf?.(desktopId, processId);
    if (host && host !== processId && desktop.processes.some((p) => p.id === host)) {
      deps.showFolded?.(desktopId, host, processId);
      foregroundProcess(desktopId, host);
      return;
    }

    if (desktop.foregroundProcessId && desktop.foregroundProcessId !== processId) {
      const currentFg = desktop.processes.find((p) => p.id === desktop.foregroundProcessId);
      if (currentFg && currentFg.state === 'running') {
        ctx.updateProcess(desktopId, currentFg.id, (p) => ({ ...p, state: 'backgrounded' }));
      }
    }

    // In front means off the dock: a process is either on the rail or on the desktop, never
    // shown in front while its card still says it is docked (dock.svelte.ts). Its place
    // in the desktop's list stays.
    if (deps.isDocked?.(desktopId, processId)) deps.undock?.(desktopId, processId);

    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, state: 'running' }));
    ctx.setForeground(desktopId, processId);

    if (proc.type === 'pty' && proc.sessionId) {
      send('pty:foreground', { sessionId: proc.sessionId });
    }
    // Bringing a Ctrl+Z-suspended terminal to the front is `fg`: a program left stopped in front
    // would be a terminal that ignores every key. A no-op for one that is not suspended.
    if (proc.type === 'pty') void processSuspension.resume(proc.daemonProcessId, proc.sessionManagerId);

    if (proc.sessionId) {
      environmentStore.refresh(proc.sessionId);
    }
  }

  /**
   * The user's end of `proc` in its session manager: one `sm:disconnect` saying which process is
   * ending (desktop-shared `endingOf`); the backend reads what that names from the layout record.
   * The daemon decides what that ends (SessionManagerStopRule) and keeps everything else in the
   * manager — a pane on another desktop, another window's tab — answering `retained`. This window
   * never judges whether it is the manager's "last user": it cannot see detached desktops or other
   * windows, and that judgement disposed managers they still used.
   *
   * A PowerShell tab's GUI-side bridge registration (`closeSession`) is closed only once the daemon
   * confirmed the manager is gone; a retained manager may still be reached through it.
   */
  function endInSessionManager(
    desktopId: string,
    proc: Pick<DesktopProcess, 'id' | 'type' | 'sessionKey' | 'daemonProcessId' | 'sessionManagerId' | 'sessionId' | 'source'>,
    shownDaemonIds: readonly string[] = [],
    { alreadyGone = false }: { alreadyGone?: boolean } = {}
  ): void {
    if (!proc.sessionManagerId) return;
    const closeGuiSide = proc.type === 'powershell' ? proc.sessionId : undefined;
    void sessionManagerStore.disconnect(proc.sessionManagerId, endingOf(desktopId, proc, shownDaemonIds)).then(({ retained, ...terminal }) => {
      // A process that had already ended has no terminal to warn about, whatever its host answered.
      if (!alreadyGone) settleClosedTerminal(proc, terminal);
      if (closeGuiSide && !retained) send('closeSession', { sessionId: closeGuiSide });
    });
  }

  /** The daemon ids of the live inline terminals `processId`'s blocks hold (facts for `endingOf`). */
  function liveInlineDaemonIds(processId: string): string[] {
    // A block not yet on screen since a reload has no live binding but still runs its terminal.
    return (ctx.getProcessState(processId)?.executions ?? [])
      .map((e) => inlinePtyProcessOf(ctx, e))
      .filter((id): id is string => !!id);
  }

  function killProcess(desktopId: string, processId: string): void {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    const proc = desktop.processes.find((p) => p.id === processId);
    if (!proc) return;
    if (refusedWhileLinkDown()) return;

    // Closing a process is the user's end of everything it shows. Its blocks go with it, and an
    // inline terminal in one of them used to run on unseen — its attachment row still naming the
    // removed process, so no restore could claim it either. The backend names them to the daemon
    // from their attachment rows (DesktopStopNames.NamedForProcess), plus the ones this page holds
    // live — read before they are ended, since a row lags its spawn.
    const shownInline = liveInlineDaemonIds(processId);
    deps.endInlinePtys(processId, { spawnsOnly: proc.type === 'pty' });
    restoreStatus.clearVerifyFailureOf(processId);

    if (proc.type === 'agent') {
      // The chat is what the process shows; ending it is the user's end of the agent. The overlay
      // removes the process once its chat is closed — through this function again, which then
      // finds nothing to close — so this call is done if that already happened.
      agentProcesses.closeChat(desktopId, processId);
      if (processPresence(ctx.getDesktops(), desktopId, processId) !== 'present') return;
    } else if (proc.type === 'browser') {
      // A page in the window: nothing in any session manager. Its page, caller and watch go here.
      browserPanelStore.forget(processId);
      // A served HTML page's static server, when this panel started it, goes with it.
      servedPageLinks.panelClosed(processId);
    } else if (proc.type === 'panel') {
      // A peeled-out panel: closing it closes its panel (the surface is dismissed, the widget panel closed),
      // or the panel would come straight back as a tab of the pane it came from. Its program keeps running.
      // A host that refuses or does not answer leaves the panel up: it shows as its pane's tab again (already seen,
      // so it does not take the front), and the user is told why.
      // Loaded at the close, not with this module: it brings the surfaces store, which subscribes as it loads.
      const key = proc.command ?? '';
      const desktopIds = ctx.getDesktops().map((d) => d.id);
      void import('./panel-views.svelte')
        .then((m) => m.closePanelView(key, desktopIds))
        .then((why) => {
          if (why) notificationStore.showToast('The panel is still open', why, 'warning');
        });
    } else if (proc.type === 'powershell') {
      // Names its own shell (and the inline terminals it shows); sm:disconnect routes through the
      // bridge registry keyed by sessionManagerId, not the process .sessionId.
      endInSessionManager(desktopId, proc, shownInline);
    } else if (proc.type === 'pty') {
      // Three id spaces meet here: proc.id (the client tile, which is also the session key of a
      // tile's own session), proc.sessionId (the legacy pty:* space, never set for a process:spawn
      // PTY), and daemonProcessId (the id the daemon assigned at spawn — the terminal itself).
      // Without the daemon end the tile went and the shell kept running.
      //
      // One disconnect naming the tile's terminal (and its own session, when keyed on the tile):
      // a tile with no daemonProcessId yet names its session and the terminal its block shows, never "every
      // process the manager runs" — a docked or moved terminal's manager holds others' terminals.
      if (proc.sessionManagerId) endInSessionManager(desktopId, proc, shownInline);
      else if (proc.daemonProcessId && !deps.closedWhileConnecting?.(proc)) {
        // Its session never connected. One still connecting ends it, or says why not, when the connect settles
        // (desktop-restore `releaseClosedTile`).
        endThroughItsHost(proc, 'Its computer is not connected, so it could not be ended.');
      }

      if (proc.sessionId) send('pty:close', { sessionId: proc.sessionId });
    }

    ctx.removeProcess(desktopId, processId);
  }

  /**
   * True when `processId` is already gone and holds nothing still running — what the user can clear
   * off a desktop by hand (dismissProcess). Gone means exited, or a tile whose own terminal a daemon
   * restart took ("session lost": its row survives, its process does not). A process that holds a
   * live inline terminal never qualifies: removing it would orphan that terminal, and this action
   * must never cost the user running work.
   */
  function canDismissProcess(desktopId: string, processId: string): boolean {
    const proc = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc) return false;
    const lostTile = proc.type === 'pty' && !!proc.daemonProcessId
      && interruptions.reasonFor(proc.daemonProcessId) === 'daemon-restarted';
    if (proc.state !== 'exited' && !lostTile) return false;
    // A terminal still bound to a session a restart took is a tombstone, not running work.
    return !(ctx.getProcessState(processId)?.executions ?? []).some((e) => {
      if (e.endTime || e.lostSessionId) return false;
      const session = ctx.getLiveInlinePtySession(e.id);
      return !!session && interruptions.reasonFor(session) !== 'daemon-restarted';
    });
  }

  /**
   * True when closing `processId` would end work that is still running — what Close asks about
   * before it ends it (process-close.ts). An agent that has not exited and a terminal tile that has
   * not exited are running work by being there; a shell only while a command or an inline terminal
   * in it is still going. A browser page, a connect still in flight and anything already gone
   * (canDismissProcess) are not: closing them costs nothing that is running.
   */
  function processHoldsRunningWork(desktopId: string, processId: string): boolean {
    const proc = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc || proc.state === 'exited' || proc.connectionStatus === 'Connecting...') return false;
    if (canDismissProcess(desktopId, processId)) return false;
    if (proc.type === 'agent' || proc.type === 'pty') return true;
    if (proc.type !== 'powershell') return false;
    return (ctx.getProcessState(processId)?.executions ?? []).some((e) =>
      (!e.endTime && !e.dismissed && !e.lostSessionId) || !!ctx.getLiveInlinePtySession(e.id));
  }

  /**
   * Clears a gone process off its desktop: UI cleanup, never a stop. Unlike killProcess it sends no
   * kill and refuses anything still running (canDismissProcess).
   *
   * Its restart casualties are dismissed first, through their reporters' own retire: that forgets
   * their layout rows, which `desktop:removeProcess` keeps — left behind, they were adopted by the
   * desktop's anchor and reported lost again on the next reload. A lost tile's retire removes the
   * tile itself. Whatever is left is removed here, ending what it named in its session manager
   * (endInSessionManager), since a dead tile's per-process runspace otherwise outlives it on the daemon.
   */
  function dismissProcess(desktopId: string, processId: string): boolean {
    if (!canDismissProcess(desktopId, processId) || refusedWhileLinkDown()) return false;
    for (const sessionId of interruptions.restartCasualtiesFor(processId)) interruptions.dismissSession(sessionId);
    const proc = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc) return true;
    endInSessionManager(desktopId, proc, [], { alreadyGone: true });
    ctx.removeProcess(desktopId, processId);
    return true;
  }

  function renameProcess(desktopId: string, processId: string, name: string) {
    name = clipName(name);
    // Every caller names the process on purpose (Rename, /rename, a pane title, the CLI): a chosen
    // name, which leads over the project wherever the process is listed (`chosenName`).
    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, name, nameSource: 'user' }));
    // Persisted: the rename used to live in this store alone, so the process came back under its
    // old name on every reload.
    sendLayoutCommand('desktop:updateProcess', { processId, name, nameSource: 'user' });
  }

  // --- PTY-specific session management ---

  function findPtyProcessBySessionId(sessionId: string): { desktopId: string; processId: string } | undefined {
    for (const desktop of ctx.getDesktops()) {
      const proc = desktop.processes.find((p) => p.type === 'pty' && p.sessionId === sessionId);
      if (proc) return { desktopId: desktop.id, processId: proc.id };
    }
    return undefined;
  }

  function closePtySession(sessionId: string): void {
    const match = findPtyProcessBySessionId(sessionId);
    if (!match) return;
    send('pty:close', { sessionId });
    killProcess(match.desktopId, match.processId);
  }

  function detachPtySession(sessionId: string): void {
    const match = findPtyProcessBySessionId(sessionId);
    if (!match) return;
    send('pty:detach', { sessionId });
    ctx.updateProcess(match.desktopId, match.processId, (p) => ({ ...p, state: 'detached' }));
  }

  function reattachPtySession(sessionId: string): void {
    send('pty:foreground', { sessionId });
  }

  function renamePtySession(sessionId: string, name: string): void {
    const match = findPtyProcessBySessionId(sessionId);
    if (!match) return;
    name = clipName(name);
    ctx.updateProcess(match.desktopId, match.processId, (p) => ({ ...p, name, nameSource: 'user' }));
    sendLayoutCommand('desktop:updateProcess', { processId: match.processId, name, nameSource: 'user' });
    send('session:rename', { sessionId, name });
  }

  function dockPtySession(sessionId: string): void {
    const match = findPtyProcessBySessionId(sessionId);
    if (!match) return;
    // dockProcess tells the backend; sending it here as well announced it twice.
    dockProcess(match.desktopId, match.processId);
  }

  function foregroundPtySession(sessionId: string): void {
    send('pty:foreground', { sessionId });
  }

  // --- Convenience methods for foreground process ---

  function killForegroundProcess() {
    const desktop = ctx.getActiveDesktop();
    if (!desktop?.foregroundProcessId) return;
    killProcess(desktop.id, desktop.foregroundProcessId);
  }

  function killAllProcesses() {
    const desktop = ctx.getActiveDesktop();
    if (!desktop) return;
    for (const proc of desktop.processes) {
      if (proc.state !== 'exited') {
        killProcess(desktop.id, proc.id);
      }
    }
  }

  /**
   * Adds the `agent` process that presents a chat. A chat the user just opened takes the front
   * (`foreground`), as a new terminal tile does; one restore brings back beside the processes that
   * were already there does not, so the foreground the desktop had survives the reload.
   */
  function addAgentProcess(
    desktopId: string,
    agent: { kind: AgentProcessKind; name: string; chatId?: string; foreground: boolean }
  ): string | null {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return null;
    const previous = desktop.foregroundProcessId;
    const process: DesktopProcess = {
      id: crypto.randomUUID(),
      type: 'agent',
      name: agent.name,
      command: agent.kind,
      agentKind: agent.kind,
      ...(agent.chatId ? { agentChatId: agent.chatId } : {}),
      state: agent.foreground ? 'running' : 'backgrounded',
      startedAt: new Date().toISOString()
    };
    if (agent.foreground && previous) {
      const currentFg = desktop.processes.find((p) => p.id === previous);
      if (currentFg?.state === 'running') {
        ctx.updateProcess(desktopId, currentFg.id, (p) => ({ ...p, state: 'backgrounded' }));
      }
    }
    ctx.addProcess(desktopId, process);
    if (!agent.foreground && previous) ctx.setForeground(desktopId, previous);
    return process.id;
  }

  /**
   * Adds the `browser` process that places a browser panel (its id is the panel's). A panel the user
   * or an agent just opened is shown as a pane beside what is in front — the keyboard stays where it
   * was, as the side column it replaces left it — or in front when there is nothing beside it to
   * show or the pane limit is reached. `show: false` (a legacy panel adopted on restore) adds it
   * docked, leaving the desktop as it was.
   */
  function addBrowserProcess(
    desktopId: string,
    panel: { id: string; url: string; name: string },
    opts: { show?: boolean; beside?: string } = {}
  ): string | null {
    return addTileProcess(desktopId, { id: panel.id, type: 'browser', name: panel.name, command: panel.url }, opts);
  }

  /**
   * Adds the `viewer` process that shows a file or folder as a pane, placed as a browser panel is:
   * beside the terminal that asked (`beside`), else beside what is in front. `owner` is the desktop
   * process whose session reads the file (its host's file); absent reads it on this machine. `host`
   * is the host the file is on when the caller knows it better than the owner can say — the folder
   * panel a file was opened from, the host a `viewer open --panel` came from — and wins over the
   * owner's: an owner that has not connected yet, or has gone, still names no host.
   */
  function addViewerProcess(
    desktopId: string,
    viewer: { id?: string; path: string; name: string; owner?: string | null; host?: ProcessSource | null },
    opts: { show?: boolean; beside?: string } = {}
  ): string | null {
    // The host the file is on, recorded on the viewer's own row: the owner's process id is the
    // durable binding, and when the owner is gone the viewer falls back to any live session on that
    // host — never to this machine, where the same path is another file (viewer-owner.ts).
    const ownerProcess = viewer.owner
      ? ctx.getDesktops().flatMap((d) => d.processes).find((p) => p.id === viewer.owner) ?? ctx.shellRow(viewer.owner)
      : undefined;
    const named = viewer.host && viewer.host.kind !== 'local' && viewer.host.uri ? viewer.host : undefined;
    const host = named ?? viewerSourceOf(ownerProcess);
    return addTileProcess(desktopId, {
      id: viewer.id ?? crypto.randomUUID(), type: 'viewer', name: viewer.name, command: viewer.path,
      ...(viewer.owner ? { viewerOwnerProcessId: viewer.owner } : {}),
      ...(host?.uri ? { viewerHost: { kind: host.kind, uri: host.uri } } : {})
    }, opts);
  }

  /**
   * Adds the `panel` process a panel peeled out of its pane's tab group is shown in (pane-tab-peel.ts): a
   * tile beside the pane it came from (`beside`), else beside what is in front; `show: false` docks it.
   * `key` is the tab key of what it shows, `host` the pane it came from.
   */
  function addPanelProcess(
    desktopId: string,
    panel: { id?: string; key: string; name: string; host: string },
    opts: { show?: boolean; beside?: string } = {}
  ): string | null {
    return addTileProcess(desktopId, {
      id: panel.id ?? panelTileId(panel.key), type: 'panel', name: panel.name, command: panel.key, panelHostProcessId: panel.host
    }, opts);
  }

  /** Points a viewer process at another file or folder (a folder panel navigating, a pin to the resolved path). */
  function updateViewerProcess(processId: string, change: { path: string; name?: string }): void {
    const owner = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId && p.type === 'viewer'));
    const proc = owner?.processes.find((p) => p.id === processId);
    if (!owner || !proc) return;
    const name = clipName(change.name?.trim() || proc.name);
    if (proc.command === change.path && proc.name === name) return;
    ctx.updateProcess(owner.id, processId, (p) => ({ ...p, command: change.path, name }));
    sendLayoutCommand('desktop:updateProcess', { processId, command: change.path, name });
  }

  /**
   * A view tile (a browser panel, a viewer): shown as a pane beside what is in front — the keyboard
   * stays where it was — or in front when there is nothing beside it to show or the pane limit is
   * reached. `show: false` adds it docked, leaving the desktop as it was.
   */
  function addTileProcess(
    desktopId: string,
    row: Pick<DesktopProcess, 'id' | 'type' | 'name' | 'command' | 'viewerOwnerProcessId' | 'viewerHost' | 'panelHostProcessId'>,
    opts: { show?: boolean; beside?: string } = {}
  ): string | null {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop || desktop.processes.some((p) => p.id === row.id)) return null;
    const previous = desktop.foregroundProcessId;
    const show = opts.show !== false;
    ctx.addProcess(desktopId, {
      ...row,
      state: show ? 'running' : 'backgrounded',
      startedAt: new Date().toISOString()
    });
    if (!show) {
      if (previous) ctx.setForeground(desktopId, previous);
      deps.dock(desktopId, row.id);
      return row.id;
    }
    if (previous && previous !== row.id) {
      ctx.setForeground(desktopId, previous);
      // Beside the terminal that opened it (its pane, its column), when it is on this desktop; never
      // beside whatever happens to be focused instead.
      // A terminal behind another tab or on the dock is not on screen: splitting it would make a layout
      // without the foreground, which shows nothing new, so the tile then goes beside the foreground.
      const beside = opts.beside && opts.beside !== row.id
        && (opts.beside === previous || deps.isPane?.(desktopId, opts.beside)) ? opts.beside : previous;
      if (opts.beside && deps.joinTabs?.(desktopId, beside, row.id)) {
        foregroundProcess(desktopId, beside);
        return row.id;
      }
      if (!deps.addPane?.(desktopId, row.id, beside)) foregroundProcess(desktopId, row.id);
    }
    return row.id;
  }

  /** Records where a browser panel's page is now: its address (the row's command) and title (its name). */
  function updateBrowserProcess(processId: string, change: { url?: string; title?: string }): void {
    const owner = ctx.getDesktops().find((d) => d.processes.some((p) => p.id === processId && p.type === 'browser'));
    if (!owner) return;
    // A page's title can be any length; refused for it, the new address was lost with it.
    const name = clipName(change.title?.trim() ?? '') || undefined;
    ctx.updateProcess(owner.id, processId, (p) => ({
      ...p,
      ...(change.url ? { command: change.url } : {}),
      ...(name ? { name } : {})
    }));
    const payload: Record<string, unknown> = { processId };
    if (change.url) payload.command = change.url;
    if (name) payload.name = name;
    if (Object.keys(payload).length > 1) sendLayoutCommand('desktop:updateProcess', payload);
  }

  /**
   * Records which chat an agent process presents, once the chat is bound (its session id, or for
   * /claude its daemon process id). Persisted as the row's session key so a reload reopens the chat
   * into this process.
   */
  function bindAgentChat(desktopId: string, processId: string, chatId: string): void {
    const proc = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc || proc.type !== 'agent' || proc.agentChatId === chatId) return;
    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, agentChatId: chatId }));
    sendLayoutCommand('desktop:updateProcess', { processId, sessionKey: chatId });
  }

  return {
    addAgentProcess,
    addBrowserProcess,
    updateBrowserProcess,
    addViewerProcess,
    addPanelProcess,
    updateViewerProcess,
    bindAgentChat,
    createPowerShellProcess,
    createAndConnectProcess,
    createPtyProcess,
    dockProcess,
    foregroundProcess,
    killProcess,
    canDismissProcess,
    processHoldsRunningWork,
    liveInlineDaemonIds,
    dismissProcess,
    renameProcess,
    closePtySession,
    detachPtySession,
    reattachPtySession,
    renamePtySession,
    dockPtySession,
    foregroundPtySession,
    killForegroundProcess,
    killAllProcesses
  };
}

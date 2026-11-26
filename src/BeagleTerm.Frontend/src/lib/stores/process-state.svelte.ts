/**
 * Process state store — process CRUD, PTY session management, and process lifecycle.
 *
 * This is a sub-store of the desktop facade. It receives shared state accessors
 * via the context object and must not own any $state signals directly.
 */
import { send } from '$lib/stores/messages';
import { sendLayoutCommand } from './layout-commands';
import { environmentStore } from '$lib/stores/environment.svelte';
import { isRemoteSessionManager, uriHost } from '$lib/utils/source';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { processSuspension } from '$lib/stores/process-suspension.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import type { AgentProcessKind, DesktopProcess } from '$lib/types/desktop';
import { agentProcesses } from './agent-processes.svelte';
import type { DesktopContext } from './desktop-shared';
import { isLastUserOfSessionManager, processPresence, successorForegroundProcessId } from './desktop-shared';
import type { ConnectionKind } from '$lib/types/session-models';
import type { TileCommandSource } from '$lib/utils/desktop-pty-tile';
import type { OpenSessionRequest } from './process-session';

export interface ProcessStateDeps {
  /**
   * Makes a desktop-level PTY tile's terminal — the renderer restore also uses
   * (execution-actions `createDesktopPtyTerminal`), so a created tile and a restored one are the
   * same thing on screen.
   */
  createDesktopPtyTerminal(
    processId: string,
    tile: TileCommandSource,
    opts: { sessionManagerId: string; attachSessionId?: string; cwd?: string }
  ): string | null;
  /** Show `processId` beside the desktop's foreground process (desktop.svelte `splitWith`). */
  splitWith?(desktopId: string, processId: string): void;
  /** Opens a PowerShell process's session as a correlated request (process-session.ts). */
  openSession(processId: string, request: OpenSessionRequest): void;
  /**
   * Ends the inline terminals a process's blocks hold: live ones are killed and their records
   * forgotten, spawns still in flight are abandoned (a late reply is killed, not bound).
   * `spawnsOnly` leaves live ones alone — a PTY tile's own process is killed by its tile.
   */
  endInlinePtys(processId: string, opts?: { spawnsOnly?: boolean }): void;
  /**
   * Puts a process on the dock (dock.svelte). Backgrounding is docking: a process sent out of the
   * way lands on the rail, where its card shows what it is doing, rather than in a second panel.
   */
  dock(desktopId: string, processId: string): void;
}

export function createProcessState(ctx: DesktopContext, deps: ProcessStateDeps) {

  function createPowerShellProcess(desktopId: string, sessionManagerId?: string, processId?: string): void {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;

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
      sessionManagerStore.createSessionManager('local', null, undefined, pid).then((result) => {
        // The stub was killed, or its desktop closed or shut down, while the connect was out:
        // nothing will address this manager again, so stop it instead of orphaning its runspace.
        if (processPresence(ctx.getDesktops(), desktopId, pid) !== 'present') {
          if (isLastProcessUsingSm(result.sessionManagerId, pid)) {
            sessionManagerStore.disconnect(result.sessionManagerId);
          }
          return;
        }
        ctx.updateProcess(desktopId, pid, (p) => ({ ...p, sessionManagerId: result.sessionManagerId, connectionStatus: undefined }));
        deps.openSession(pid, { sessionManagerId: result.sessionManagerId, host: null });
      }).catch((err: Error) => {
        console.error('[process-state] createSessionManager failed:', err.message);
        // A local open that did not happen leaves nothing behind but the toast, as before.
        if (processPresence(ctx.getDesktops(), desktopId, pid) === 'present') {
          ctx.removeProcess(desktopId, pid);
        }
        notificationStore.showToast('Connection failed', err.message, 'error',
          // Decide: the connection the user asked for did not happen, and whether to
          // retry, pick another host or carry on is their call — so it does not fade.
          // Grouped because starting up against several unreachable hosts is one
          // problem, not one per host.
          { demand: 'Decide', groupKey: 'connection:failed' });
      });
      return;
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
  }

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
     */
    opts: { removeOnFailure?: boolean; failureTitle?: string; profileId?: string } = {}
  ): string {
    const processId = crypto.randomUUID();
    const hostname = uriHost(uri);
    const stub: DesktopProcess = {
      id: processId,
      type: 'powershell',
      name: displayName || hostname,
      command: 'pwsh',
      state: 'running',
      source: { kind, uri },
      ...(opts.profileId ? { connectionProfileId: opts.profileId } : {}),
      startedAt: new Date().toISOString(),
      connectionStatus: 'Connecting...'
    };

    ctx.addProcess(desktopId, stub);

    // The process id doubles as the session key, exactly as the local paths above do: this tab
    // gets its OWN runspace on the host (its own cwd and variables) and reattaches to that same
    // runspace after a reload. Passing nothing here is what made every tab on a host share one.
    const connect = opts.profileId
      ? sessionManagerStore.createSessionManager(kind, uri, undefined, processId, { profileId: opts.profileId })
      : sessionManagerStore.createSessionManager(kind, uri, undefined, processId);
    connect.then((result) => {
      // The stub was killed (or its desktop closed) while the connect was out. Nothing will ever
      // address this session manager again — it is keyed on a process id no record holds — so
      // stop it rather than open a tab for a removed stub or leave its runspace running.
      if (processPresence(ctx.getDesktops(), desktopId, processId) !== 'present') {
        if (isLastProcessUsingSm(result.sessionManagerId, processId)) {
          sessionManagerStore.disconnect(result.sessionManagerId);
        }
        return;
      }
      ctx.updateProcess(desktopId, processId, (p) => ({ ...p, sessionManagerId: result.sessionManagerId, connectionStatus: undefined }));
      deps.openSession(processId, { sessionManagerId: result.sessionManagerId, host: uri });
    }).catch((err: Error) => {
      // The user closed the tab while it was connecting: they cancelled it. Its connect then
      // failing (or timing out) is not news, and a "Connection failed" toast for a tab they
      // already dismissed reads as a second, unrelated problem.
      if (processPresence(ctx.getDesktops(), desktopId, processId) === 'killed') return;
      if (opts.removeOnFailure) {
        // A request that did not happen leaves nothing behind but the toast that says why.
        if (processPresence(ctx.getDesktops(), desktopId, processId) === 'present') {
          ctx.removeProcess(desktopId, processId);
        }
        notificationStore.showToast(opts.failureTitle ?? 'Connection failed', `${uri}: ${err.message}`, 'error',
          { demand: 'Decide', groupKey: 'connection:failed' });
        return;
      }
      ctx.updateProcess(desktopId, processId, (p) => ({ ...p, connectionStatus: `Connection failed: ${err.message}` }));
      // Recorded where every other failed connect is (desktop.svelte.ts `failPendingConnect`,
      // restore's `connectProcess`). The status text alone told nothing else that no session is
      // coming: a launcher command queued against this tab waited for good, and the tab had no
      // retry. The retry is the same rebind — the stub carries its source, and the process id is
      // the session key the first attempt used.
      if (processPresence(ctx.getDesktops(), desktopId, processId) === 'present') {
        restoreStatus.reportConnectFailure({
          processId,
          desktopId,
          message: err.message,
          retry: () => { void ctx.rebindProcess?.(processId); }
        });
      }
      notificationStore.showToast('Connection failed', err.message, 'error',
          // Decide: the connection the user asked for did not happen, and whether to
          // retry, pick another host or carry on is their call — so it does not fade.
          // Grouped because starting up against several unreachable hosts is one
          // problem, not one per host. The tab stays, with its Retry — so the toast can go there.
          { demand: 'Decide', groupKey: 'connection:failed', origin: { desktopId, processId } });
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
       * Open the tile BESIDE this process instead of in front of it: the process keeps the
       * foreground (and the keyboard) and the tile takes the split — "Terminal here" from a chat.
       */
      beside?: string;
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
      sessionManagerStore.createSessionManager(src?.kind ?? 'local', src?.uri ?? null, undefined, pid).then((result) => {
        // The desktop was closed (detached) or shut down while the connect was out. The tile was
        // never added, so nothing will ever reach this session again: it is keyed on a pid no
        // record holds. Stop it rather than leave its runspace running for nobody.
        if (!ctx.getDesktops().some((d) => d.id === desktopId)) {
          sessionManagerStore.disconnect(result.sessionManagerId);
          return;
        }
        createPtyProcess(desktopId, command, args, result.sessionManagerId, options, pid, pid);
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
      ...(isRemoteSessionManager(sessionManagerId) && sm?.connectionUri
        ? { source: { kind: sm.connectionKind, uri: sm.connectionUri } }
        : {})
    };

    // addProcess makes the tile the desktop's foreground process, so its terminal is on screen.
    ctx.addProcess(desktopId, process);
    const beside = options?.beside;
    if (beside && ctx.getDesktops().find((d) => d.id === desktopId)?.processes.some((p) => p.id === beside)) {
      ctx.setForeground(desktopId, beside);
      deps.splitWith?.(desktopId, resolvedProcessId);
    }
    deps.createDesktopPtyTerminal(resolvedProcessId, { command: process.command, args: process.args }, {
      sessionManagerId,
      ...(options?.cwd ? { cwd: options.cwd } : {})
    });

    return resolvedProcessId;
  }

  function backgroundProcess(desktopId: string, processId: string): void {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    const proc = desktop.processes.find((p) => p.id === processId);
    if (!proc) return;

    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, state: 'backgrounded' }));
    deps.dock(desktopId, processId);

    if (desktop.foregroundProcessId === processId) {
      // Never null: docking a tab's only process used to empty the front, and the input then
      // read "Connecting..." for good with nothing connecting (successorForegroundProcessId).
      const nextId = successorForegroundProcessId(desktop.processes, processId);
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

    if (desktop.foregroundProcessId && desktop.foregroundProcessId !== processId) {
      const currentFg = desktop.processes.find((p) => p.id === desktop.foregroundProcessId);
      if (currentFg && currentFg.state === 'running') {
        ctx.updateProcess(desktopId, currentFg.id, (p) => ({ ...p, state: 'backgrounded' }));
      }
    }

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

  // Remote session managers can be SHARED: sm:disconnect fully disposes the
  // SessionManagerInstance on the daemon, so it must only fire when THIS is the last process
  // using that sm — otherwise killing one of two processes on the same remote host disposes the
  // survivor's runspace. Scans ALL tabs. The one rule, shared with restore (desktop-shared).
  function isLastProcessUsingSm(sessionManagerId: string, excludeProcessId: string): boolean {
    return isLastUserOfSessionManager(ctx.getDesktops(), sessionManagerId, excludeProcessId);
  }

  function killProcess(desktopId: string, processId: string): void {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    const proc = desktop.processes.find((p) => p.id === processId);
    if (!proc) return;

    // Closing a process is the user's end of everything it shows. Its blocks go with it, and an
    // inline terminal in one of them used to run on unseen — its attachment row still naming the
    // removed process, so no restore could claim it either.
    deps.endInlinePtys(processId, { spawnsOnly: proc.type === 'pty' });

    if (proc.type === 'agent') {
      // The chat is what the process shows; ending it is the user's end of the agent. The overlay
      // removes the process once its chat is closed — through this function again, which then
      // finds nothing to close — so this call is done if that already happened.
      agentProcesses.closeChat(desktopId, processId);
      if (processPresence(ctx.getDesktops(), desktopId, processId) !== 'present') return;
    } else if (proc.type === 'powershell') {
      // sm:disconnect routes through the bridge registry keyed by sessionManagerId,
      // not the process .sessionId (a different id space on remote channels). Only
      // send it when no OTHER process still shares this sessionManagerId, or we'd
      // dispose a runspace a sibling remote process is still using.
      const lastUser = !proc.sessionManagerId || isLastProcessUsingSm(proc.sessionManagerId, processId);
      if (proc.sessionManagerId && lastUser) {
        send('sm:disconnect', { sessionManagerId: proc.sessionManagerId });
      }
      // sm:disconnect stops the DAEMON-side manager only. A local powershell tile also owns
      // a GUI-side registration (its bridge context) that nothing else closes:
      // page reloads and tile kills both used to leak it. closeSession is the same
      // last-user guard because a shared remote context must outlive a sibling's kill.
      if (proc.sessionId && lastUser) {
        send('closeSession', { sessionId: proc.sessionId });
      }
    } else if (proc.type === 'pty') {
      // Kill the SERVER-side process explicitly.
      //
      // Three id spaces meet here and only one of them can kill anything:
      //   proc.id                 client-generated UUID for the desktop tile
      //   proc.sessionId          the legacy pty:* space — NEVER set for a PTY created
      //                           through process:spawn, so the pty:close below is dead code
      //                           for every PTY the app actually creates today
      //   processStore's model id the id the SERVER assigned at spawn — the only one
      //                           process:kill accepts
      //
      // Without this the kill removed the tile and disposed the session manager, and the
      // shell kept running: the UI said gone, the OS disagreed. Orphans then accumulated
      // until the daemon degraded.
      //
      // Looked up by sessionManagerId because a PTY's SessionManagerInstance is per-process
      // (see createPtyProcess), so this resolves to exactly this PTY's server process.
      //
      // A tile that knows its daemon process kills exactly that one: a tile docked from an inline
      // terminal shares its PowerShell process's session manager (inline-pty-dock.ts), and killing
      // everything that manager runs would take the PowerShell tab's other terminals with it.
      if (proc.daemonProcessId) {
        void processStore.killProcess(proc.daemonProcessId, { sessionManagerId: proc.sessionManagerId });
      } else if (proc.sessionManagerId) {
        for (const serverProc of processStore.getProcessesForSessionManager(proc.sessionManagerId)) {
          processStore.killProcess(serverProc.id);
        }
      }

      if (proc.sessionId) send('pty:close', { sessionId: proc.sessionId });
      // A PTY's SessionManagerInstance is per-process (stable-keyed on the process id),
      // so it must be disposed on kill or its daemon runspace leaks. Apply the same
      // last-user guard as powershell in case a future flow ever shares a PTY's sm.
      if (proc.sessionManagerId && isLastProcessUsingSm(proc.sessionManagerId, processId)) {
        send('sm:disconnect', { sessionManagerId: proc.sessionManagerId });
      }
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
   * Clears a gone process off its desktop: UI cleanup, never a stop. Unlike killProcess it sends no
   * kill and refuses anything still running (canDismissProcess).
   *
   * Its restart casualties are dismissed first, through their reporters' own retire: that forgets
   * their layout rows, which `desktop:removeProcess` keeps — left behind, they were adopted by the
   * desktop's anchor and reported lost again on the next reload. A lost tile's retire removes the
   * tile itself. Whatever is left is removed here, releasing its session manager under the shared
   * last-user rule, since a dead tile's per-process runspace otherwise outlives it on the daemon.
   */
  function dismissProcess(desktopId: string, processId: string): boolean {
    if (!canDismissProcess(desktopId, processId)) return false;
    for (const sessionId of interruptions.restartCasualtiesFor(processId)) interruptions.dismissSession(sessionId);
    const proc = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((p) => p.id === processId);
    if (!proc) return true;
    const lastUser = !!proc.sessionManagerId && isLastProcessUsingSm(proc.sessionManagerId, processId);
    if (proc.sessionManagerId && lastUser) send('sm:disconnect', { sessionManagerId: proc.sessionManagerId });
    if (proc.type === 'powershell' && proc.sessionId && lastUser) send('closeSession', { sessionId: proc.sessionId });
    ctx.removeProcess(desktopId, processId);
    return true;
  }

  function renameProcess(desktopId: string, processId: string, name: string) {
    ctx.updateProcess(desktopId, processId, (p) => ({ ...p, name }));
    // Persisted: the rename used to live in this store alone, so the process came back under its
    // old name on every reload.
    sendLayoutCommand('desktop:updateProcess', { processId, name });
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
    ctx.updateProcess(match.desktopId, match.processId, (p) => ({ ...p, name }));
    sendLayoutCommand('desktop:updateProcess', { processId: match.processId, name });
    send('session:rename', { sessionId, name });
  }

  function backgroundPtySession(sessionId: string): void {
    const match = findPtyProcessBySessionId(sessionId);
    if (!match) return;
    // backgroundProcess tells the backend; sending it here as well announced it twice.
    backgroundProcess(match.desktopId, match.processId);
  }

  function foregroundPtySession(sessionId: string): void {
    send('pty:foreground', { sessionId });
  }

  // --- Convenience methods for foreground process ---

  function foregroundNextProcess() {
    const desktop = ctx.getActiveDesktop();
    if (!desktop || desktop.processes.length <= 1) return;
    const bgProcesses = desktop.processes.filter(
      (p) => p.state === 'backgrounded' || (p.state === 'running' && p.id !== desktop.foregroundProcessId)
    );
    if (bgProcesses.length === 0) return;
    foregroundProcess(desktop.id, bgProcesses[0].id);
  }

  function backgroundForegroundProcess() {
    const desktop = ctx.getActiveDesktop();
    if (!desktop?.foregroundProcessId) return;
    backgroundProcess(desktop.id, desktop.foregroundProcessId);
  }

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
    bindAgentChat,
    createPowerShellProcess,
    createAndConnectProcess,
    createPtyProcess,
    backgroundProcess,
    foregroundProcess,
    killProcess,
    canDismissProcess,
    dismissProcess,
    renameProcess,
    closePtySession,
    detachPtySession,
    reattachPtySession,
    renamePtySession,
    backgroundPtySession,
    foregroundPtySession,
    foregroundNextProcess,
    backgroundForegroundProcess,
    killForegroundProcess,
    killAllProcesses
  };
}

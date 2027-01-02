/**
 * Brings back a terminal that is a process of its desktop (a PTY tile): verified against the daemon that owns it, or
 * started when it never was. Model: tests/Statewalk/models/window/terminal-tile-restore.kdl.
 */
import { connectFailedStatus, setupOf } from '$lib/utils/host-setup';
import { resumeFromRecord, type ResumeTarget } from './resume-records';
import { connectOptions } from './user-open';
import { flushSync } from 'svelte';
import { connectionKindFromString } from '$lib/utils/connection';
import { sessionManagerStore } from '$lib/stores/session-manager.svelte';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { pressRunsAgain } from '$lib/utils/run-again';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { processStore } from '$lib/stores/process.svelte';
import { widgetPanelStore } from '$lib/stores/widget-panels.svelte';
import { taskStore } from '$lib/stores/tasks.svelte';
import { restoreResults } from '$lib/stores/restore-results.svelte';
import { turnIndex, ptyWorkKey } from '$lib/stores/turn-index.svelte';
import type { DesktopProcess } from '$lib/types/desktop';
import type { ConnectionKind } from '$lib/types/session-models';
import { verdictFor, verifyRecords, type RestoreVerdicts } from './restore-verdict';
import { readonlyTerminals } from './readonly-terminals.svelte';
import { READONLY_LOST_DETAIL, readonlyLostText } from '$lib/utils/readonly-terminal';
import {
  mergeRules, parseContinuable, parseResumable, planTileRestart, returnsBy, type RestartChoice,
  type RestartInvocation, type RestartResult
} from '$lib/utils/process-resume';
import { tileArgv } from '$lib/utils/desktop-pty-tile';
import { restartNeedsChoice, startCwdFor, type StartCwd } from './restart-cwd';
import { followBackgroundRefusal } from './inline-pty-restart';
import type { RestoreDeps } from './desktop-restore';
import type { RestoreWork } from './restore-work';
import { drawSafely, type RestoreConnects } from './restore-connects';
import type { AgentRestore } from './restore-agents';
import { whereNow, lostText, type TranscriptRestore } from './restore-transcripts';

/** A tile's recorded argv as one list (command first), for what it names. */
function tileArgvList(p: { command?: string | null; args?: readonly string[] | null }): string[] {
  const t = tileArgv({ command: p.command, args: p.args });
  return [...(t.command ? [t.command] : []), ...t.args];
}

export type TerminalTileRestore = ReturnType<typeof createTerminalTileRestore>;

export function createTerminalTileRestore(deps: RestoreDeps, { work, connects, agents, transcripts }: {
  work: RestoreWork; connects: RestoreConnects; agents: AgentRestore; transcripts: TranscriptRestore;
}) {
  const { ctx, exec } = deps;
  const { lifetime, trackConnect, listRequest } = work;
  const {
    releaseFor, holderOf, presenceOf, connectStarted, connectSettled, closedAsItLanded, settledAsItFailed,
    hasMovedAway, hostAnswered, noteHostAnswered
  } = connects;
  const { queueAgentsForProcess } = agents;
  const { noteRestoredTerminal } = transcripts;

  /** The session a desktop-level PTY tile lives on: its recorded host, else local. */
  function tileConnection(p: DesktopProcess): { kind: ConnectionKind; uri: string | null; key: string } {
    const src = p.source;
    const isRemote = !!(src && src.kind !== 'local' && src.uri);
    return {
      kind: isRemote ? connectionKindFromString(src!.kind) : 'local',
      uri: isRemote ? src!.uri! : null,
      // The key the tile was created under (createPtyProcess keys it on the tile's own id).
      key: p.sessionKey ?? p.id
    };
  }

  /**
   * Brings a restored desktop-level PTY tile back, by what its record can prove:
   *   - a daemon process id      -> verified against that daemon (verifyDesktopPty);
   *   - args but no daemon id    -> created and never spawned: spawned now (spawnUnstartedDesktopPty);
   *   - neither (null args)      -> a legacy pre-linkage row: an inert detached tile, as before.
   * `onEnded` hears that the program had ended and the tile is gone: for a tile the user has just asked for.
   */
  function bringBackDesktopPty(desktopId: string, processId: string, onEnded?: () => void): Promise<unknown> | undefined {
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty') return;
    if (p.daemonProcessId) return verifyDesktopPty(desktopId, processId, undefined, onEnded);
    else if (Array.isArray(p.args)) spawnUnstartedDesktopPty(desktopId, processId);
  }

  /** A tile's terminal block that is (or will be) a live PTY — not a tombstone. */
  function hasTileTerminal(processId: string): boolean {
    return !!ctx.getProcessState(processId)?.executions.some((e) =>
      !e.lostSessionId && e.outputs.some((o) => o.type === 'pty'));
  }

  /**
   * A tile that was created but whose terminal never spawned before the page went away — its
   * desktop was hidden through the cold connect, or the reload came first. Its record has args
   * (every tile this build creates persists them, `[]` included) and no daemon process, so there
   * is nothing to verify and nothing was lost: it is given what creation would have given it, a
   * spawn block on its own session. Treating it as a legacy row left a permanently inert tab.
   *
   * Idempotent: a tile that already holds its spawn block (a reconnect before the spawn landed)
   * is left alone, and the spawn's `process:spawned` records the daemon linkage as usual.
   */
  function spawnUnstartedDesktopPty(desktopId: string, processId: string, byUser?: boolean) {
    // A retry names the desktop the tile was on when it failed; it may have been moved since.
    desktopId = holderOf(processId, desktopId);
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty' || p.daemonProcessId || !Array.isArray(p.args)) return;
    if (hasTileTerminal(processId)) return;
    const conn = tileConnection(p);

    const connecting = connectStarted(processId);
    const born = lifetime();
    let connected = false;
    void trackConnect(sessionManagerStore.createSessionManager(conn.kind, conn.uri, undefined, conn.key, ...connectOptions(p.connectionProfileId, byUser)).then((result) => {
      if (born !== lifetime()) return;
      const sessionManagerId = result.sessionManagerId;
      connected = true;
      if (closedAsItLanded(connectSettled(processId, true), sessionManagerId, desktopId, connecting.closed)) return;
      desktopId = holderOf(processId, desktopId);
      const current = ctx.getDesktops().find((d) => d.id === desktopId)
        ?.processes.find((x) => x.id === processId);
      if (!current) {
        // Closed (or its tab detached) while the connect was out. Nothing was spawned yet, so
        // nothing runs in this session; a reattach spawns the tile again (rebindWarm). Moved to a desktop that is no
        // tab here: the window that shows it uses the same session.
        if (!hasMovedAway(processId)) releaseFor(sessionManagerId, desktopId, p);
        return;
      }
      if (current.daemonProcessId || hasTileTerminal(processId)) return;
      ctx.updateProcess(desktopId, processId, (pr) => ({
        ...pr, sessionManagerId, state: 'running', connectionStatus: undefined,
        // Known now, so the spawn's linkage can be recorded (bindDesktopPtyDaemon needs it).
        sessionKey: pr.sessionKey ?? conn.key
      }));
      connecting.bound = true;
      exec.createDesktopPtyTerminal(processId, { command: current.command, args: current.args }, { sessionManagerId, cwd: current.startCwd });
      drawSafely(() => widgetPanelStore.bindSession(desktopId, processId, sessionManagerId));
      drawSafely(() => taskStore.bindOwner(desktopId, processId, sessionManagerId));
      queueAgentsForProcess(desktopId, processId, sessionManagerId);
      flushSync();
    }).catch((err: Error) => {
      if (born !== lifetime()) return;
      if (!connected && settledAsItFailed(connectSettled(processId, false), connecting.closed, err)) return;
      desktopId = holderOf(processId, desktopId);
      if (presenceOf(desktopId, processId) === 'killed') return;
      // Could not reach the session. Not a verdict: the tile stays, with a retry.
      ctx.updateProcess(desktopId, processId, (pr) => ({
        ...pr,
        connectionStatus: connectFailedStatus(err)
      }));
      restoreStatus.reportConnectFailure({
        processId,
        desktopId,
        message: err.message,
        setup: setupOf(err),
        retry: (pressedAgain) => spawnUnstartedDesktopPty(desktopId, processId, pressedAgain)
      });
      flushSync();
    }));
  }

  /**
   * Verifies a desktop-level PTY tile against the daemon that owns it, and brings it back.
   *
   * The same verdict `reattachPtySessions` (restore-transcripts.ts) gives an inline PTY, over the same answer
   * (`sm:list-processes` + the daemon instance id), for a PTY that is a desktop PROCESS rather
   * than a block inside one:
   *   - alive                      -> adopted and reattached as a live terminal in its own tile
   *                                   (InlinePtyTerminal sends `process:attach` on mount);
   *   - missing, same daemon       -> it exited while the GUI was away: the row is forgotten
   *     (or unknown on either side)    (`desktop:removeProcess`) and its session released;
   *   - missing, different daemon  -> a restart casualty: KEPT, a tombstone is drawn in the tile
   *                                   and the loss is reported with a restart offer.
   * A failed connect or list is "could not verify": nothing is removed, and a retry is offered.
   *
   * The session is reconnected under the key the PTY was spawned under (`sessionKey`, else the
   * tile's own id, which is what createPtyProcess keys it on), because `process.*` ids are per
   * session manager — asking any other session would report the PTY missing.
   *
   * Resolves once the tile's session is connected (or failed); its verify answers on its own.
   */
  function verifyDesktopPty(desktopId: string, processId: string, byUser?: boolean, onEnded?: () => void): Promise<unknown> | undefined {
    desktopId = holderOf(processId, desktopId); // as above: a retry after a move
    const p = ctx.getDesktops().find((d) => d.id === desktopId)?.processes.find((x) => x.id === processId);
    if (!p || p.type !== 'pty' || !p.daemonProcessId) return;
    const daemonProcessId = p.daemonProcessId;
    const command = p.command || '';
    // What the tile runs. Reattach and restart both hand it to the same renderer creation uses
    // (exec.createDesktopPtyTerminal), so the three cannot disagree about the argv.
    const tileCommand = { command: p.command, args: p.args };

    const conn = tileConnection(p);

    const connecting = connectStarted(processId);
    const born = lifetime();
    let connected = false;
    return trackConnect(sessionManagerStore.createSessionManager(conn.kind, conn.uri, undefined, conn.key, ...connectOptions(p.connectionProfileId, byUser)).then((result) => {
      if (born !== lifetime()) return;
      const sessionManagerId = result.sessionManagerId;
      connected = true;
      if (closedAsItLanded(connectSettled(processId, true), sessionManagerId, desktopId, connecting.closed)) return;
      desktopId = holderOf(processId, desktopId);
      // The tile may have gone while the connect was out — the same check every other connect
      // path makes. Killed: the session connected for it belongs to nothing, so it is released.
      // Detached: not a verdict (detaching keeps the tile and its PTY); the reattach verifies it
      // again (rebindWarm), so nothing is decided or ended here.
      const presence = presenceOf(desktopId, processId);
      if (presence !== 'present') {
        if (presence === 'killed') releaseFor(sessionManagerId, desktopId, p);
        return;
      }
      ctx.updateProcess(desktopId, processId, (pr) => ({ ...pr, sessionManagerId, connectionStatus: undefined }));
      connecting.bound = true;
      drawSafely(() => flushSync());
      // Widget panels and tasks owned by this tile were restored frozen (no session yet): re-point
      // and thaw them, as a PowerShell tab's reconnect and a warm rebind do. Without it a panel
      // opened beside a tile (`bctl http`) came back frozen and empty after every reload.
      drawSafely(() => widgetPanelStore.bindSession(desktopId, processId, sessionManagerId));
      drawSafely(() => taskStore.bindOwner(desktopId, processId, sessionManagerId));
      drawSafely(() => flushSync());
      // A chat recorded against this tile is verified on this tile's host before the tile's own
      // liveness is known, so a tile that turns out dead on the same daemon cannot strand it.
      queueAgentsForProcess(desktopId, processId, sessionManagerId);

      listRequest<{
        processes: Array<{ id: string; state: string }> | null;
        verdicts?: RestoreVerdicts;
        /** OSC 7577: the tile's resume command, when its program left one on the host (`resumeFor`). */
        resumable?: unknown;
        /** What a stop or replace cut off and the daemon decided comes back by itself (its shutdown ledger). */
        continuable?: unknown;
      }>('sm:list-processes', 'sm:processes', ['sm:error'],
        { sessionManagerId, verify: verifyRecords([{ id: daemonProcessId, daemonInstanceId: p.daemonInstanceId }]) },
        sessionManagerId,
      (outcome) => {
        // The tile may have been closed, or rebound to a restarted PTY, while the list was out. A
        // tile the user killed meanwhile leaves the session this verify connected to nobody.
        desktopId = holderOf(processId, desktopId);
        const current = ctx.getDesktops().find((d) => d.id === desktopId)
          ?.processes.find((x) => x.id === processId);
        if (outcome.ok) restoreStatus.clearVerifyFailures(sessionManagerId);
        if (!current) {
          if (presenceOf(desktopId, processId) === 'killed') {
            // The tile was bound to this session by then, so closing it already ended the terminal and said if it could not.
            releaseFor(sessionManagerId, desktopId, p);
          }
          return;
        }
        if (current.daemonProcessId !== daemonProcessId) return;
        if (!outcome.ok) {
          if (hostAnswered(processId)) return;
          restoreResults.settle(processId, { kind: 'unresolved', reason: 'unverified' });
          // Could not VERIFY is not dead: the tile stays, and the failure is offered a retry.
          restoreStatus.reportVerifyFailure({
            desktopId,
            processId,
            sessionManagerId,
            what: 'terminal',
            message: outcome.message,
            retry: () => verifyDesktopPty(desktopId, processId, undefined, onEnded)
          });
          flushSync();
          return;
        }
        noteHostAnswered(processId);
        // An overlapping check can have failed through another session of the same host.
        restoreStatus.clearVerifyFailureOf(processId);

        const alive = (outcome.value.processes ?? []).some((x) =>
          x.id === daemonProcessId && x.state !== 'exited' && x.state !== 'stopped');

        if (alive) {
          // Proven alive: an earlier "could not verify" for it is over (quiet recovery's evidence).
          interruptions.clearSession(daemonProcessId);
          // Adopt before rendering, as for an inline PTY: this page never spawned the process,
          // so without an entry its input/resize/kill route to the default session manager.
          processStore.adoptProcess(daemonProcessId, sessionManagerId, command);
          // A read-only tile is marked before its first activity arrives (readonly-terminals.svelte.ts).
          if (p.readonly) readonlyTerminals.note(daemonProcessId);
          ctx.updateProcess(desktopId, processId, (pr) => ({ ...pr, state: 'running' }));
          // Idempotent on attachSessionId, so a re-verify after a reconnect rebinds, never doubles.
          const executionId = exec.createDesktopPtyTerminal(processId, tileCommand, {
            attachSessionId: daemonProcessId,
            sessionManagerId,
            ...(current.startCwd ? { cwd: current.startCwd } : {})
          });
          if (executionId) noteRestoredTerminal(executionId);
          // The tile's turn, live again under the key that survived the reload; the tile is its
          // process and no inline block points at it.
          turnIndex.hydrate([{
            workKey: ptyWorkKey(daemonProcessId), processId, desktopId, command,
            startedAt: Date.now(), pty: true
          }]);
          restoreResults.settle(processId, { kind: 'live-verified', alive: [ptyWorkKey(daemonProcessId)], exited: [] });
          flushSync();
          return;
        }

        // The backend's verdict on the tile's process (restore-verdict.ts). The record verified is
        // the one sent above; a tile rebound meanwhile returned already (daemonProcessId check).
        const verdict = verdictFor(outcome.value.verdicts, daemonProcessId);
        // Proven either way: an unverified report for it is over before the verdict re-marks it.
        if (verdict.verdict === 'exited' || verdict.verdict === 'daemon-restarted') {
          interruptions.clearSession(daemonProcessId);
        }

        if (verdict.verdict === 'exited') {
          restoreResults.settle(processId, { kind: 'live-verified', alive: [], exited: [ptyWorkKey(daemonProcessId)] });
          if (verdict.exitCode) {
            // It failed while nobody was told: the tile says so until it has been seen, as one that fails in front of the
            // user does (ended-leave.ts), and its row then goes with it.
            ctx.updateProcess(desktopId, processId, (pr) => ({ ...pr, state: 'exited', exitCode: verdict.exitCode ?? undefined }));
            flushSync();
            return;
          }
          // Proven exited: forget the row, or a dead tile comes back on every reload. The session this verify just connected
          // holds a runspace for nothing, so it is released with it.
          ctx.removeProcess(desktopId, processId);
          releaseFor(sessionManagerId, desktopId, p);
          onEnded?.();
          flushSync();
          return;
        }

        // Dismissing retires the record — here the desktop process row itself — so the same loss is
        // not reported again on every reload against a daemon id that stays different.
        const retireTile = (sessionId: string) => {
          const now = holderOf(processId, desktopId); // moved since, perhaps
          const still = ctx.getDesktops().find((d) => d.id === now)
            ?.processes.find((x) => x.id === processId);
          if (!still || still.daemonProcessId !== sessionId) return;
          ctx.removeProcess(now, processId);
          releaseFor(sessionManagerId, now, p);
          flushSync();
        };
        restoreResults.settle(processId, { kind: 'unresolved', reason: 'unverified' });
        if (verdict.verdict !== 'daemon-restarted') {
          // Unverified (or a list that disagreed with itself): nothing proves the tile gone, so it
          // stays — never removed on an unproven answer — and the user is told, with a retry and
          // the choice to retire it.
          interruptions.report({
            sessionManagerId,
            sessionIds: [daemonProcessId],
            reason: 'unverified',
            what: 'terminal',
            ownerProcessId: processId,
            detail: verdict.verdict === 'unverified' ? verdict.reason ?? undefined : undefined,
            retry: () => verifyDesktopPty(desktopId, processId, undefined, onEnded),
            // Usually a host still coming up: re-verified quietly first, shown only if it stays so.
            recoverQuietly: true,
            retire: retireTile
          });
          flushSync();
          return;
        }

        if (p.readonly) {
          // A read-only terminal lost to the restart: its feed ended with the daemon. There is no
          // command to re-run and its feeder owns it, so the reporter offers no Restart or Resume —
          // only Dismiss, which retires the tile. Running the recorded command (the title it was
          // given) is exactly what must never happen.
          exec.createLostSessionExecution(processId, command || '(read-only)', readonlyLostText(p.name || command), daemonProcessId);
          interruptions.report({
            sessionManagerId,
            sessionIds: [daemonProcessId],
            reason: 'daemon-restarted',
            what: 'read-only terminal',
            ownerProcessId: processId,
            detail: READONLY_LOST_DETAIL,
            retire: retireTile
          });
          flushSync();
          return;
        }

        const tileContinuable = parseContinuable(outcome.value.continuable)[daemonProcessId];
        const tileRunsAgain = pressRunsAgain(tileContinuable, { command, argv: tileArgvList(p) });
        // A restart casualty. Kept, and the loss is drawn where the terminal was.
        exec.createLostSessionExecution(
          processId,
          command || '(session)',
          lostText(tileContinuable, sessionManagerId, command || tileArgvList(p).join(' '), tileRunsAgain),
          daemonProcessId,
          // The directory the tile was started in, as its row records it (`startCwd`).
          { cwd: p.startCwd, sessionManagerId }
        );
        // A restart spawns a new PTY into this tile and rebinds the record to it; the marker's
        // dismiss that follows a restart must not then retire the tile that now holds it.
        let restarted = false;
        // It can be moved to another desktop before the user presses one of these.
        const holder = () => holderOf(processId, desktopId);
        // OSC 7577: the command the tile's own program said it resumes with, as the daemon kept it.
        const tileResume = parseResumable(outcome.value.resumable)[daemonProcessId];
        // Where a restart runs: the tile's recorded start, else where the daemon recorded its work at the cut. The
        // daemon starts a restart naming `continueOf` in its record's directory regardless (WorkCwd.ForSpawn); this
        // only spares the user a "Restart in…" question the daemon can already answer.
        const restartCwd = whereNow(tileContinuable, p.startCwd);
        interruptions.report({
          sessionManagerId,
          sessionIds: [daemonProcessId],
          reason: 'daemon-restarted',
          what: 'terminal',
          ownerProcessId: processId,
          // Not after a restart: the tile now holds the new process.
          retire: (sessionId) => {
            if (restarted) return;
            retireTile(sessionId);
          },
          // A fresh PTY in the same tile, same session, from the recorded command and args —
          // never a whitespace split of a joined line, which loses a quoted argument. Its spawn
          // rebinds the tile's daemon linkage (recordInlinePtySession → the desktop process
          // record), so the next reload verifies the new process, not the lost one.
          // Once only: a second invocation (a double click, the marker and the dock card both
          // offering it) would append a second spawn block, and two processes would run in the
          // tile with only one of them ever recorded.
          // The tile's own argv, for what it names (a claude conversation the host can place).
          restartNeedsCwd: () => restartNeedsChoice(restartCwd, tileArgvList(p)),
          runsAgain: () => tileRunsAgain,
          restart: (_sessionId: string, choice?: RestartChoice, byItself?: boolean): RestartResult | Promise<RestartResult> => {
            if (restarted) return { ok: true };
            // On the tile's CURRENT session manager: by the time Restart is clicked the tab has
            // usually reconnected under a new one and the backend has retired the one this loss
            // was verified against.
            const currentManager = () => ctx.ownerOf(processId)?.process.sessionManagerId ?? sessionManagerId;
            const startIn = (where: StartCwd): RestartResult => {
              if (restarted) return { ok: true };
              desktopId = holderOf(processId, desktopId);
              // No directory recorded, none provable from its claude conversation, none chosen:
              // refused, and the marker asks ("Restart in…"). Run in the fresh session's home it
              // would be a different project, and a claude tile would silently start an empty
              // conversation — so nothing places it but the record, the host's proof, or the user.
              if (!where.ok) return where.refusal;
              // In that directory, resumed the way its program resumes. One nobody asked for runs as recorded.
              const plan = planTileRestart(p.command, p.args, where.cwd, byItself ? [] : deps.resumeRules?.() ?? mergeRules(undefined));
              // Refused: said on the marker, which stays (a toast-less error on whichever tab is in
              // front was the whole report, and the tombstone was dismissed regardless).
              if (!plan.ok) return { ok: false, message: plan.message };
              restarted = true;
              ctx.updateProcess(holder(), processId, (pr) => ({ ...pr, state: 'running' }));
              const current = currentManager();
              const spawnInTile = (run: RestartInvocation, continueOf?: string) => exec.createDesktopPtyTerminal(
                processId,
                { command: run.command, args: run.args },
                { sessionManagerId: current, ...(run.cwd ? { cwd: run.cwd } : {}), ...(continueOf ? { continueOf } : {}) });
              const executionId = spawnInTile(plan.run, daemonProcessId);
              // A `claude --continue` refused because its conversation runs in the background is
              // followed by `claude attach <id>`, as on an inline restart (inline-pty-restart.ts).
              if (executionId) followBackgroundRefusal(executionId, plan.run, spawnInTile);
              flushSync();
              // Named only for the note a reopened shell carries (noteReopened).
              return { ok: true, ...(executionId && tileContinuable?.gone ? { executionId } : {}) };
            };
            const where = startCwdFor(restartCwd, tileArgvList(p), currentManager(), choice, deps.restartCwd);
            return where instanceof Promise ? where.then(startIn) : startIn(where);
          },
          // Resume: the program's own command, run as given in this tile — no resume rule, no
          // directory question (the daemon judged the report). Once only, like Restart.
          resumeCommand: () => tileResume,
          resume: tileResume
            ? (): RestartResult => {
              if (restarted) return { ok: true };
              restarted = true;
              ctx.updateProcess(holder(), processId, (pr) => ({ ...pr, state: 'running' }));
              const current = ctx.ownerOf(processId)?.process.sessionManagerId ?? sessionManagerId;
              // The one resume path (resume-records.ts), into this tile.
              const outcome = resumeFromRecord({ kind: 'argv', ...tileResume }, {
                surface: 'terminal',
                spawn: (_label, info) => {
                  exec.createDesktopPtyTerminal(
                    processId,
                    { command: info.command, args: info.args },
                    { sessionManagerId: current, ...(info.cwd ? { cwd: info.cwd } : {}), continueOf: daemonProcessId });
                  return processId;
                }
              });
              flushSync();
              return outcome;
            }
            : undefined,
          // Continue's target: this tile, once (as for its own Resume).
          resumeTarget: tileResume
            ? (): ResumeTarget | undefined => {
              if (restarted) return undefined;
              return {
                surface: 'terminal',
                spawn: (_label, info) => {
                  if (restarted) return null;
                  restarted = true;
                  ctx.updateProcess(holder(), processId, (pr) => ({ ...pr, state: 'running' }));
                  const current = ctx.ownerOf(processId)?.process.sessionManagerId ?? sessionManagerId;
                  exec.createDesktopPtyTerminal(
                    processId,
                    { command: info.command, args: info.args },
                    { sessionManagerId: current, ...(info.cwd ? { cwd: info.cwd } : {}), continueOf: daemonProcessId });
                  flushSync();
                  return processId;
                }
              };
            }
            : undefined,
          // Whether it comes back by itself, and how, is the daemon's decision.
          autoRestart: () => returnsBy(tileContinuable),
          gone: () => tileContinuable?.gone
        });
        flushSync();
      });
    }).catch((err: Error) => {
      if (born !== lifetime()) return;
      if (!connected && settledAsItFailed(connectSettled(processId, false), connecting.closed, err)) return;
      desktopId = holderOf(processId, desktopId);
      if (presenceOf(desktopId, processId) === 'killed') return;
      // Could not reach the session at all. Not a verdict: the tile stays, with a retry.
      ctx.updateProcess(desktopId, processId, (pr) => ({
        ...pr,
        connectionStatus: connectFailedStatus(err)
      }));
      restoreStatus.reportConnectFailure({
        processId,
        desktopId,
        message: err.message,
        setup: setupOf(err),
        retry: (pressedAgain) => void verifyDesktopPty(desktopId, processId, pressedAgain, onEnded)
      });
      flushSync();
    }));
  }

  return { bringBackDesktopPty, hasTileTerminal, verifyDesktopPty };
}

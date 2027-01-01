/**
 * Brings back the agent chats recorded against a desktop: which process answers for each, whether it still runs, and
 * what its overlay is given to reopen.
 */
import { flushSync } from 'svelte';
import { processConnectionKey } from '$lib/stores/connection.svelte';
import { isSameMachine } from '$lib/utils/connection';
import { interruptions } from '$lib/stores/interruptions.svelte';
import { restoreStatus } from '$lib/stores/restore-status.svelte';
import { type Desktop, type DesktopProcess, isViewProcess } from '$lib/types/desktop';
import type { DesktopAttachmentWire, PendingAgentRestore, RecordedAgentSession } from './desktop-shared';
import { rememberAgentLaunch } from './agent-attachment';
import { requestCopilotTranscript } from './legacy-copilot';
import { verdictFor, verifyRecords, type RestoreVerdicts } from './restore-verdict';
import { consoleStore } from './console.svelte';
import type { RestoreDeps, RecordedByDesktop } from './desktop-restore';
import { type RestoreWork, VERIFY_TIMEOUT_MS } from './restore-work';
import type { DetachedProcessBinding } from './restore-detached-desktops';

/**
 * Whether a process will itself bring its recorded agents back. Every non-PTY process connects
 * through `connectProcess`; a PTY tile only when its record carries a daemon process to
 * verify or args to spawn — a legacy pre-linkage tile has no session to ask.
 */
export function processRestoresAgents(p: DesktopProcess): boolean {
  if (isViewProcess(p)) return false;
  return p.type !== 'pty' || !!p.daemonProcessId || Array.isArray(p.args);
}

export type AgentRestore = ReturnType<typeof createAgentRestore>;

export function createAgentRestore(deps: RestoreDeps, { work, recordedByDesktop }: { work: RestoreWork; recordedByDesktop: RecordedByDesktop }) {
  const { ctx } = deps;
  const { lifetime, beginWork, listRequest } = work;

  /**
   * An agent chat's record was forgotten (it exited, was closed, failed to reattach): a reconnect
   * must not re-verify it. Before this a chat closed in the page stayed in the set a reconnect
   * re-verifies, and could be queued for restore again.
   */
  function dropAgent(sessionId: string) {
    for (const [desktopId, entry] of recordedByDesktop) {
      if (!entry.agents.some((a) => a.sessionId === sessionId)) continue;
      recordedByDesktop.set(desktopId, { ...entry, agents: entry.agents.filter((a) => a.sessionId !== sessionId) });
    }
  }

  /** The agent-chat records (acp / copilot / claude) among a desktop's wire attachments. */
  function agentRecordsOf(attachments: DesktopAttachmentWire[]): RecordedAgentSession[] {
    return attachments
      .filter((a) => a.kind === 'acp' || a.kind === 'copilot' || a.kind === 'claude')
      .map((a) => {
        // Where the chat was launched (B2). Kept for the chat's re-record too, so a reattach
        // does not replace the launch directory with wherever the session has moved since.
        const payload = a.payload ?? {};
        const launchCwd = typeof payload.launchCwd === 'string' && payload.launchCwd ? payload.launchCwd : undefined;
        const launchHostKey = typeof payload.hostKey === 'string' && payload.hostKey ? payload.hostKey : undefined;
        rememberAgentLaunch(a.id, { launchCwd, hostKey: launchHostKey });
        return {
          sessionId: a.id,
          kind: a.kind,
          command: a.command ?? '',
          ownerProcessId: a.ownerProcessId,
          daemonInstanceId: a.daemonInstanceId,
          ...(launchCwd ? { launchCwd } : {}),
          ...(launchHostKey ? { launchHostKey } : {})
        };
      }) as RecordedAgentSession[];
  }

  /**
   * A warm reattach rebinds sessions, but NOT agent chats: their components unmounted with the
   * tab, so output, completion and permission prompts that arrived while detached went to
   * nobody. The overlay releases a detached desktop's chat slots (see `overlaysToRelease`), and
   * this reopens them the way a cold restore does — verified against the daemon's journal /
   * process list and re-attached with the transcript replayed — so the chat catches up instead
   * of showing a stale conversation. A record verification cannot confirm is reported or kept,
   * never dropped (the same contract as cold restore).
   */
  function reattachAgentsWarm(
    desktopId: string, wireDesktop: any, bindings: Map<string, DetachedProcessBinding>
  ) {
    const attachments: DesktopAttachmentWire[] = Array.isArray(wireDesktop?.attachments)
      ? wireDesktop.attachments : [];
    const agents = agentRecordsOf(attachments);
    const prior = recordedByDesktop.get(desktopId);
    recordedByDesktop.set(desktopId, { ptys: prior?.ptys ?? [], agents });
    if (agents.length === 0) return;

    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    for (const p of desktop.processes) {
      const smId = bindings.get(p.id)?.sessionManagerId;
      if (smId) queueAgentsForProcess(desktopId, p.id, smId);
    }
    reportUnrestorableAgents(desktop, agents);
  }

  /**
   * The console's machine shell a record belongs to: the one it names, or, for a chat the CLI asked for, the one on the
   * machine it was launched on. It is verified in that shell's session (onShellSettled), never in the CLI's own, which
   * would call it gone.
   */
  function shellOfRecord(r: { ownerProcessId?: string | null; launchHostKey?: string }): string | undefined {
    if (!r.ownerProcessId) return undefined;
    if (consoleStore.shellInfo(r.ownerProcessId)) return r.ownerProcessId;
    const owner = r.launchHostKey ? ctx.ownerOf(r.ownerProcessId)?.process : undefined;
    if (!owner || isSameMachine(processConnectionKey(owner), r.launchHostKey!)) return undefined;
    return consoleStore.shellOnMachine(owner.id, r.launchHostKey!);
  }

  /**
   * The recorded agents one process is responsible for: the ones it owns, plus — for the desktop's
   * anchor (its foreground process) — every record whose owner cannot restore itself.
   *
   * `LayoutService.RemoveProcess` keeps the desktop's attachment rows, so closing the tab a chat
   * came from strands a running agent whose `ownerProcessId` no longer names any process. The
   * record used to match nothing and be dropped on the floor: unreachable on every reload, never
   * reported. It is adopted by the anchor instead, and its owner rewritten so the reopened chat
   * binds to a process that actually exists. An owner that is present but inert (a legacy PTY
   * tile) is handled the same way. Exactly one process claims any record — only the anchor takes
   * unowned ones — so two processes cannot resurrect the same chat.
   */
  function agentsForProcess(
    desktopId: string, processId: string, anchor: boolean,
    recorded: RecordedAgentSession[] | undefined
  ): RecordedAgentSession[] {
    if (!recorded || recorded.length === 0) return [];
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    let claimed = (r: RecordedAgentSession): boolean => {
      if (shellOfRecord(r)) return false;
      if (r.ownerProcessId === processId) return true;
      if (!anchor) return false;
      const owner = r.ownerProcessId
        ? desktop?.processes.find((p) => p.id === r.ownerProcessId)
        : undefined;
      return !owner || !processRestoresAgents(owner);
    };
    return recorded.filter(claimed).map((r) =>
      r.ownerProcessId === processId ? r : { ...r, ownerProcessId: processId });
  }

  /**
   * The recorded agents no process on this desktop will bring back.
   *
   * A process restores agents only if it will itself connect ({@link processRestoresAgents}): a
   * legacy PTY tile is an inert row with no daemon to verify and no args to spawn, and a desktop
   * with no processes has nothing at all. Every other record is claimed by {@link agentsForProcess}
   * — its owner, or the anchor adopting an absent/inert owner's record — so what remains here is
   * exactly the set that would otherwise be dropped on the floor.
   */
  function agentsNoProcessRestores(
    desktop: Desktop, recorded: RecordedAgentSession[] | undefined
  ): RecordedAgentSession[] {
    if (!recorded || recorded.length === 0) return [];
    const anchor = desktop.processes.find((p) => p.id === desktop.foregroundProcessId);
    const anchorRestores = !!anchor && processRestoresAgents(anchor);
    return recorded.filter((r) => {
      const owner = r.ownerProcessId
        ? desktop.processes.find((p) => p.id === r.ownerProcessId)
        : undefined;
      if (shellOfRecord(r)) return false;
      // Its own owner will claim it; otherwise only the anchor could, and it cannot.
      if (owner && processRestoresAgents(owner)) return false;
      return !anchorRestores;
    });
  }

  /**
   * Reports every recorded agent an unrestorable desktop would otherwise drop on the floor.
   *
   * The desktop cannot verify or reattach its chats — but the daemon that owns them may still be
   * running them, so this is "could not verify", not "gone". The records are kept; only the
   * user's dismiss retires them, so a reload does not report the same loss forever.
   */
  function reportUnrestorableAgents(desktop: Desktop, recorded: RecordedAgentSession[] | undefined) {
    const stranded = agentsNoProcessRestores(desktop, recorded);
    if (stranded.length === 0) return;
    interruptions.report({
      sessionManagerId: desktop.id,
      sessionIds: stranded.map((r) => r.sessionId),
      reason: 'unverified',
      what: 'agent chat',
      detail: 'no process on this desktop can reattach it',
      retire: (sessionId) => deps.forgetAgentSession(sessionId)
    });
    // A WS reply callback: the banner paints now (flush-sync rule).
    flushSync();
  }

  /**
   * Queues a PTY tile's own recorded agents once its session is up — the same job
   * `connectProcess` does for a PowerShell tab. Without this a chat owned by a terminal
   * tile was never verified at all: the tile branch calls `bringBackDesktopPty` and moves
   * on, so the record sat in the layout, reachable by nothing.
   */
  function queueAgentsForProcess(desktopId: string, processId: string, sessionManagerId: string) {
    const desktop = ctx.getDesktops().find((d) => d.id === desktopId);
    if (!desktop) return;
    ctx.noteOwnerBack(processId, sessionManagerId);
    queueAgentRestores(desktopId, processId,
      agentsForProcess(desktopId, processId, desktop.foregroundProcessId === processId,
        recordedByDesktop.get(desktopId)?.agents),
      sessionManagerId);
  }

  /**
   * A surviving agent chat the backend recorded against a desktop, waiting for its overlay.
   *
   * The store cannot open an overlay itself — overlay state lives in the OverlayManager, which is
   * Svelte context — so restore publishes the intent here and the manager consumes it. That keeps
   * the store free of component concerns and means an overlay created later (a desktop rendered
   * after restore ran) still picks its chats up.
   */
  function queueAgentRestores(
    desktopId: string,
    ownerProcessId: string,
    recorded: RecordedAgentSession[] | undefined,
    sessionManagerId: string
  ) {
    if (!recorded || recorded.length === 0) return;

    // One verification per surface. ACP chats are verified against the host's ACP journal
    // (acp:list / acp:attach). A Claude chat has no journal at all — it rides a pipes process in
    // the process:* id-space — so it is verified against the session manager's process list. A
    // `copilot` record is a LEGACY Copilot SDK chat: nothing runs behind it any more, so it is
    // reopened read-only over the transcript its host kept, or reported as lost.
    queueKindRestores(desktopId, ownerProcessId, recorded.filter((r) => (r.kind ?? 'acp') === 'acp'),
      sessionManagerId);
    queueLegacyCopilotRestores(desktopId, ownerProcessId, recorded.filter((r) => r.kind === 'copilot'),
      sessionManagerId);
    queueClaudeRestores(desktopId, ownerProcessId, recorded.filter((r) => r.kind === 'claude'),
      sessionManagerId);
  }

  /**
   * Sorts recorded agent chats that are NOT in the live list by the backend's verdict for each
   * (`restore-verdict.ts`): exited, lost to a daemon restart, or unverified.
   *
   * Same split as the inline-PTY path (see reattachPtySessions): an exit's record is forgotten; a
   * restart casualty's is KEPT and the loss is reported — through the interruptions store only. An
   * agent chat is a per-DESKTOP overlay with no owning process, so there is no pane it belongs
   * in: the tombstone this used to append to the foreground process's transcript sat in a tab
   * the record never named, with prose explaining as much. The banner names the loss instead.
   * An unverified one is kept too, and reported as such: nothing proved it gone.
   */
  function reportDeadAgentRecords(
    sessionManagerId: string,
    kind: string,
    dead: RecordedAgentSession[],
    verdicts: RestoreVerdicts,
    /**
     * Claims recovery before the verdict is acted on. The caller must verify a transcript or
     * require a proven restart for the Claude transcript lookup. A recovered chat can be recorded
     * against the current daemon on a previous reload.
     */
    recover?: (record: RecordedAgentSession) => boolean,
    /** Verifies the unverified records again — only those. */
    retry?: (records: RecordedAgentSession[]) => void
  ) {
    if (dead.length === 0) return;
    const lost: string[] = [];
    const unverifiedRecords: RecordedAgentSession[] = [];

    for (const r of dead) {
      if (recover?.(r)) continue;
      const v = verdictFor(verdicts, r.sessionId);
      if (v.verdict === 'exited') {
        deps.forgetAgentSession(r.sessionId);
      } else if (v.verdict === 'daemon-restarted') {
        lost.push(r.sessionId);
      } else {
        // Unverified — or 'alive' for a record the list did not show running, a reply that
        // contradicts itself and so proves nothing either. Same answer as the PTY paths.
        unverifiedRecords.push(r);
      }
    }
    const unverified = unverifiedRecords.map((r) => r.sessionId);

    if (lost.length > 0) {
      interruptions.report({
        sessionManagerId,
        sessionIds: lost,
        reason: 'daemon-restarted',
        what: `/${kind} agent chat`,
        // Dismissing retires the layout record. Without this the record is still not alive on the
        // next reload, against a daemon id that is still different, so the same loss is reported
        // again — forever, once per reload, with no UI that could ever stop it.
        retire: (sessionId) => deps.forgetAgentSession(sessionId)
      });
    }
    if (unverified.length > 0) {
      // Could not VERIFY is not dead: kept, and said so. The user may retry or retire it.
      interruptions.report({
        sessionManagerId,
        sessionIds: unverified,
        reason: 'unverified',
        what: `/${kind} agent chat`,
        retry: retry ? () => retry(unverifiedRecords) : undefined,
        retire: (sessionId) => deps.forgetAgentSession(sessionId)
      });
    }
    // Called from a list reply's callback: flush after the write (flush-sync rule).
    if (lost.length > 0 || unverified.length > 0) flushSync();
  }

  /**
   * Publishes EVERY verified agent chat of one kind for its desktop's overlay — live ones first,
   * then the ones only a transcript survived of, each newest-first (the backend lists records by
   * created_at) — and each naming the process that owns it.
   *
   * This used to publish only the newest, on the grounds that the overlay holds one chat per
   * kind; every other survivor stayed recorded and running but unreachable. Restore's job is to
   * say what came back; which of them a consumer can show at once is the consumer's decision.
   * Ordering keeps today's single-slot overlay on the same choice it made before: the newest
   * live chat opens, and it outranks a recovered one.
   */
  function publishAgentRestores(
    desktopId: string,
    ownerProcessId: string,
    kind: string,
    sessionManagerId: string,
    live: RecordedAgentSession[],
    recovered: RecordedAgentSession[]
  ) {
    const ordered = [
      ...[...live].reverse().map((r) => ({ r, recovered: false })),
      ...[...recovered].reverse().map((r) => ({ r, recovered: true }))
    ];
    if (ordered.length === 0) return;
    for (const { r, recovered: isRecovered } of ordered) {
      const restore: PendingAgentRestore = {
        sessionId: r.sessionId,
        kind,
        command: r.command || undefined,
        sessionManagerId,
        ownerProcessId: r.ownerProcessId ?? ownerProcessId,
        ...(isRecovered ? { recovered: true } : {}),
        ...(r.launchCwd ? { launchCwd: r.launchCwd } : {}),
        ...(r.launchHostKey ? { launchHostKey: r.launchHostKey } : {})
      };
      ctx.setPendingAgentRestore(desktopId, restore);
    }
    // Written from a list reply's callback: flush so the overlay picks them up now.
    flushSync();
  }

  /**
   * Verifies recorded Claude chats against the session manager's live process list and publishes
   * every survivor. Same contract as queueKindRestores — dead records are forgotten, a timeout
   * keeps them (could not VERIFY is not the same as dead) — but the liveness question goes to
   * `sm:list-processes`, the same answer inline-PTY reattach uses, because a /claude chat IS a
   * process, not a journaled agent session.
   */
  function queueClaudeRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;

    listRequest<{
      processes: Array<{ id: string; state: string }> | null;
      verdicts?: RestoreVerdicts;
      /** Recorded pipes chats whose transcript the daemon kept past an exit (sm.listProcesses transcriptsFor). */
      keptTranscripts?: string[];
    }>('sm:list-processes', 'sm:processes', ['sm:error'],
      { sessionManagerId, verify: verifyRecords(records.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
      sessionManagerId,
    (outcome) => {
      if (!outcome.ok) {
        // Could not VERIFY, which is not the same as dead. The records are KEPT and the failure
        // is surfaced with a retry rather than swallowed — a silent give-up is indistinguishable
        // from a successful list that said "nothing here".
        restoreStatus.reportVerifyFailure({
          desktopId,
          sessionManagerId,
          what: '/claude chats',
          message: outcome.message,
          retry: () => queueClaudeRestores(desktopId, ownerProcessId, records, sessionManagerId)
        });
        flushSync();
        return;
      }
      restoreStatus.clearVerifyFailures(sessionManagerId);

      const processes = outcome.value.processes ?? [];
      const alive = new Set(
        processes.filter((p) => p.state !== 'exited' && p.state !== 'stopped').map((p) => p.id)
      );

      const live = records.filter((r) => alive.has(r.sessionId));
      // A /claude chat the restart took is reopened over its persisted stream rather than
      // reported as lost: the daemon keeps a pipes process's ring on disk (process:transcript),
      // and the chat reads it back read-only.
      const recovered: RecordedAgentSession[] = [];
      reportDeadAgentRecords(
        sessionManagerId, 'claude', records.filter((r) => !alive.has(r.sessionId)),
        outcome.value.verdicts,
        (r) => {
          // Reopened read-only over the daemon's persisted stream when the restart took it, or when
          // the CLI exited and the daemon says it kept the transcript (an exit keeps it; only Close
          // forgets) — the daemon's verdict, the same one the journals give as `transcriptKept`.
          const verdict = verdictFor(outcome.value.verdicts, r.sessionId).verdict;
          // It may still run (a server that crashed left it, and the new one has not reached it yet): opened read-only it
          // would offer to resume, beside the CLI that writes the conversation. Reported, and verified again.
          if (verdict === 'unverified' || verdict === 'alive') return false;
          const kept = Array.isArray(outcome.value.keptTranscripts) && outcome.value.keptTranscripts.includes(r.sessionId);
          if (!kept && verdict !== 'daemon-restarted') return false;
          recovered.push(r);
          return true;
        },
        (again) => queueClaudeRestores(desktopId, ownerProcessId, again, sessionManagerId));
      // Verified again and running after all: the report goes, its record stays.
      for (const r of live) if (interruptions.reasonFor(r.sessionId) === 'unverified') interruptions.recovered(r.sessionId);
      publishAgentRestores(desktopId, ownerProcessId, 'claude', sessionManagerId, live, recovered);
      flushSync();
    });
  }

  /**
   * Legacy Copilot SDK chats (`kind: 'copilot'` records). BeagleTerm no longer runs the SDK, so
   * there is no journal to list and nothing to attach: each record's transcript is asked for
   * (`copilot:transcript`). Found → a recovered, read-only chat over it. Not found → the loss is
   * reported (never dropped silently), and Dismiss retires the record. A failed read is "could not
   * verify": the records are kept and the failure offered for retry.
   */
  function queueLegacyCopilotRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;
    const endWork = beginWork();
    const born = lifetime();
    void Promise.all(records.map((r) =>
      requestCopilotTranscript(sessionManagerId, r.sessionId, VERIFY_TIMEOUT_MS).then((outcome) => ({ r, outcome }))
    )).then((answers) => {
      if (born !== lifetime()) return; // reset() ended the work
      try {
        const failed = answers.filter((a) => !a.outcome.ok);
        const found = answers.filter((a) => a.outcome.ok && a.outcome.value.found).map((a) => a.r);
        const lost = answers.filter((a) => a.outcome.ok && !a.outcome.value.found).map((a) => a.r.sessionId);
        if (failed.length < answers.length) restoreStatus.clearVerifyFailures(sessionManagerId);
        if (failed.length > 0) {
          // Could not VERIFY is not gone: the records are kept and the failure offered for retry.
          const first = failed[0].outcome;
          restoreStatus.reportVerifyFailure({
            desktopId,
            sessionManagerId,
            what: '/copilot agent chats',
            message: first.ok ? '' : first.error.message,
            retry: () => queueLegacyCopilotRestores(desktopId, ownerProcessId, failed.map((a) => a.r), sessionManagerId)
          });
        }
        if (lost.length > 0) {
          interruptions.report({
            sessionManagerId,
            sessionIds: lost,
            reason: 'daemon-restarted',
            what: '/copilot agent chat',
            // Dismissing retires the layout record, or the same loss is reported every reload.
            retire: (sessionId) => deps.forgetAgentSession(sessionId)
          });
        }
        if (found.length > 0) publishAgentRestores(desktopId, ownerProcessId, 'copilot', sessionManagerId, [], found);
        // Settled from replies: flush after the writes (flush-sync rule).
        flushSync();
      } finally {
        endWork();
      }
    });
  }

  function queueKindRestores(
    desktopId: string,
    ownerProcessId: string,
    records: RecordedAgentSession[],
    sessionManagerId: string
  ) {
    if (records.length === 0) return;
    const kind = 'acp';

    listRequest<{
      sessions: Array<{ sessionId: string; exited?: boolean; recovered?: boolean; transcriptKept?: boolean }> | null;
      verdicts?: RestoreVerdicts;
    }>(`${kind}:list`, `${kind}:sessions`, [`${kind}:error`],
      { sessionManagerId, verify: verifyRecords(records.map((r) => ({ id: r.sessionId, daemonInstanceId: r.daemonInstanceId }))) },
      sessionManagerId,
    (outcome) => {
      if (!outcome.ok) {
        // A failure means we could not VERIFY, not that the agents are dead. KEEP the records —
        // a slow reconnect must not permanently delete a running agent from the layout — and
        // offer the retry, which is what separates this from the silent give-up it replaced.
        restoreStatus.reportVerifyFailure({
          desktopId,
          sessionManagerId,
          what: `/${kind} agent chats`,
          message: outcome.message,
          retry: () => queueKindRestores(desktopId, ownerProcessId, records, sessionManagerId)
        });
        flushSync();
        return;
      }
      restoreStatus.clearVerifyFailures(sessionManagerId);

      const sessions = outcome.value.sessions ?? [];
      const alive = new Set(sessions.filter((x) => !x.exited).map((x) => x.sessionId));
      // Sessions whose agent is gone but whose conversation the journal kept: read back from a
      // previous daemon's transcript store (`recovered`), or exited on this one with the transcript
      // persisted (`transcriptKept`, the journal's verdict). Attachable: the replay hands it back.
      const recoverable = new Set(sessions.filter((x) => x.recovered || x.transcriptKept).map((x) => x.sessionId));

      // Records whose agent is gone are dropped now rather than reopened as a chat that can
      // never connect — otherwise a dead record reattaches, fails, and comes back every reload.
      // Unless the daemon itself is gone, in which case they are casualties, kept and reported
      // — or, when the host still holds their transcript, reopened read-only over it.
      //
      // EVERY survivor is published, not just the newest: the others used to stay recorded and
      // running with no way back to them. Ending an agent is a decision only the user makes, and
      // leaving it unreachable was that decision made for them by omission.
      const live = records.filter((r) => alive.has(r.sessionId));
      const recovered: RecordedAgentSession[] = [];
      reportDeadAgentRecords(
        sessionManagerId, kind, records.filter((r) => !alive.has(r.sessionId)),
        outcome.value.verdicts,
        (r) => {
          if (!recoverable.has(r.sessionId)) return false;
          recovered.push(r);
          return true;
        },
        (again) => queueKindRestores(desktopId, ownerProcessId, again, sessionManagerId));
      // Its record is gone, but a chat of it may be open here (a reconnect): it is told, or it goes on as if its agent ran.
      for (const { sessionId } of records) {
        if (alive.has(sessionId) || recoverable.has(sessionId) || verdictFor(outcome.value.verdicts, sessionId).verdict !== 'exited') continue;
        ctx.noteAgentEnded(sessionId);
      }
      publishAgentRestores(desktopId, ownerProcessId, kind, sessionManagerId, live, recovered);
      flushSync();
    });
  }

  return {
    dropAgent,
    agentRecordsOf,
    reattachAgentsWarm,
    shellOfRecord,
    agentsForProcess,
    reportUnrestorableAgents,
    queueAgentsForProcess,
    queueAgentRestores
  };
}

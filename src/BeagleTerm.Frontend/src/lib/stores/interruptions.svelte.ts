/**
 * Records the moments when live state died underneath the user, so nothing is lost silently.
 *
 * Everything the session daemon owns — PTYs, PowerShell runspaces, agent chats — is in-memory in
 * that process, and a restart takes all of it. What survives is the SQLite record of which
 * desktop held which session. Restore therefore reads records that no longer have anything behind
 * them, and it used to resolve that by DELETING them: the desktop's contents eroded to nothing
 * across restarts, and the user was told nothing at all.
 *
 * The records are kept now, and every casualty lands here. Two surfaces read it: a banner naming
 * how many sessions an interruption took, and an inline marker in each affected pane so the
 * specific ones are visible where the user is already looking.
 */

import { hostLabelOf } from '$lib/utils/host-name';
import { describeGone, reopenedNote, type GoneWork, type ReopenedNote } from '$lib/utils/gone-work';
import type { RestartChoice, RestartResult, ResumeCommand, ReturnsBy } from '$lib/utils/process-resume';
import { resumeRecords, type ResumeTarget } from '$lib/stores/resume-records';
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { hostRecovery, hostKeyOfSessionManager, hostLabelOfSessionManager } from '$lib/stores/host-recovery.svelte';
import {
  summarizeReplaceRestart
} from '$lib/utils/restart-messages';

/**
 * Why live state went away.
 *
 * `held-elsewhere` is the one case where the session is NOT dead: another client (a second
 * window on the shared instance) holds it, and the daemon refused to hand it over — a takeover
 * has to name the holder it displaces, and this window did not. The pane keeps its scrollback
 * and its record; what the user decides is whether to take it over from the other window.
 *
 * `unverified` is the other not-dead case: a remote PTY's re-attach was refused after a bridge
 * loss, or reconnect was exhausted (`pty:unverified`). "Could not verify" is not "gone" — the
 * daemon-side session is very likely still running — so nothing is deleted and nothing is
 * retired; the pane freezes and the user retries.
 *
 * `daemon-stopped` is the one the daemon itself tells us about: it answered `server.shutdown`
 * (a `tman stop-daemon`, an install, an explicit replace) and broadcast `server.shuttingDown`
 * before tearing down. It is NOT a crash and NOT a dropped network, and that difference is the
 * whole point of carrying it: a restart casualty invites a retry, a deliberate stop does not —
 * nothing is coming back until someone starts a daemon again. It is a daemon-wide notice rather
 * than a per-session casualty, so it names no sessions; whatever the restore path later finds
 * missing is reported separately, and the two must not overwrite each other.
 */
export type InterruptionReason =
  | 'daemon-restarted'
  | 'daemon-stopped'
  | 'held-elsewhere'
  | 'unverified';

/**
 * Reasons that describe a daemon rather than a set of sessions. They legitimately carry no
 * session ids, so the "an interruption holding no sessions is meaningless" rule — which drops
 * empty reports and sweeps emptied ones — must not apply to them.
 */
const DAEMON_NOTICE_REASONS: ReadonlySet<InterruptionReason> = new Set(['daemon-stopped']);

export type LostWith = 'terminal-host';

/**
 * Starts a lost session again. `choice` is the directory the user picked. `byItself` says nobody pressed anything: it
 * then runs as recorded, with no resume rule applied (`RestartRecord.byItself`).
 */
export type RestartLost = (sessionId: string, choice?: RestartChoice, byItself?: boolean) => RestartResult | Promise<RestartResult>;

export interface Interruption {
  /** Stable id so a banner can be dismissed and a pane marker can be matched to it. */
  id: string;
  sessionManagerId: string;
  sessionIds: string[];
  reason: InterruptionReason;
  /**
   * What the casualties WERE, in the user's words — "/acp agent chat", "terminal". Ids are
   * meaningless to the reader, and a banner that says only "2 sessions" makes them go hunting
   * for which. Optional: a reporter that cannot name the kind says nothing rather than guessing.
   */
  what?: string;
  /**
   * The client the daemon says still holds these sessions, for `held-elsewhere`. A takeover has
   * to NAME the holder it displaces — `process:attach` refuses an unnamed one — so without this
   * the pane marker can describe the problem and offer nothing.
   */
  holderClientId?: string;
  /**
   * The reporter's own words for what went wrong, when it has any — `pty:unverified` carries a
   * reason string from the transport. Shown after the generic sentence rather than replacing it:
   * the generic half is what a user can act on, the detail is what an issue report needs.
   */
  detail?: string;
  /**
   * What these sessions were lost WITH, when it was not the daemon: the process that runs terminals (the PTY host on
   * Windows). Same loss, same offers; only the sentence differs, because the daemon never restarted.
   */
  lostWith?: LostWith;
  /**
   * The daemon this is about, when the reporter knows it — `SessionServer.InstanceId`, a fresh
   * GUID per daemon process. It is what makes a second notice for the SAME daemon recognisable
   * as a repeat rather than a second death, and it is the same id `sm:processes` /
   * `acp:sessions` carry as `daemonInstanceId` for the restart-vs-exit question.
   */
  daemonInstanceId?: string;
  /**
   * Re-issues whatever attach would bring this session back, when the reporter knows which one.
   *
   * Two id-spaces reach this store and their attaches are different messages, so the knowledge
   * belongs with the reporter rather than in the marker: a `process.*` pane takes
   * `process:attach`, a pty-space one takes `pty:foreground`. Absent, the marker falls back to
   * the `process.*` path, which is what every pre-existing reporter used.
   */
  /** `byUser`: somebody pressed Retry, rather than the quiet recovery (user-open.ts). */
  retry?: (byUser?: boolean) => void | Promise<unknown>;
  /**
   * Retires the record behind one session when the user dismisses it. Optional: a reporter with
   * nothing persisted (a live process held by another window) has nothing to retire, and passing
   * a no-op would be indistinguishable from forgetting to.
   *
   * This is what stops a tombstone coming back on every reload: the marker is rendered from a
   * layout record that will still not be alive next time, so dismissing has to remove the record,
   * not just the marker.
   */
  retire?: (sessionId: string) => void;
  /**
   * The desktop process whose pane holds these sessions, when the reporter knows it. This is
   * what lets the process's dock card carry the loss: the card knows its process id and nothing
   * about inline sessions, so without the owner the ring reads "ready" over a dead pane.
   */
  ownerProcessId?: string;
  /**
   * Starts the lost session's command again in the same pane, for `daemon-restarted`. The
   * reporter supplies it because only the reporter knows the command, its owner and its host;
   * the marker just offers it. Restarting also retires the record, as a dismiss would — but only
   * once it says it started: a refused or failed restart leaves the tombstone up with its reason.
   */
  restart?: RestartLost;
  /**
   * True when this session's restart will have to ask where to run it (no directory recorded and
   * none provable): the marker then says "Restart in…" rather than promising a plain Restart.
   */
  restartNeedsCwd?: (sessionId: string) => boolean;
  /**
   * True when {@link restart} runs a command a second time, rather than opening a shell or going on with a
   * conversation: the marker then says the command was not run again, and its button reads "Run again".
   */
  runsAgain?: (sessionId: string) => boolean;
  /**
   * The resume command the lost terminal's own program recorded (OSC 7577), as the daemon that ran
   * it answered restore — undefined when it recorded none. The daemon decides it; the marker only
   * offers it (`lostSessionAction`), as "Resume" in place of Restart.
   */
  resumeCommand?: (sessionId: string) => ResumeCommand | undefined;
  /**
   * Runs {@link resumeCommand} as a fresh terminal under the same owner, in its directory, saying
   * whether it started. The marker dismisses the tombstone only once it did, as for Restart.
   */
  resume?: (sessionId: string) => RestartResult | Promise<RestartResult>;
  /**
   * Where a resume of this session goes, as a target of the one resume path (`resume-records.ts`): what a flow
   * the user started — a replace's Continue — hands its records to (`resumeRecords`).
   */
  resumeTarget?: (sessionId: string) => ResumeTarget | undefined;
  /**
   * How the daemon said this casualty comes back by itself (its shutdown ledger, read by `returnsBy`): `restart` runs
   * {@link restart}, `conversation` resumes {@link resumeCommand} and nothing else, null leaves it to the user. The
   * reporter reads the daemon's answer; this store only acts on it. No answer is no permission.
   */
  autoRestart?: (sessionId: string) => ReturnsBy | null;
  /** The session ended with the computer: what the daemon knows of it. */
  gone?: (sessionId: string) => GoneWork | undefined;
  at: Date;
}

/**
 * Bounded. An interruption is a moment, and a page that reconnects against a dead daemon reports
 * one per attachment per attempt — unbounded growth for the life of the tab, in a list whose
 * only reader shows the most recent losses. Oldest are dropped first.
 */
const MAX_INTERRUPTIONS = 50;

/**
 * How long a replace the user asked for counts as expected. A replace deploys the new server,
 * starts it and reconnects before restore finds what it ended, which takes minutes on a slow
 * host. Past this, a loss on that host is news again.
 */
const EXPECTED_REPLACEMENT_MS = 10 * 60_000;

/**
 * Quiet recovery for an `unverified` casualty whose reporter opted in (`recoverQuietly`).
 *
 * Most "could not verify" moments are a blip: a bridge drops and comes back, an attach lands
 * while the host is still restarting its daemon. A marker, a toast and a frozen pane for each of
 * those trains the user to ignore them, and the Retry the marker offered would have worked a
 * second later anyway. So the store makes those retries itself first, spaced by these delays —
 * each waits for the previous attempt to settle, so two attaches never race — and the casualty
 * becomes visible only once every attempt has failed.
 *
 * Recovery is still on EVIDENCE: a retry resolving proves nothing. Only the reporter's own
 * `clearSession` (output came back, the attach was answered) or a dismissal ends the window
 * early. An entry never cleared surfaces exactly as an immediate report would have.
 */
export const QUIET_RETRY_DELAYS_MS: readonly number[] = [750, 2_500, 6_000];

const LOST_WITH_TEXT: Record<LostWith, string> = {
  'terminal-host': 'the background process that runs terminals stopped'
};

const REASON_TEXT: Record<InterruptionReason, string> = {
  'daemon-restarted': 'the session daemon restarted',
  'daemon-stopped': 'the session daemon was stopped',
  'held-elsewhere': 'another window holds it',
  unverified: 'the connection dropped and it could not be verified'
};

/**
 * Human-readable summary for a banner. Counts sessions rather than listing ids, because ids are
 * meaningless to the reader — the pane markers say which ones.
 */
export function describeInterruption(i: Interruption): string {
  // A daemon notice counts no sessions — it does not know which ones it took, and the honest
  // statement is about the host, not a number. It also says plainly that retrying is pointless,
  // because the generic "could not be reattached" wording reads as "try again", which is exactly
  // the wrong instruction for a daemon somebody deliberately stopped.
  if (i.reason === 'daemon-stopped') {
    const host = i.what ?? i.sessionManagerId;
    const why = i.detail ? ` (${i.detail})` : '';
    return `The session daemon on ${host} was stopped${why}. Its sessions are gone — reconnecting will not bring them back.`;
  }
  const n = i.sessionIds.length;
  const noun = i.what ?? (n === 1 ? 'session' : 'sessions');
  // "unverified" is deliberately phrased as an unknown, not a loss: saying it "could not be
  // reattached" would report a session that is probably still running on the daemon as dead,
  // which is the same mistake as routing it to pty:exited.
  if (i.reason === 'unverified') {
    if (isStillRunning(i.detail)) {
      return `${n} ${noun} ${n === 1 ? 'is' : 'are'} still running. BeagleTerm hasn't reconnected to ${n === 1 ? 'it' : 'them'} yet, and keeps trying.`;
    }
    return `${n} ${noun} may still be running, but ${REASON_TEXT[i.reason]}.`;
  }
  const gone = i.gone?.(i.sessionIds[0]);
  if (gone && n === 1) return describeGone(gone, hostKeyOfSessionManager(i.sessionManagerId));
  if (gone) {
    const how = gone.cause === 'machine' ? 'restarted' : 'restarted or you signed out';
    return `${n} terminals ended when the computer they ran on ${how}. Each one says how to get it back.`;
  }
  if (i.lostWith) return `${n} ${noun} ended because ${LOST_WITH_TEXT[i.lostWith]}.`;
  return `${n} ${noun} could not be reattached because ${REASON_TEXT[i.reason]}.`;
}

/**
 * The host said the program runs (`SessionServer.StillRunningMessage`, `LeftRunning.Reason`): a crash left it in its
 * terminal host, which has not answered the new session server yet. Said in those words and nothing else. "Lost" or
 * "unverified" is how somebody starts a second copy of a build that is still going.
 */
const isStillRunning = (detail?: string): boolean => detail?.startsWith('Still running.') === true;

/**
 * The marker written into an affected pane. `runsAgain`: a command was cut off (`Interruption.runsAgain`), so it says
 * that it was not run again.
 */
export function describeLostSession(reason: InterruptionReason, detail?: string, lostWith?: LostWith, runsAgain = false): string {
  const suffix = detail ? ` (${detail})` : '';
  if (runsAgain && reason === 'daemon-restarted') {
    const when = lostWith ? LOST_WITH_TEXT[lostWith] : 'the session server restarted';
    return `This command was cut off when ${when}. It was not run again.${suffix}`;
  }
  if (lostWith) return `session lost: ${LOST_WITH_TEXT[lostWith]}${suffix}`;
  if (reason === 'held-elsewhere') return `session held elsewhere: ${REASON_TEXT[reason]}${suffix}`;
  if (reason === 'unverified' && isStillRunning(detail)) return detail!;
  if (reason === 'unverified') return `session unverified: ${REASON_TEXT[reason]}${suffix}`;
  return `session lost: ${REASON_TEXT[reason]}${suffix}`;
}

/** The line a tombstone block shows for a lost terminal, naming what it ran. */
export function lostSessionLine(command: string, runsAgain: boolean): string {
  return runsAgain ? `Cut off, not run again: ${command}` : `${describeLostSession('daemon-restarted')} — ${command || 'session'}`;
}

/** What a reporter hands {@link interruptions.report}. */
export interface ReportInput {
  sessionManagerId: string;
  sessionIds: string[];
  reason: InterruptionReason;
  /**
   * The host the sessions live on, when the reporter knows it better than the session manager
   * does (a manager this page never connected). Otherwise resolved from `sessionManagerId`.
   */
  connectionKey?: string;
  what?: string;
  holderClientId?: string;
  detail?: string;
  lostWith?: LostWith;
  /** `byUser`: somebody pressed Retry, rather than the quiet recovery (user-open.ts). */
  retry?: (byUser?: boolean) => void | Promise<unknown>;
  retire?: (sessionId: string) => void;
  ownerProcessId?: string;
  restart?: RestartLost;
  /**
   * True when this session's restart will have to ask where to run it (no directory recorded and
   * none provable): the marker then says "Restart in…" rather than promising a plain Restart.
   */
  restartNeedsCwd?: (sessionId: string) => boolean;
  /** Whether its restart runs a command a second time (see `Interruption.runsAgain`). */
  runsAgain?: (sessionId: string) => boolean;
  /** The lost terminal's OSC 7577 resume command, as its daemon answered (see `Interruption.resumeCommand`). */
  resumeCommand?: (sessionId: string) => ResumeCommand | undefined;
  /** Runs it as a fresh terminal under the same owner (see `Interruption.resume`). */
  resume?: (sessionId: string) => RestartResult | Promise<RestartResult>;
  /** Where its resume goes (see `Interruption.resumeTarget`). */
  resumeTarget?: (sessionId: string) => ResumeTarget | undefined;
  /** How the daemon said it comes back by itself (see `Interruption.autoRestart`). */
  autoRestart?: (sessionId: string) => ReturnsBy | null;
  /** It ended with the computer (see `Interruption.gone`). */
  gone?: (sessionId: string) => GoneWork | undefined;
  /**
   * Try `retry` quietly before showing anything ({@link QUIET_RETRY_DELAYS_MS}). Honoured only
   * for `unverified` with a retry: every other reason is a verdict, not a blip.
   */
  recoverQuietly?: boolean;
  /**
   * Called when the casualty becomes visible — at once, or after quiet recovery failed — so the
   * reporter paints its own half (a frozen pane, a failed tab) with the marker, never during a
   * window that may still recover.
   */
  onSurface?: () => void;
}

function createInterruptionStore() {
  let interruptions = $state<Interruption[]>([]);
  /** Session ids currently marked lost, so a pane can ask about itself in O(1). */
  let lostSessions = $state<Map<string, InterruptionReason>>(new Map());

  interface QuietEntry { input: ReportInput; cancelled: boolean; abort: AbortController }
  function cancelQuiet(entry: QuietEntry) {
    entry.cancelled = true;
    entry.abort.abort();
  }
  /** Casualties being recovered quietly, keyed like the dedupe (reason + owner + sessions). */
  const quiet = new Map<string, QuietEntry>();
  const quietKey = (i: { reason: InterruptionReason; ownerProcessId?: string; sessionIds: string[] }) =>
    `${i.reason}|${i.ownerProcessId ?? ''}|${[...i.sessionIds].sort().join(',')}`;

  async function recoverQuietly(key: string, entry: QuietEntry) {
    // The host the casualty lives on. Its attempts are spent only while that host can answer:
    // a retry against a host still in its reconnect backoff proves nothing, and spending all
    // three there is how six sessions on one host surfaced together seconds into a reconnect
    // that then succeeded. While it is down the window waits for it (host-recovery.svelte.ts),
    // and each attempt takes one of the host's few recovery slots.
    const host = entry.input.connectionKey ?? hostKeyOfSessionManager(entry.input.sessionManagerId);
    const release = hostRecovery.track(host);
    try {
      for (const delay of QUIET_RETRY_DELAYS_MS) {
        await new Promise((resolve) => setTimeout(resolve, delay));
        if (entry.cancelled) return;
        const outcome = await hostRecovery.run(host, async () => {
          if (entry.cancelled) return;
          try {
            await entry.input.retry?.();
          } catch {
            // A thrown retry is a failed attempt like any other: the next one, or the marker, follows.
          }
        }, { signal: entry.abort.signal });
        if (entry.cancelled) return;
        // The host is not coming back on its own (its reconnect gave up, or it was disconnected):
        // further attempts cannot succeed, so the casualty is shown now.
        if (outcome !== 'up') break;
      }
    } finally {
      release();
    }
    quiet.delete(key);
    store.report({ ...entry.input, recoverQuietly: false });
    // Surfaced from a timer, outside any Svelte event: paint now (flush-sync rule).
    flushSync();
  }

  /** Drops a session from every quiet recovery; one left holding nothing is cancelled. */
  function settleQuiet(sessionId: string) {
    for (const [key, entry] of quiet) {
      if (!entry.input.sessionIds.includes(sessionId)) continue;
      entry.input = { ...entry.input, sessionIds: entry.input.sessionIds.filter((s) => s !== sessionId) };
      if (entry.input.sessionIds.length === 0) {
        cancelQuiet(entry);
        quiet.delete(key);
      }
    }
  }

  /**
   * Hosts whose daemon was just seen to restart (`connection:daemonRestarted`), with when. The
   * host's restart is toasted once, by {@link store.noticeDaemonRestarted}; the casualties each
   * process then finds on that host mark their panes and do not toast again.
   */
  const hostRestarts = new Map<string, number>();
  const hostRestartDaemons = new Map<string, string>();
  const HOST_RESTART_WINDOW_MS = 120_000;
  const hostOf = (i: { connectionKey?: string; sessionManagerId: string }) =>
    i.connectionKey ?? hostKeyOfSessionManager(i.sessionManagerId) ?? i.sessionManagerId;

  /**
   * Hosts whose server the user just chose to replace (Replace now, Replace all, or Replace in the
   * replace dialog), with when. A replace ends every session that host's daemon holds, and the
   * user knows it, because they asked for it. So for this window the daemon's stop, its restart
   * and each pane's casualty are not news: no toast. What comes back by itself is the daemon's
   * decision, as after any other stop; a command that was cut off waits on its marker.
   */
  const expectedReplacements = new Map<string, number>();
  const expectingReplacement = (host: string | undefined): boolean => {
    if (!host) return false;
    const at = expectedReplacements.get(host);
    if (at === undefined) return false;
    if (Date.now() - at < EXPECTED_REPLACEMENT_MS) return true;
    expectedReplacements.delete(host);
    return false;
  };

  /** What a successful auto-restart settles, like the marker's own Restart (removes the tombstone). */
  let settleLost: (sessionId: string, cameBackAs?: string, by?: ReturnsBy, reopened?: ReopenedNote) => void = (sessionId) => store.dismissSession(sessionId);

  /** How `sessionId` comes back with nobody asking, or null. A conversation only from its resume record. */
  function comesBackBy(entry: Interruption, sessionId: string): ReturnsBy | null {
    const by = entry.autoRestart?.(sessionId);
    if (by === 'conversation') return entry.resumeTarget && entry.resumeCommand?.(sessionId) ? by : null;
    return by === 'restart' && entry.restart ? by : null;
  }

  /**
   * Brings back each lost session the daemon said comes back by itself, after the reporter's own flow has drawn
   * its tombstones (the marker's Restart runs later than the report, and so does this).
   */
  function autoRestart(entry: Interruption, host: string, chosen: ReadonlySet<string>, expected: boolean) {
    const run = entry.restart;
    setTimeout(() => {
      void (async () => {
        const refused: string[] = [];
        const refusedIds: string[] = [];
        const settle = (sessionId: string, result: RestartResult, by: ReturnsBy) => {
          // The new block says how it came back: its conversation goes on, or it started again.
          if (result.ok) {
            console.info(`[interruptions] restarted ${sessionId} by itself after the server ${expected ? 'replace' : 'restart'}`);
            const gone = entry.gone?.(sessionId);
            settleLost(sessionId, result.executionId, by, gone && reopenedNote(gone, host === entry.sessionManagerId ? undefined : host));
          } else {
            console.info(`[interruptions] ${sessionId} not restarted by itself: ${result.message}`);
            refused.push(result.message);
            refusedIds.push(sessionId);
          }
        };
        const lost = [...entry.sessionIds].filter((id) => chosen.has(id) && lostSessions.get(id) === 'daemon-restarted');

        // An agent's conversation is resumed from its record (its program's OSC 7577 report, or one the daemon
        // synthesised — claude --resume <id>) through the one resume path, all of them in one call: each
        // independent, none retried, every outcome back. With no record, nothing runs. A record alone starts
        // nothing either: any program can leave one.
        const byRecord: string[] = [];
        const items: Parameters<typeof resumeRecords>[0][number][] = [];
        const restartOnly: string[] = [];
        for (const sessionId of lost) {
          const by = comesBackBy(entry, sessionId);
          if (by === 'restart') { restartOnly.push(sessionId); continue; }
          if (by !== 'conversation') continue;
          const cmd = entry.resumeCommand?.(sessionId);
          const target = cmd ? entry.resumeTarget?.(sessionId) : undefined;
          if (!cmd || !target) continue;
          byRecord.push(sessionId);
          items.push({ record: { kind: 'argv', ...cmd }, target });
        }
        try {
          resumeRecords(items).forEach((result, i) => settle(byRecord[i], result, 'conversation'));
        } catch (err) {
          refused.push(err instanceof Error ? err.message : String(err));
          refusedIds.push(...byRecord);
        }

        // A shell, or a command somebody asked to have run again: the standard restart, as recorded (`byItself`).
        // Never with a choice of directory: nothing unattended picks one.
        // A record whose directory is neither recorded nor provable is refused here and stays for the user's
        // own "Restart in…" on its marker; one with no restart at all keeps its tombstone.
        for (const sessionId of restartOnly) {
          if (!run) continue;
          try {
            settle(sessionId, await run(sessionId, undefined, true), 'restart');
          } catch (err) {
            refused.push(err instanceof Error ? err.message : String(err));
            refusedIds.push(sessionId);
          }
        }
        if (refusedIds.length > 0) {
          // The tombstone stays, with its Restart, and says an automatic one was tried and why it did not happen.
          const gone = entry.gone?.(refusedIds[0]) !== undefined;
          const tried = gone ? `It was not reopened: ${refused[0]}` : `an automatic restart was tried: ${refused[0]}`;
          interruptions = interruptions.map((i) => (i.id === entry.id
            ? { ...i, detail: i.detail ? `${i.detail}; ${tried}` : tried }
            : i));
        }
        // A shell that was not reopened after a restart of the computer says why in its own pane.
        if (refused.length > 0 && !refusedIds.some((id) => entry.gone?.(id))) {
          // One toast for the whole replace, however many hosts it covered; each host is a
          // failure line of its own, with "Go to" its pane.
          notificationStore.showToast(
            'Not restarted after the replace',
            refused[0],
            'warning',
            { demand: 'Decide', groupKey: 'sessions:replace-restart', summarize: summarizeReplaceRestart,
              member: { id: host, label: hostLabelOf(host), detail: refused[0], count: refused.length, failed: true,
                ...(entry.ownerProcessId ? { origin: { processId: entry.ownerProcessId } } : {}) } }
          );
        }
        flushSync();
      })();
    }, 0);
  }

  /** Appends within the bound. Shared by every reporter so the cap has one implementation. */
  function append(entry: Interruption) {
    const appended = [...interruptions, entry];
    interruptions = appended.length > MAX_INTERRUPTIONS
      ? appended.slice(appended.length - MAX_INTERRUPTIONS)
      : appended;
  }

  const store = {
    get interruptions() {
      return interruptions;
    },

    /** True when this specific session was a casualty, for the inline pane marker. */
    reasonFor(sessionId: string): InterruptionReason | undefined {
      return lostSessions.get(sessionId);
    },

    /**
     * The reason a process's pane is interrupted, for its dock card — the most actionable one
     * when several apply. Only sessions still marked lost count: a dismissed or retried session
     * no longer holds the card. Undefined when nothing under this process is interrupted.
     */
    forOwner(ownerProcessId: string): InterruptionReason | undefined {
      let found: InterruptionReason | undefined;
      for (const i of interruptions) {
        if (i.ownerProcessId !== ownerProcessId) continue;
        if (!i.sessionIds.some((id) => lostSessions.get(id) === i.reason)) continue;
        // held-elsewhere and unverified offer an act (take over, retry); a restart offers only
        // dismiss. When both apply, the one the user can do something about wins.
        if (i.reason !== 'daemon-restarted') return i.reason;
        found = i.reason;
      }
      return found;
    },

    /** Every session under this process still marked lost to a daemon restart. */
    restartCasualtiesFor(ownerProcessId: string): string[] {
      const ids = new Set<string>();
      for (const i of interruptions) {
        if (i.ownerProcessId !== ownerProcessId) continue;
        for (const id of i.sessionIds) if (lostSessions.get(id) === 'daemon-restarted') ids.add(id);
      }
      return [...ids];
    },

    /**
     * Records an interruption. A report with no sessions is dropped: an interruption nobody
     * noticed is not worth a banner, and an empty one would still render "0 sessions".
     */
    report(input: ReportInput) {
      if (input.sessionIds.length === 0) return;

      if (input.recoverQuietly && input.retry && input.reason === 'unverified') {
        const key = quietKey(input);
        // Already on screen: a repeat is an ordinary deduped report, not a new blip.
        const visible = interruptions.some((i) => quietKey(i) === key);
        if (!visible) {
          const pending = quiet.get(key);
          // A repeat while recovering (a failed attempt re-reports) refreshes the closures and
          // keeps the schedule: restarting it would let a flapping link stay hidden forever.
          if (pending) { pending.input = { ...input, sessionIds: pending.input.sessionIds }; return; }
          const entry: QuietEntry = { input: { ...input, sessionIds: [...input.sessionIds] }, cancelled: false, abort: new AbortController() };
          quiet.set(key, entry);
          void recoverQuietly(key, entry);
          return;
        }
      }

      const entry: Interruption = {
        id: crypto.randomUUID(),
        sessionManagerId: input.sessionManagerId,
        sessionIds: [...input.sessionIds],
        reason: input.reason,
        what: input.what,
        holderClientId: input.holderClientId,
        detail: input.detail,
        lostWith: input.lostWith,
        retry: input.retry,
        retire: input.retire,
        ownerProcessId: input.ownerProcessId,
        restart: input.restart,
        restartNeedsCwd: input.restartNeedsCwd,
        runsAgain: input.runsAgain,
        resumeCommand: input.resumeCommand,
        resume: input.resume,
        resumeTarget: input.resumeTarget,
        autoRestart: input.autoRestart,
        gone: input.gone,
        at: new Date()
      };

      const nextLost = new Map(lostSessions);
      for (const id of entry.sessionIds) nextLost.set(id, entry.reason);
      lostSessions = nextLost;

      // Dedupe on (owner + sessions + reason): a reconnect re-reports the SAME casualty every
      // time it retries, and without this every retry stacked a fresh entry — up to the 50-entry
      // cap — each with its own toast, and `entryFor` kept answering with the OLDEST one's
      // closures (retry/retire/restart), which a later reporter may have already superseded.
      // The owner is part of the key but never the WHOLE key: two reports for one owner with
      // different lost sets are different casualties — keying on the owner alone let the second
      // replace the first, and the first entry's tombstones lost their Dismiss/Restart while
      // `lostSessions` still marked them.
      const dedupeKey = (i: { ownerProcessId?: string; sessionIds: string[] }) =>
        `${i.ownerProcessId ?? ''}|${[...i.sessionIds].sort().join(',')}`;
      const key = dedupeKey(entry);
      const existingIndex = interruptions.findIndex(
        (i) => i.reason === entry.reason && dedupeKey(i) === key
      );
      if (existingIndex !== -1) {
        // Replace in place — newest closures win — and do not re-toast: the user already saw
        // this interruption reported once, and repeating the toast on every retry is noise, not
        // news.
        interruptions = interruptions.map((i, idx) => (idx === existingIndex ? entry : i));
        input.onSurface?.();
        return;
      }

      append(entry);
      input.onSurface?.();

      // Whatever a stop, crash or replace cut off that the daemon decided comes back by itself (its shutdown
      // ledger) does, however the replace started — this window, another, an upgrade, `tman stop-daemon`.
      // Everything else waits for the user: a command never runs a second time by itself, and no answer from
      // the daemon is not a yes. After a replace the user asked for, nothing here is news.
      if (entry.reason === 'daemon-restarted') {
        const expected = expectingReplacement(hostOf(input));
        const chosen = new Set(entry.sessionIds.filter((id) => comesBackBy(entry, id) !== null));
        if (chosen.size > 0) autoRestart(entry, hostOf(input), chosen, expected);
        if (expected || chosen.size === entry.sessionIds.length) return;
      }

      // The host's restart was already announced once: this pane is one of its casualties, and
      // its marker, dock card and Inbox row say so without a toast per process.
      const restartedAt = hostRestarts.get(hostOf(input));
      if (entry.reason === 'daemon-restarted' && restartedAt !== undefined
        && Date.now() - restartedAt < HOST_RESTART_WINDOW_MS) return;

      // Pane marker + Inbox, never a toast. The pane that held the work shows a tombstone with Restart and
      // Dismiss, its dock card says so, and the Inbox lists it under "To review" and pulses until it is dealt
      // with. A toast repeated that, and the drawer added a row each time it fired. The history keeps one entry
      // per host and reason, counted, so "what happened while I was away" still has an answer. `warning`, not
      // `error`: nothing failed, state was interrupted, and the scrollback is still there.
      const host = hostOf(input);
      notificationStore.record('Sessions interrupted', describeInterruption(entry), {
        severity: 'warning',
        scope: 'host',
        dedupeKey: `sessions-interrupted:${host}|${entry.reason}`,
        ...(entry.ownerProcessId ? { origin: { processId: entry.ownerProcessId } } : {})
      });
    },

    /**
     * The daemon on one host answered `server.shutdown` and is tearing down — somebody stopped it
     * on purpose. Recorded as an interruption like any other so it lands on the same surfaces,
     * but as a DAEMON notice: it names no sessions, marks none lost, and retires nothing.
     *
     * Three things it deliberately does not do. It does not delete layout state — AGENTS.md is
     * explicit that a failed reattach must never delete state, and a deliberate stop is still
     * "these sessions are gone", not "forget this desktop". It does not overwrite a casualty
     * report: whatever restore found missing is a separate, per-session record with its own
     * markers, and this notice sits alongside it. And it does not repeat: a daemon broadcasts
     * once, but the GUI may hear it on more than one bridge to the same host, and a second
     * banner for a death the user has already been told about is noise.
     */
    noticeDaemonStopped(input: {
      sessionManagerId: string;
      /** The daemon's own words for why (`--stop-local`, `install`, …), when it gave any. */
      detail?: string;
      daemonInstanceId?: string;
      /** A human name for the host, when the caller has one. Falls back to the id. */
      what?: string;
    }) {
      // Attribution is the point of the message: a GUI attached to two hosts has to say WHICH
      // daemon stopped. An unattributable notice is dropped rather than shown against nothing —
      // and an empty id would compare equal to another empty one, which is the null-match trap
      // (.claude/rules/correlation-ids.md).
      if (!input.sessionManagerId) return;

      // Once per HOST: the daemon's `server.shuttingDown` reaches every session manager wired on
      // its bridge, so six managers on one host heard one death six times. A manager whose host
      // this page cannot name is its own host, as before.
      const host = hostKeyOfSessionManager(input.sessionManagerId) ?? input.sessionManagerId;
      const already = interruptions.some(
        (i) => i.reason === 'daemon-stopped'
          && (hostKeyOfSessionManager(i.sessionManagerId) ?? i.sessionManagerId) === host
          && i.daemonInstanceId === input.daemonInstanceId
      );
      if (already) return;

      const entry: Interruption = {
        id: crypto.randomUUID(),
        sessionManagerId: input.sessionManagerId,
        sessionIds: [],
        reason: 'daemon-stopped',
        what: input.what,
        detail: input.detail,
        daemonInstanceId: input.daemonInstanceId,
        at: new Date()
      };
      append(entry);

      // Stopped because the user replaced it: they already know.
      if (expectingReplacement(host)) return;

      // The Inbox lists the stopped daemon under its host (inbox.svelte.ts daemonStops); the history keeps one
      // entry per host. No toast: see report() above.
      notificationStore.record('Session daemon stopped', describeInterruption(entry), {
        severity: 'warning',
        scope: 'host',
        dedupeKey: `daemon-stopped:${host}`
      });
    },

    /**
     * The daemon on one host was replaced while this page was away from it (the backend saw a
     * different instance answer the reconnected bridge). Said ONCE for the host: every session
     * it held is gone, and each process's re-verify will mark its own panes without repeating
     * the news. A repeat for the same host and daemon is ignored.
     */
    noticeDaemonRestarted(input: { connectionKey: string; daemonInstanceId?: string; what?: string; sessionManagers?: number }) {
      if (!input.connectionKey) return;
      const seen = hostRestartDaemons.get(input.connectionKey);
      if (seen !== undefined && seen === (input.daemonInstanceId ?? '')) return;
      hostRestartDaemons.set(input.connectionKey, input.daemonInstanceId ?? '');
      hostRestarts.set(input.connectionKey, Date.now());
      if (expectingReplacement(input.connectionKey)) return;
      const host = input.what ?? input.connectionKey;
      // Each pane that held a session marks it, with Restart, and the Inbox lists them: no toast (see report()).
      notificationStore.record(
        'Session daemon restarted',
        `The session daemon on ${host} restarted, so the sessions it was running are gone. Each pane that held one says so. A command that was cut off is not run again by itself.`,
        { severity: 'warning', scope: 'host', dedupeKey: `daemon-restarted:${input.connectionKey}` }
      );
    },

    /**
     * The user chose to replace these hosts' servers: what that ends is expected, so it is
     * restarted rather than reported (see {@link expectedReplacements}).
     */
    expectReplacement(hostKeys: readonly string[]) {
      const now = Date.now();
      for (const key of hostKeys) if (key) expectedReplacements.set(key, now);
    },

    /** True while a replace the user asked for is still landing on this host. */
    isReplacing(hostKey: string): boolean {
      return expectingReplacement(hostKey);
    },

    /**
     * What a successful automatic restart does with the lost session, installed by the execution
     * actions (they own the tombstone block, which this store cannot reach). Defaults to dismissing
     * the marker alone.
     */
    setLostSessionSettler(fn: (sessionId: string, cameBackAs?: string, by?: ReturnsBy, reopened?: ReopenedNote) => void) {
      settleLost = fn;
    },

    /** The interruption that claimed this session, for a pane marker's actions. */
    entryFor(sessionId: string): Interruption | undefined {
      return interruptions.find((i) => i.sessionIds.includes(sessionId));
    },

    /**
     * The daemon says another client holds this session now (`process:activity`'s `holderClientId`): a
     * takeover has to name the CURRENT holder, so the standing `held-elsewhere` entry follows it.
     */
    setHolder(sessionId: string, holderClientId: string) {
      if (lostSessions.get(sessionId) !== 'held-elsewhere') return;
      interruptions = interruptions.map((i) => (i.reason === 'held-elsewhere' && i.sessionIds.includes(sessionId)
        && i.holderClientId !== holderClientId ? { ...i, holderClientId } : i));
    },

    /** The sessions standing as `held-elsewhere`, with what a re-check needs of each. */
    heldElsewhere(): Array<{ sessionId: string; sessionManagerId: string; holderClientId?: string }> {
      const out: Array<{ sessionId: string; sessionManagerId: string; holderClientId?: string }> = [];
      for (const i of interruptions) {
        if (i.reason !== 'held-elsewhere') continue;
        for (const sessionId of i.sessionIds) {
          if (lostSessions.get(sessionId) === 'held-elsewhere') {
            out.push({ sessionId, sessionManagerId: i.sessionManagerId, holderClientId: i.holderClientId });
          }
        }
      }
      return out;
    },

    /** Dismisses one banner. The pane markers stay: the panes are still dead. */
    dismiss(id: string) {
      interruptions = interruptions.filter((i) => i.id !== id);
    },

    /**
     * The user acknowledged ONE session: drop its marker, and retire whatever record produced it
     * so a reload does not report the same loss again. An interruption left holding no sessions
     * goes with it — its banner would say "0 sessions".
     */
    dismissSession(sessionId: string) {
      settleQuiet(sessionId);
      const entry = interruptions.find((i) => i.sessionIds.includes(sessionId));
      entry?.retire?.(sessionId);
      store.recovered(sessionId);
    },

    /**
     * Takes the report of one session back and leaves its record: the daemon holds a terminal that was reported lost
     * with the one before it.
     */
    recovered(sessionId: string) {
      settleQuiet(sessionId);
      interruptions = interruptions
        .map((i) => (i.sessionIds.includes(sessionId)
          ? { ...i, sessionIds: i.sessionIds.filter((s) => s !== sessionId) }
          : i))
        // A daemon notice never held sessions, so the "emptied out" sweep is not about it.
        // Without this guard, acknowledging any unrelated pane silently deleted the only
        // statement of WHY everything died.
        .filter((i) => i.sessionIds.length > 0 || DAEMON_NOTICE_REASONS.has(i.reason));
      if (lostSessions.has(sessionId)) {
        const next = new Map(lostSessions);
        next.delete(sessionId);
        lostSessions = next;
      }
    },

    /**
     * Clears a session's lost mark, for when it is genuinely revived (relaunched or replaced).
     * Not called on dismissal — hiding the banner does not bring the session back.
     */
    clearSession(sessionId: string) {
      settleQuiet(sessionId);
      if (!lostSessions.has(sessionId)) return;
      const next = new Map(lostSessions);
      next.delete(sessionId);
      lostSessions = next;
    },

    /** True while this session is being recovered quietly — no marker yet, and maybe never. */
    isRecovering(sessionId: string): boolean {
      for (const entry of quiet.values()) if (entry.input.sessionIds.includes(sessionId)) return true;
      return false;
    },

    /**
     * Test seam: ends every quiet window now, as if each attempt had failed — for tests about
     * what a SURFACED casualty does, which would otherwise have to drive the retries' deadlines.
     */
    endQuietRecovery() {
      const pending = [...quiet.values()];
      quiet.clear();
      for (const entry of pending) {
        cancelQuiet(entry);
        store.report({ ...entry.input, recoverQuietly: false });
      }
    },

    /** Test seam. */
    reset() {
      for (const entry of quiet.values()) cancelQuiet(entry);
      quiet.clear();
      interruptions = [];
      lostSessions = new Map();
      hostRestarts.clear();
      hostRestartDaemons.clear();
      expectedReplacements.clear();
    }
  };
  return store;
}

export const interruptions = createInterruptionStore();

/**
 * `sm:daemon-stopped` — the GUI's relay of the daemon's `server.shuttingDown` broadcast
 * (SmHandler's notification map). Consumed here rather than by a reporter because there is no
 * session, no pane and no request behind it: it is a statement about a host, and this store is
 * where statements about lost live state already live.
 *
 * The id: `BridgeNotificationRouter` injects the bridge's session-manager id as `sessionId`
 * (`CorrelationTuple`), which is the field-name confusion `RequestIds.RoutingSessionId` exists
 * for on the backend — so read `sessionManagerId` first and fall back to `sessionId`, and treat
 * a payload with neither as unattributable rather than matching it against nothing.
 *
 * Subscribed at module load, never torn down: the store is a singleton for the life of the tab,
 * and a daemon can stop at any moment, including while no desktop is mounted.
 */
try {
  on<{
    sessionManagerId?: string;
    sessionId?: string;
    reason?: string;
    instanceId?: string;
    pid?: number;
  }>('sm:daemon-stopped', (payload) => {
    const sessionManagerId = payload?.sessionManagerId || payload?.sessionId;
    if (!sessionManagerId) return;
    interruptions.noticeDaemonStopped({
      sessionManagerId,
      detail: typeof payload?.reason === 'string' ? payload.reason : undefined,
      daemonInstanceId: typeof payload?.instanceId === 'string' ? payload.instanceId : undefined,
      // Name the host, not the manager: the banner said "The session daemon on 3f9c… was stopped".
      what: hostLabelOfSessionManager(sessionManagerId)
    });
    // Mutating $state from a WebSocket callback: outside Svelte's event handling nothing flushes
    // on its own, and the banner would appear only on the user's next click
    // (.claude/rules/flush-sync.md). Flushed AFTER the mutation rather than wrapping it: under
    // the SSR resolution vitest uses, `flushSync(fn)` never calls fn, so wrapping the mutation
    // makes the notice unobservable in every unit test while working fine in the browser.
    flushSync();
  });
} catch (err) {
  // No message bus in this context (a unit test that stubs the module, SSR). The store still
  // works for every direct reporter; only the daemon notice is unavailable. Logged rather than
  // swallowed: silence here reads exactly like a daemon that never announced its stop.
  // eslint-disable-next-line no-console
  console.warn('[interruptions] could not subscribe to sm:daemon-stopped', err);
}

/**
 * `connection:daemonRestarted` — the backend asked a reconnected host's daemon who it is, and it
 * was not the daemon that answered before (EventBridge.ReportDaemonOnReconnectAsync). One per
 * host, however many sessions it held.
 */
try {
  on<{ connectionKey?: string; daemonInstanceId?: string }>('connection:daemonRestarted', (payload) => {
    if (!payload?.connectionKey) return;
    interruptions.noticeDaemonRestarted({
      connectionKey: payload.connectionKey,
      daemonInstanceId: payload.daemonInstanceId,
      what: hostLabelOf(payload.connectionKey)
    });
    flushSync();
  });
} catch (err) {
  // eslint-disable-next-line no-console
  console.warn('[interruptions] could not subscribe to connection:daemonRestarted', err);
}

// A live upgrade and a notification the daemon had no room for are the DAEMON's notices: it posts them to the host's
// queue (HostNotices: `beagleterm.server.upgraded`, `beagleterm.server.busy.<method>`), and the window shows them from
// the post feed like any other post. The window used to toast its own sighting of each, so a window that was away
// heard of neither.

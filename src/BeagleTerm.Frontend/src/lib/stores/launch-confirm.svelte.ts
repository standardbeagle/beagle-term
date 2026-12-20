/**
 * "Last cd failed. Start claude in ~/work/core/agnt anyway?" — the command bar's question before a program starts
 * right after a folder change that left the shell where it was.
 *
 * The DAEMON decides it (`LaunchAfterFailedCd`): a line it routes to a terminal is answered `sm:exec:confirm` instead
 * of `sm:exec:routed` when the session's latest command was a failed `cd`, and nothing starts. This store holds the
 * question per session manager until the user answers; the bar draws it and the execution actions carry the answer
 * (Start resends the same exec with `launchConfirmed`, Cancel drops the pending block). Start is the default — Enter
 * starts, Escape cancels — because the question exists to be seen, not to block.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { sessionManagerStore } from './session-manager.svelte';
import { collapseHome, isCaseInsensitivePlatform } from '$lib/utils/path-display';

export interface LaunchConfirm {
  /** The pending execution the launch belongs to (`clientExecutionId`). */
  executionId: string;
  sessionManagerId: string;
  /** The program, as the line the user typed names it (the wire carries no command text). */
  program: string;
  /** The folder change that failed, as typed (`cd`, `Set-Location`, …). */
  verb: string;
  /** Where the shell still is: where the program would start. */
  cwd: string;
  /** Start, for a launch that is not a command line (`/claude`, `/x`): absent, Start resends the pending exec. */
  start?: () => void;
  /** Drops what waits on the answer, when a newer question takes this one's place. */
  drop?: () => void;
}

/** Reads `sm:exec:confirm` off the wire; anything malformed is no question at all. */
export function parseLaunchConfirm(
  payload: unknown,
  typedCommand: string | undefined
): Omit<LaunchConfirm, 'sessionManagerId'> & { sessionManagerId?: string } | null {
  if (!payload || typeof payload !== 'object') return null;
  const p = payload as Record<string, unknown>;
  const executionId = typeof p.clientExecutionId === 'string' && p.clientExecutionId
    ? p.clientExecutionId
    : typeof p.executionId === 'string' && p.executionId ? p.executionId : null;
  if (!executionId) return null;
  if (p.reason !== 'after-failed-cd') return null;
  const cwd = typeof p.cwd === 'string' && p.cwd ? p.cwd : null;
  if (!cwd) return null;
  return {
    executionId,
    ...(typeof p.sessionId === 'string' && p.sessionId ? { sessionManagerId: p.sessionId } : {}),
    program: programOf(typedCommand),
    verb: typeof p.verb === 'string' && p.verb ? p.verb : 'cd',
    cwd
  };
}

/** The program a typed line starts: its first word, without a path, bounded for display. */
export function programOf(line: string | undefined): string {
  const m = /^(?:"([^"]+)"|'([^']+)'|(\S+))/.exec((line ?? '').trim());
  const unquoted = m ? m[1] ?? m[2] ?? m[3] : '';
  const cut = Math.max(unquoted.lastIndexOf('/'), unquoted.lastIndexOf('\\'));
  const name = (cut >= 0 ? unquoted.slice(cut + 1) : unquoted).slice(0, 40);
  return name || 'the program';
}

/**
 * Where something runs, as a launch's header and the bar's question say it: `in ~/work/core/agnt`, with the host
 * when it is not this computer (`in ~/src on buildhost`). The home is the SESSION's, so a remote path collapses on
 * its own host's rule; without one nothing is collapsed.
 */
export function whereWords(
  cwd: string,
  opts: { home?: string | null; platform?: string | null; host?: string | null } = {}
): string {
  const path = collapseHome(cwd, opts.home, isCaseInsensitivePlatform(opts.platform)) || cwd;
  return opts.host ? `in ${path} on ${opts.host}` : `in ${path}`;
}

/** The bar's question: "Last cd failed. Start claude in ~/work/core/agnt anyway?" */
export function launchConfirmText(
  confirm: Pick<LaunchConfirm, 'program' | 'verb' | 'cwd'>,
  opts: { home?: string | null; platform?: string | null; host?: string | null } = {}
): string {
  return `Last ${confirm.verb} failed. Start ${confirm.program} ${whereWords(confirm.cwd, opts)} anyway?`;
}

function createLaunchConfirmStore() {
  let bySession = $state<Record<string, LaunchConfirm>>({});

  return {
    /** The question open on a session's bar, if any. */
    of(sessionManagerId: string | null | undefined): LaunchConfirm | undefined {
      return sessionManagerId ? bySession[sessionManagerId] : undefined;
    },
    /** Opens a question; one it replaces (a second launch while the first was asked) is dropped. */
    open(confirm: LaunchConfirm): void {
      const previous = bySession[confirm.sessionManagerId];
      bySession = { ...bySession, [confirm.sessionManagerId]: confirm };
      flushSync();
      if (previous && previous.executionId !== confirm.executionId) previous.drop?.();
    },
    /** Whether a question is open for `executionId`. */
    has(executionId: string): boolean {
      return Object.values(bySession).some((c) => c.executionId === executionId);
    },
    /** Closes the question for `executionId`, wherever it is; returns it when one was open. */
    close(executionId: string): LaunchConfirm | undefined {
      const entry = Object.entries(bySession).find(([, c]) => c.executionId === executionId);
      if (!entry) return undefined;
      const { [entry[0]]: closed, ...rest } = bySession;
      bySession = rest;
      flushSync();
      return closed;
    },
    reset() {
      bySession = {};
    }
  };
}

export const launchConfirms = createLaunchConfirmStore();

/**
 * Runs `start` for a launch that is not a command line (`/claude`, `/acp`, `/x`, `/tile`), asking first when the
 * daemon says so (`sm:launch-check`, the same rule as `sm:exec:confirm`). The daemon is asked only while the session's
 * last verdict is a failed folder change: nothing else is ever asked about, so every other launch starts at once. A
 * host that cannot answer does not block the launch. `confirmed`: the line itself named the folder.
 */
export async function launchAsking(
  sessionManagerId: string | undefined, program: string, start: () => void, opts: { confirmed?: boolean } = {}
): Promise<void> {
  if (!sessionManagerId || sessionManagerStore.getSessionManager(sessionManagerId)?.lastFailure?.kind !== 'folder-change') {
    start();
    return;
  }
  const check = (launchConfirmed: boolean) => tryRequest<{ confirm?: unknown }>('sm:launch-check',
    { sessionManagerId, ...(launchConfirmed ? { launchConfirmed: true } : {}) }, { timeoutMs: 5_000 });
  const go = () => {
    sessionManagerStore.noteLaunched(sessionManagerId);
    start();
  };
  if (opts.confirmed) {
    void check(true);
    go();
    return;
  }
  const outcome = await check(false);
  const executionId = `launch-${crypto.randomUUID()}`;
  const asked = outcome.ok && outcome.value.confirm && typeof outcome.value.confirm === 'object'
    ? parseLaunchConfirm({ ...outcome.value.confirm, clientExecutionId: executionId }, program) : null;
  if (!asked) {
    go();
    return;
  }
  launchConfirms.open({ ...asked, sessionManagerId, start: () => { void check(true); go(); } });
}

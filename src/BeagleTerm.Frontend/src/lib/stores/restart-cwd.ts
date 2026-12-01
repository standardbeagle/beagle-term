/**
 * Where a lost terminal is started again when its record does not say.
 *
 * Records from before attachment rows carried `cwd` cannot be restarted where they ran, and a
 * restart somewhere else is a different project (`RESTART_NEEDS_CWD`). Two ways out, in order:
 *
 *  1. PROVEN: a `claude` whose argv names its conversation (`--resume <id>`, `attach <id>`) is
 *     looked up on its host — Claude Code keeps each conversation under
 *     `~/.claude/projects/<dir>/<id>.jsonl` and records the `cwd` on its lines. The daemon owns
 *     those files (`procinfo.claudeSessionCwd`, reached through `pty:recoverCwd`), so the answer is
 *     the host's own, never a guess. `--continue` and a bare `claude` name no conversation; they
 *     are not mapped.
 *  2. CHOSEN: otherwise the restart is refused with `chooseCwd`, and the marker asks the user,
 *     prefilled with the owner shell's current directory (else the host's home). The user's
 *     explicit answer comes back as a {@link RestartChoice}.
 *
 * An automated restart passes no choice, so without proof it is refused exactly as before.
 */

import {
  RESTART_NEEDS_CWD, claudeSessionIdIn,
  type RestartChoice, type RestartResult
} from '$lib/utils/process-resume';
import { tryRequest } from './rpc';
import { environmentStore } from './environment.svelte';

/**
 * What "Restart in…" is prefilled with: where the owner shell is now, else the host's home. A
 * suggestion only — shown, editable, and run only when the user confirms it.
 */
export function suggestRestartCwd(sessionManagerId?: string): string | undefined {
  const info = sessionManagerId ? environmentStore.getSessionInfo(sessionManagerId) : null;
  return info?.cwd || info?.home || undefined;
}

/** The host's answer for one claude conversation's directory, or null when it cannot prove one. */
export type ClaudeCwdLocator = (claudeSessionId: string, sessionManagerId?: string) => Promise<string | null>;

/** Silence budget: the host reads one small file per project directory. */
const LOCATE_TIMEOUT_MS = 10_000;

/** Asks the session's host where a claude conversation was started. Never throws. */
export async function locateClaudeSessionCwd(claudeSessionId: string, sessionManagerId?: string): Promise<string | null> {
  if (!sessionManagerId || !claudeSessionId) return null;
  const outcome = await tryRequest<{ cwd?: string | null }>(
    'pty:recoverCwd',
    { sessionManagerId, claudeSessionId },
    { timeoutMs: LOCATE_TIMEOUT_MS }
  );
  if (!outcome.ok) return null;
  const cwd = outcome.value.cwd;
  return typeof cwd === 'string' && cwd.length > 0 ? cwd : null;
}

export interface StartCwdDeps {
  /** Defaults to asking the host ({@link locateClaudeSessionCwd}). */
  locate?: ClaudeCwdLocator;
  /** What "Restart in…" is prefilled with: the owner shell's current directory, else home. */
  suggest?: (sessionManagerId?: string) => string | undefined;
}

export type StartCwd =
  | { ok: true; cwd: string; source: 'recorded' | 'chosen' | 'claude-session' }
  | { ok: false; refusal: Extract<RestartResult, { ok: false }> };

/** The refusal that asks the user, carrying the refusal text for a caller that cannot ask. */
export function chooseCwdRefusal(suggested: string | undefined): Extract<RestartResult, { ok: false }> {
  return { ok: false, message: RESTART_NEEDS_CWD, chooseCwd: suggested ? { suggested } : {} };
}

/**
 * Whether a restart of this record will have to ask: no directory recorded and nothing in its argv
 * the host could prove one from. The marker labels its button "Restart in…" for it.
 */
export function restartNeedsChoice(recordedCwd: string | null | undefined, argv: readonly string[]): boolean {
  return !recordedCwd && claudeSessionIdIn(argv) === null;
}

/**
 * The directory a restart runs in: recorded, else the user's explicit choice, else proven from the
 * conversation the argv names — or a refusal that asks. Synchronous whenever no host lookup is needed.
 */
export function startCwdFor(
  recordedCwd: string | null | undefined,
  argv: readonly string[],
  sessionManagerId: string | undefined,
  choice: RestartChoice | undefined,
  deps: StartCwdDeps = {}
): StartCwd | Promise<StartCwd> {
  if (recordedCwd) return { ok: true, cwd: recordedCwd, source: 'recorded' };
  const chosen = choice?.cwd?.trim();
  if (chosen) return { ok: true, cwd: chosen, source: 'chosen' };
  const refuse = (): StartCwd => ({ ok: false, refusal: chooseCwdRefusal(deps.suggest?.(sessionManagerId)) });
  const id = claudeSessionIdIn(argv);
  if (!id) return refuse();
  const locate = deps.locate ?? locateClaudeSessionCwd;
  return locate(id, sessionManagerId).then(
    (cwd): StartCwd => (cwd ? { ok: true, cwd, source: 'claude-session' } : refuse()),
    () => refuse()
  );
}

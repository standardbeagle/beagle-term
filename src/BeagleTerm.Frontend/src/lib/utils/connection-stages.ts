/**
 * The vocabulary of a connect's progress: what stage it is on, what already happened, and how
 * long each step took.
 *
 * Every transport already funnels its startup through named stage reports — `ssh:auth`,
 * `bootstrap:upload`, `wsl:probe`, `bridge:verify` — and those reach the frontend on
 * `connection:stateChanged` as `stage` + `stageMessage`. What was missing is memory: the store
 * kept only the LATEST line, so a connect that had been running for a minute could not say what
 * it had already done or how long it had spent doing it. A user watching a throbber cannot tell
 * a slow upload from a stuck handshake, and neither could a bug report.
 *
 * Pure, so the trail's collapse rules are testable without a WebSocket.
 */

import { count } from '$lib/utils/formats.svelte';

/** One stage of a connect, as it is being lived through or after it finished. */
export interface ConnectionStageEntry {
  /** Stage id from the transport, e.g. `bootstrap:upload`. */
  stage: string;
  /** The latest human-readable message for this stage. */
  message: string;
  /** Wall-clock ms when this stage was first reported. */
  startedAt: number;
  /** Wall-clock ms when the NEXT stage began; undefined while this stage is current. */
  endedAt?: number;
}

/**
 * Friendly label for a stage id. The id is `domain:step`, and the step alone is what the user
 * cares about — the domain is already obvious from the connection they clicked.
 *
 * Unknown ids degrade to a humanized form of the step rather than being dropped: a transport
 * that adds a stage tomorrow should show up in the trail without a change here.
 */
export function stageLabel(stage: string): string {
  const known: Record<string, string> = {
    'ssh:auth': 'Resolving keys',
    'ssh:connect': 'SSH handshake',
    'mosh:start': 'Starting mosh-server',
    'mosh:connect': 'Connecting over UDP',
    'wsl:start': 'Starting distro',
    'wsl:probe': 'Probing environment',
    'wsl:deploy': 'Deploying server',
    'wsl:bridge': 'Opening bridge',
    'wsl:restart': 'Restarting daemon',
    'bootstrap:probe': 'Probing environment',
    'bootstrap:upload': 'Uploading server',
    'bootstrap:deploy': 'Deploying server',
    'bootstrap:start': 'Starting server',
    'bridge:connect': 'Opening bridge',
    'bridge:restart': 'Restarting daemon',
    'bridge:verify': 'Verifying',
  };
  if (known[stage]) return known[stage];

  const step = stage.includes(':') ? stage.slice(stage.indexOf(':') + 1) : stage;
  if (!step) return stage;
  return step.charAt(0).toUpperCase() + step.slice(1).replace(/[-_]/g, ' ');
}

/**
 * Upload percentage carried in a `bootstrap:upload` message, or null.
 *
 * The transport reports progress as prose ("Uploading session server... 12MB / 30MB (40%)")
 * because that is what a one-line status needs; a progress BAR needs the number back out.
 * Parsed in one place so the banner and the picker cannot disagree about what counts as
 * upload progress.
 */
export function uploadPercent(stage: string | undefined, message: string | null | undefined): number | null {
  if (stage !== 'bootstrap:upload' || !message) return null;
  const match = /\((\d+)%\)/.exec(message);
  if (!match) return null;
  const pct = parseInt(match[1], 10);
  return Number.isFinite(pct) ? Math.min(100, Math.max(0, pct)) : null;
}

/**
 * Records a stage report against the existing trail, returning the new trail.
 *
 * Repeats of the CURRENT stage update its message in place rather than appending. This is not a
 * tidiness preference: `bootstrap:upload` reports once per chunk — a single 16s upload was
 * measured at 216 reports — so appending would bury the trail in one stage's own heartbeat. The
 * backend's PerfStageTimer collapses on the same rule, for the same reason.
 *
 * A genuine stage change closes the previous entry, which is what turns the trail into
 * durations instead of a list of names.
 */
export function appendStage(
  trail: readonly ConnectionStageEntry[],
  stage: string,
  message: string,
  now: number
): ConnectionStageEntry[] {
  const last = trail[trail.length - 1];

  if (last && last.stage === stage && last.endedAt === undefined) {
    const updated = trail.slice();
    updated[updated.length - 1] = { ...last, message };
    return updated;
  }

  const closed = last && last.endedAt === undefined
    ? [...trail.slice(0, -1), { ...last, endedAt: now }]
    : trail.slice();

  return [...closed, { stage, message, startedAt: now }];
}

/** Closes the trail's open stage — the connect finished, failed, or was cancelled. */
export function closeStages(
  trail: readonly ConnectionStageEntry[],
  now: number
): ConnectionStageEntry[] {
  const last = trail[trail.length - 1];
  if (!last || last.endedAt !== undefined) return trail.slice();
  return [...trail.slice(0, -1), { ...last, endedAt: now }];
}

/**
 * How long a stage took, or has been running. Rendered at one decimal below ten seconds and
 * whole seconds above: the difference between 0.3s and 0.4s matters when reading a handshake
 * breakdown, and the difference between 41s and 41.4s does not.
 */
export function formatStageDuration(entry: ConnectionStageEntry, now: number): string {
  const ms = Math.max(0, (entry.endedAt ?? now) - entry.startedAt);
  if (ms < 10_000) return `${count(ms / 1000, 1)}s`;
  return `${Math.round(ms / 1000)}s`;
}

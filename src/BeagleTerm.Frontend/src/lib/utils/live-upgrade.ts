/**
 * An automatic live upgrade of a host's session server, as its connection badge shows it.
 *
 * The product rule: an upgrade that cuts nothing off just happens, with a status indicator and no message. The backend
 * decides (the daemon's preview, `LiveUpgradePolicy`) and reports progress as `connection:liveUpgrade`; this is the pure
 * half — what each report does to a host's status, and the words of the badge. No toast, no notice, no inbox entry: a
 * failure's words travel its own error path (the older-server notice, the question), so here it only ends the status.
 */

/**
 * `pending`: the upgrade waits for agent chats to finish their turns (the daemon's verdict, `LiveUpgradePolicy.Defers`);
 * the badge says so and offers "Upgrade now". `waitingForSave`: the server could not save something (`detail`), and the
 * upgrade is tried again by itself once it can; nothing to press. `upgrading` / `upgraded`: it is running / done.
 */
export type LiveUpgradePhase = 'pending' | 'waitingForSave' | 'upgrading' | 'upgraded';

export interface LiveUpgradeStatus {
  phase: LiveUpgradePhase;
  /** While it waits: the host it is for (what "Upgrade now" names) and what it waits for ("waiting for 1 chat"). */
  connectionKey?: string;
  detail?: string;
  /** The build the server ran before, when known (a version or a payload hash). */
  fromVersion?: string;
  /** The build it runs now / is being upgraded to. */
  toVersion?: string;
  /** When the phase began (ms since epoch). */
  since: number;
}

/** How long "upgraded" stays on the badge before it settles back to the plain host tag. */
export const UPGRADED_SETTLE_MS = 6_000;

/**
 * An "upgrading" that never hears back is dropped after this long, so a lost report never leaves a badge spinning. Long:
 * a cold deploy to a slow host takes minutes.
 */
export const UPGRADING_CAP_MS = 5 * 60_000;

/**
 * A "pending" that never hears back is dropped after this long. The daemon asks after 30 minutes
 * (`LiveUpgradePolicy.DeferAskAfter`), which ends the pending status with an answer either way. "waitingForSave" is
 * reported again every minute while it lasts, so this ends it only when the backend is gone.
 */
export const PENDING_CAP_MS = 35 * 60_000;

function str(v: unknown): string | undefined {
  return typeof v === 'string' && v !== '' ? v : undefined;
}

/**
 * The status a `connection:liveUpgrade` report leaves for its host. `null`: nothing to show (a failure, or an unknown
 * phase). `undefined`: the payload is not one (no key), and nothing changes.
 */
export function applyLiveUpgrade(
  raw: unknown,
  now: number
): { key: string; status: LiveUpgradeStatus | null } | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const p = raw as Record<string, unknown>;
  const key = str(p.connectionKey);
  if (!key) return undefined;
  const fromVersion = str(p.fromVersion);
  const toVersion = str(p.toVersion);
  if (p.phase === 'pending' || p.phase === 'waitingForSave') {
    const detail = str(p.detail);
    return {
      key,
      status: {
        phase: p.phase,
        connectionKey: key,
        ...(detail ? { detail } : {}),
        ...(fromVersion ? { fromVersion } : {}),
        ...(toVersion ? { toVersion } : {}),
        since: now
      }
    };
  }
  if (p.phase === 'upgrading' || p.phase === 'upgraded') {
    return {
      key,
      status: {
        phase: p.phase,
        ...(fromVersion ? { fromVersion } : {}),
        ...(toVersion ? { toVersion } : {}),
        since: now
      }
    };
  }
  // 'failed' (or anything else): the badge goes back to the host's own state; the error path says why.
  return { key, status: null };
}

function isWaiting(status: LiveUpgradeStatus): boolean {
  return status.phase === 'pending' || status.phase === 'waitingForSave';
}

/** The status still worth showing at `now`, or null once it has settled (or an upgrade never reported back). */
export function visibleUpgrade(status: LiveUpgradeStatus | null | undefined, now: number): LiveUpgradeStatus | null {
  if (!status) return null;
  const age = now - status.since;
  if (status.phase === 'upgraded') return age < UPGRADED_SETTLE_MS ? status : null;
  if (isWaiting(status)) return age < PENDING_CAP_MS ? status : null;
  return age < UPGRADING_CAP_MS ? status : null;
}

/** A build as a person reads it: a long hash cut to 8 characters, a version kept whole (up to the commit suffix). */
export function shortBuild(v: string | undefined): string {
  if (!v) return 'unknown';
  if (/^[0-9a-f]{12,}$/i.test(v)) return v.slice(0, 8);
  const plus = v.indexOf('+');
  if (plus > 0) return `${v.slice(0, plus)}+${v.slice(plus + 1, plus + 9)}`;
  return v;
}

/** The badge's word: "upgrade pending" / "upgrade waiting" / "upgrading" / "upgraded". */
export function upgradeLabel(status: LiveUpgradeStatus): string {
  if (status.phase === 'waitingForSave') return 'upgrade waiting';
  return status.phase === 'pending' ? 'upgrade pending' : status.phase === 'upgrading' ? 'upgrading' : 'upgraded';
}

/** How long a settle timer for this status should wait before re-reading the clock. */
export function settleAfterMs(status: LiveUpgradeStatus): number {
  return status.phase === 'upgraded' ? UPGRADED_SETTLE_MS : isWaiting(status) ? PENDING_CAP_MS : UPGRADING_CAP_MS;
}

/** The badge's tooltip line: what is happening and the version change. */
export function upgradeTooltip(status: LiveUpgradeStatus): string {
  const change = `${shortBuild(status.fromVersion)} → ${shortBuild(status.toVersion)}`;
  if (status.phase === 'pending') {
    return `Upgrade pending (${change}): ${status.detail ?? 'waiting for agent chats'} to finish their turn. ` +
      'It runs when they do; Upgrade now cuts them off and they resume.';
  }
  if (status.phase === 'waitingForSave') {
    return `Upgrade waiting (${change}): ${status.detail ?? 'something could not be saved'}. ` +
      'It runs by itself once that is saved; everything keeps running on the older session server until then.';
  }
  return status.phase === 'upgrading'
    ? `Upgrading the session server live (${change}); everything keeps running`
    : `Session server upgraded live (${change}); nothing was interrupted`;
}

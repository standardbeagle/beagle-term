/**
 * A host that keeps an early build of the session server for now (`connection:earlyBuildAttached`): what its tag says. A
 * status only: the host is well, it just runs a build of its own until the mark on it ends.
 */
import { dayTime } from './formats.svelte';
import { shortBuild } from './live-upgrade';

export interface EarlyBuild {
  /** The version hash of the build the host runs. */
  build: string;
  /** When its mark ends (ms since epoch); after that, the next connect puts this app's build back. */
  until: number;
}

/** The host and its early build, or undefined when the payload is not such a report. */
export function readEarlyBuild(raw: unknown): { key: string; early: EarlyBuild } | undefined {
  if (!raw || typeof raw !== 'object') return undefined;
  const { connectionKey: key, build, until } = raw as Record<string, unknown>;
  if (typeof key !== 'string' || !key || typeof build !== 'string' || !build) return undefined;
  if (typeof until !== 'number' || !Number.isFinite(until)) return undefined;
  return { key, early: { build, until } };
}

export const EARLY_BUILD_LABEL = 'early build';

export function earlyBuildTooltip(early: EarlyBuild, now = Date.now()): string {
  return `Runs an early build of the session server (${shortBuild(early.build)}), kept until ${dayTime(early.until, now)}`;
}

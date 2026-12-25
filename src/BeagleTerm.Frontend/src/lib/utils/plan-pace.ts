/**
 * How soon to ask again while a host is still reading its projects, pure. A later ask knows more, so the first ones come
 * quickly; where the number does not go down they come further and further apart, until the usual poll is all there is.
 */
import type { OverviewResult, PlanHost } from '$lib/types/project-plan';

/** `lowest`: the fewest each host still had to read. `waitMs`: how long to wait before the next ask; 0: nothing is being read. */
export interface Pace { lowest: Readonly<Record<string, number>>; waitMs: number }
export const CALM: Pace = { lowest: {}, waitMs: 0 };

/**
 * After an answer: `firstMs` when a host has fewer to read than it ever had, else twice the wait before, `mostMs` at most.
 * A number that only goes up and down is no progress.
 */
export function nextPace(prior: Pace, reading: Record<string, number>, firstMs: number, mostMs: number): Pace {
  const hosts = Object.entries(reading);
  if (hosts.length === 0) return CALM;
  const before = (host: string) => prior.lowest[host] ?? Infinity;
  return {
    lowest: Object.fromEntries(hosts.map(([host, n]) => [host, Math.min(n, before(host))])),
    waitMs: hosts.some(([host, n]) => n < before(host)) ? firstMs : Math.min(prior.waitMs * 2, mostMs)
  };
}

/**
 * How many projects each host is reading, of the hosts worth asking again soon. One that does not answer is not, and one that GitHub
 * or its own allowance holds back knows no more in a few seconds. A daemon that started anew counts from the start.
 */
export function readingOf(hosts: PlanHost<OverviewResult>[]): Record<string, number> {
  return Object.fromEntries(hosts.flatMap((h) => (h.error === null && h.result && h.result.reading > 0 && !h.result.projects.some((p) => p.github.state === 'rate-limited')
    ? [[`${h.hostKey} ${h.result.daemonInstanceId}`, h.result.reading]] : [])));
}

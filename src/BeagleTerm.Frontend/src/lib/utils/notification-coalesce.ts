/**
 * Coalescing a burst of same-kind notifications into one entry that names what it covers.
 *
 * An upgrade lands on every host at once: each host reconnects, each daemon restarts, each pane it
 * held is interrupted, and every one of those used to raise its own toast — or, grouped by key,
 * one toast that kept the LAST host's sentence and a bare count, so "Reconnected to buildhost3" stood
 * for five hosts it did not name. A coalesced entry instead keeps a member per thing (a host, by
 * its connection key) and lets the raiser say the whole burst in one sentence ("Reconnected to
 * buildhost2, buildhost3 and WSL Ubuntu"), updated in place as members arrive.
 *
 * Pure: the notification store (`notifications.svelte.ts`) owns the toasts and the drawer and calls
 * these. Members are never dropped — a failure that needs its own action stays listed under the
 * merged entry (`failed`), so merging can only ever add detail, never hide an item.
 */
import type { FrontendNotification, NotificationDemand, NotificationMember } from '$lib/types';

/**
 * How long after the LAST member a group stays open for the next one.
 *
 * 2.5s is the store's long-standing group window, kept, but now measured from the latest arrival
 * rather than the first: an upgrade's hosts do not report together — each reconnect waits on its
 * own probe and deploy, so they land a second or two apart over several seconds — and a window
 * anchored at the first one split a five-host upgrade into two or three toasts. Two things the
 * user did separately are still seconds apart with nothing in between, and stay separate.
 */
export const COALESCE_WINDOW_MS = 2500;

/**
 * However steadily members keep arriving, a group closes this long after it opened, so a trickle
 * (a flapping host) cannot fold an hour of events into one entry nobody re-reads.
 */
export const COALESCE_CAP_MS = 20_000;

/**
 * One thing a coalesced notification stands for (the wire type, `NotificationMember`):
 * - `id` — what makes two reports the same thing (a connection key); same id merges in place;
 * - `label` — how to name it to a person ("buildhost2", "WSL Ubuntu");
 * - `detail` — its own sentence for the expanded list; the latest report's wins;
 * - `count` — how many events it stands for (six panes on one host); summed on merge;
 * - `failed` — needs its own action; sticky, a later success for the same id does not clear it;
 * - `origin` — where its own "Go to" leads; the first one reported is kept.
 */
export type CoalesceMember = NotificationMember;

/** The whole burst, said once. Called with every member so far, oldest first. */
export type CoalesceSummary = (members: readonly CoalesceMember[]) => { title: string; message: string };

/** A group's clock: when it opened and when its last member arrived. */
export interface CoalesceClock {
  openedAt: number;
  lastAt: number;
}

/** Whether a member arriving at `now` joins this group rather than starting a new one. */
export function joinsGroup(clock: CoalesceClock, now: number): boolean {
  return now - clock.lastAt < COALESCE_WINDOW_MS && now - clock.openedAt < COALESCE_CAP_MS;
}

/** Adds a member, merging into the one with the same id in place (its position is kept). */
export function mergeMember(members: readonly CoalesceMember[], next: CoalesceMember): CoalesceMember[] {
  const at = members.findIndex((m) => m.id === next.id);
  if (at < 0) return [...members, { ...next, count: next.count ?? 1 }];
  const prev = members[at];
  const merged: CoalesceMember = {
    id: prev.id,
    label: next.label || prev.label,
    detail: next.detail ?? prev.detail,
    count: (prev.count ?? 1) + (next.count ?? 1),
    failed: prev.failed || next.failed || undefined,
    origin: prev.origin ?? next.origin
  };
  if (!merged.failed) delete merged.failed;
  if (!merged.origin) delete merged.origin;
  if (merged.detail === undefined) delete merged.detail;
  return members.map((m, i) => (i === at ? merged : m));
}

/** Total events the members stand for. */
export function memberCount(members: readonly CoalesceMember[]): number {
  return members.reduce((n, m) => n + (m.count ?? 1), 0);
}

/** "buildhost2", "buildhost2 and buildhost3", "buildhost2, buildhost3 and WSL", "buildhost2, buildhost3, WSL and 2 more". */
export function nameList(labels: readonly string[], max = 3): string {
  const unique = [...new Set(labels)];
  if (unique.length <= 1) return unique[0] ?? '';
  if (unique.length <= max) return `${unique.slice(0, -1).join(', ')} and ${unique[unique.length - 1]}`;
  return `${unique.slice(0, max).join(', ')} and ${unique.length - max} more`;
}

/** "1 host" / "3 hosts". */
export function plural(n: number, one: string, many = `${one}s`): string {
  return `${n} ${n === 1 ? one : many}`;
}

const SEVERITY_RANK: Record<FrontendNotification['severity'], number> = {
  info: 0,
  success: 1,
  warning: 2,
  inputRequired: 3,
  error: 4
};

/** The worse of two severities: a merged entry is as bad as its worst member. */
export function worseSeverity(
  a: FrontendNotification['severity'],
  b: FrontendNotification['severity']
): FrontendNotification['severity'] {
  return (SEVERITY_RANK[b] ?? 0) > (SEVERITY_RANK[a] ?? 0) ? b : a;
}

const DEMAND_RANK: Record<NotificationDemand, number> = { Ambient: 0, Outcome: 1, Decide: 2, Blocked: 3 };

/** The stronger of two demands: one member that needs a decision keeps the whole entry up. */
export function strongerDemand(a: NotificationDemand, b: NotificationDemand): NotificationDemand {
  return DEMAND_RANK[b] > DEMAND_RANK[a] ? b : a;
}

/** Without a summary of its own, a burst keeps its raiser's title and names its members. */
export function defaultSummary(title: string, message: string): CoalesceSummary {
  return (members) => {
    if (members.length <= 1 && memberCount(members) <= 1) return { title, message };
    return { title, message: nameList(members.map((m) => m.label)) };
  };
}

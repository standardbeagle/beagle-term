/** The words of the one needs-you count (Decision 6): `1 needs you`, `2 need you`, and a line per question. */
export function needsYouCountText(n: number): string {
  return `${n} need${n === 1 ? 's' : ''} you`;
}

/** `desktop › asker: first 60 characters of what it asks · 12m` — one line of the count's tooltip. */
export function needsYouLine(q: { title: string; asker: string | null; where: string | null; since: number }, now: number): string {
  const who = [q.where, q.asker].filter(Boolean).join(' › ');
  const text = q.title.length > 60 ? `${q.title.slice(0, 59)}…` : q.title;
  const m = Math.max(0, Math.floor((now - q.since) / 60_000));
  const age = m < 1 ? 'now' : m < 60 ? `${m}m` : `${Math.floor(m / 60)}h`;
  return `${who ? `${who}: ` : ''}${text} · ${age}`;
}

/** Where a question's tile is, as the rail opens it; the subset of `ActivateRef` a question can name. */
export type NeedsYouRef = import('./rail-nodes').ActivateRef;

/** The pane a daemon process shows in, as the rail opens it: its block too, where the pane is a console of several. */
export function processRef(pane: { desktopId: string; processId: string; executionId?: string }): NeedsYouRef {
  return {
    to: 'process', desktopId: pane.desktopId, processId: pane.processId,
    ...(pane.executionId ? { executionId: pane.executionId } : {})
  };
}

/** The question facts {@link needsYouTarget} reads; `QuestionItem` satisfies it. */
export type NeedsYouItem =
  | { kind: 'post'; key: string; since: number; post: { from: { processId?: string | null } } }
  | { kind: 'surface'; key: string; since: number; surface: { ownerProcessId: string } }
  | { kind: 'request' | 'thread'; key: string; since: number; entry: { act?: unknown; open?: unknown; item?: unknown } }
  | { kind: 'listed'; key: string; since: number; item: { owner: { processId: string } | null; noticeId?: string | null; surfaceId?: string | null } };

/**
 * The tile a question is asked on (Decision 6: the count's click goes there), or null when it is asked by no tile on an
 * open desktop (a credential question, a post from a terminal not shown here) — that one opens in the panel, with no terminal beside it.
 * `locate` is the window's map from a daemon process id to the pane that shows it.
 */
export function needsYouTarget(
  q: NeedsYouItem,
  locate: (daemonProcessId: string) => { desktopId: string; processId: string; executionId?: string } | undefined
): NeedsYouRef | null {
  const at = (id: string | null | undefined): NeedsYouRef | null => {
    const pane = id ? locate(id) : undefined;
    return pane ? processRef(pane) : null;
  };
  if (q.kind === 'post') return at(q.post.from.processId);
  if (q.kind === 'surface') return at(q.surface.ownerProcessId);
  if (q.kind === 'listed') return at(q.item.owner?.processId);
  if (q.kind === 'request') return null;
  const act = (q.entry.act ?? q.entry.open) as { act?: string; ref?: NeedsYouRef | null } | undefined;
  if (!act || !act.ref) return null;
  return act.act === 'open' || act.act === 'go-terminal' || act.act === 'answer-in-chat' || act.act === 'open-review' ? act.ref : null;
}

/** Whether `q` is a terminal's own row (it waits, or ended its turn on a question) and the terminal is `daemonProcessId`. */
export function isRowOf(
  q: NeedsYouItem,
  daemonProcessId: string,
  locate: (daemonProcessId: string) => { desktopId: string; processId: string; executionId?: string } | undefined
): boolean {
  if (q.kind === 'listed') return !q.item.noticeId && !q.item.surfaceId && q.item.owner?.processId === daemonProcessId;
  if (q.kind !== 'thread') return false;
  const named = (q.entry.item as { daemonProcessId?: string } | undefined)?.daemonProcessId;
  if (named) return named === daemonProcessId;
  const at = needsYouTarget(q, locate);
  const pane = locate(daemonProcessId);
  return at?.to === 'process' && !!pane && at.desktopId === pane.desktopId && at.processId === pane.processId
    && (!at.executionId || !pane.executionId || at.executionId === pane.executionId);
}

/**
 * The next question the count's click goes to (Decision 6): the oldest first, then each click the next oldest after
 * the one it went to last, wrapping. A question that has gone since is simply not in the list, so the round goes on
 * from where it stood by age.
 */
export function nextNeedsYou<T extends { key: string; since: number }>(items: readonly T[], lastKey: string | null, lastSince: number | null): T | null {
  if (items.length === 0) return null;
  const ordered = [...items].sort((a, b) => a.since - b.since || (a.key < b.key ? -1 : a.key > b.key ? 1 : 0));
  if (lastKey === null) return ordered[0];
  const at = ordered.findIndex((q) => q.key === lastKey);
  if (at >= 0) return ordered[(at + 1) % ordered.length];
  // The last one was answered: the next is the first younger than it, else the oldest.
  return ordered.find((q) => lastSince !== null && (q.since > lastSince || (q.since === lastSince && q.key > lastKey))) ?? ordered[0];
}

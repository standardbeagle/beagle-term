/**
 * Shutting down desktops, asked the way the user is asked everywhere they can do it — an open tab's
 * menu, a host's list, Closed here, or a whole group at once — so no two places word or sequence it
 * differently.
 *
 * The question is made of facts read fresh from the desktop's owner (`desktop:shutdownPreview`), never
 * of the window's last listing: a listing that is minutes old says "nothing running" about a desktop
 * that has since gained a terminal. What was shown goes back with the request (`seen`), and the backend
 * keeps a desktop that holds more than that.
 *
 * **A host that cannot be reached is named, with what is on it, in the question that offers the way out**:
 * Forget it anyway, or Keep. When the window already knows the host is down that is the first and only
 * question; otherwise it is asked once the connect has failed. Forgetting covers only the records the
 * question named (everything else is still ended), is never the default, and is never offered for several
 * desktops at once.
 */

export interface WorkHost {
  key: string;
  label: string;
}

/** One terminal or agent chat a desktop records, and where it runs (null: the record does not say). */
export interface WorkRecord {
  id: string;
  kind: 'terminal' | 'chat';
  host: WorkHost | null;
}

export interface ShutdownPreview {
  /** False: the desktop's owner answered, and has no such desktop. */
  known: boolean;
  detached: boolean;
  work: WorkRecord[];
  /** Open file editors: not work, but their unsaved text goes with the desktop. */
  editors: number;
}

export interface ShutdownFailure extends WorkRecord {
  /** No connection to the host could be made. */
  unreachable: boolean;
}

export type ShutdownResult =
  | { ok: true }
  | { ok: false; code: string; message: string; failures: ShutdownFailure[] };

export interface ShutdownOptions {
  /** The host the window listed the desktop from (a URI), for a backend that has not met it. */
  host?: string;
  /** The records the user agreed to leave behind. */
  forget?: string[];
  /** The records the user was shown. */
  seen?: string[];
  /** Forget the rows and stop nothing: the test reset's. */
  force?: boolean;
}

export interface ShutdownTarget {
  id: string;
  name: string;
}

/** One question: what it ends, and the two answers. */
export interface ShutdownQuestion {
  title: string;
  /** What happens, one sentence each. */
  lines: string[];
  /** The desktops of a group, each with what it would end. */
  desktops?: { id: string; name: string; detail: string }[];
  /** The terminals and chats that end, each by name and by what it is doing; absent when none has a name. */
  work?: { id: string; name: string; detail: string }[];
  confirmLabel: string;
  /** The answer abandons work that cannot be ended: Keep holds the focus. */
  forgets?: boolean;
}

export type ShutdownPhase =
  | { phase: 'checking' }
  | { phase: 'stopping' }
  /** It is still there; `message` says why. `quiet`: the user's own Keep, which needs no toast. */
  | { phase: 'kept'; message: string; quiet?: boolean }
  | { phase: 'done' };

export interface ShutdownActs {
  preview(target: ShutdownTarget): Promise<{ ok: true; value: ShutdownPreview } | { ok: false; code: string; message: string }>;
  shutdown(id: string, options: ShutdownOptions): Promise<ShutdownResult>;
  ask(question: ShutdownQuestion): Promise<boolean>;
  /** The window already knows this host cannot be reached. */
  isDown(hostKey: string): boolean;
  hostLabel(host: WorkHost): string;
  /** What the window calls a record and says it is doing; null when it knows no name for it. */
  describe(record: WorkRecord): { name: string; detail: string } | null;
  /** The other host the desktop lives on; null for this computer's (or when the window does not know). */
  ownerLabel(id: string): string | null;
  report(target: ShutdownTarget, phase: ShutdownPhase | null): void;
}

const many = (n: number, one: string) => `${n} ${one}${n === 1 ? '' : 's'}`;

/** "2 terminals and 1 agent chat"; null for none. */
export function workWords(work: readonly { kind: WorkRecord['kind'] }[]): string | null {
  const chats = work.filter((w) => w.kind === 'chat').length;
  const parts = [
    work.length > chats ? many(work.length - chats, 'terminal') : null,
    chats > 0 ? many(chats, 'agent chat') : null
  ].filter((p): p is string => p !== null);
  return parts.length > 0 ? parts.join(' and ') : null;
}

/** "beagle-x can't be reached, so 1 terminal there can't be stopped." — one sentence per host. */
export function unreachableLines(records: readonly WorkRecord[], label: (h: WorkHost) => string): string[] {
  const byHost = new Map<string, WorkRecord[]>();
  for (const r of records) {
    if (r.host) byHost.set(r.host.key, [...(byHost.get(r.host.key) ?? []), r]);
  }
  return [...byHost.values()].map((rs) =>
    `${label(rs[0].host!)} can't be reached, so ${workWords(rs)} there can't be stopped.`);
}

/** The work a question ends, by name; undefined when nothing on it has one, so the count alone says as much. */
function workRows(work: readonly WorkRecord[], acts: ShutdownActs): ShutdownQuestion['work'] {
  const known = work.map((record) => ({ record, said: acts.describe(record) }));
  if (!known.some((k) => k.said)) return undefined;
  return known.map(({ record, said }) => ({
    id: record.id,
    name: said?.name ?? (record.kind === 'chat' ? 'Agent chat' : 'Terminal'),
    detail: said?.detail ?? (record.host ? `on ${acts.hostLabel(record.host)}` : '')
  }));
}

/** One sentence, ended. */
const sentence = (text: string) => (/[.!?]$/.test(text) ? text : `${text}.`);

/**
 * Why a shutdown (or the look before it) kept the desktop, for a person. The backend's own message is
 * fixed text; a host is named here.
 */
export function failureLines(
  target: ShutdownTarget,
  result: { code: string; message: string; failures?: ShutdownFailure[] },
  acts: Pick<ShutdownActs, 'hostLabel' | 'ownerLabel'>
): string[] {
  const label = acts.hostLabel;
  const owner = acts.ownerLabel(target.id);
  if (result.code === 'owner-unreachable' && owner) return [`${owner} can't be reached, so “${target.name}” can't be shut down now.`];
  if (result.code !== 'work-running' || !result.failures?.length) return [sentence(result.message)];
  const down = result.failures.filter((f) => f.unreachable && f.host);
  const rest = result.failures.filter((f) => !(f.unreachable && f.host));
  const lines = unreachableLines(down, label);
  const restByHost = new Map<string, ShutdownFailure[]>();
  for (const f of rest) {
    const where = f.host ? ` on ${label(f.host)}` : '';
    restByHost.set(where, [...(restByHost.get(where) ?? []), f]);
  }
  for (const [where, fs] of restByHost) lines.push(`${workWords(fs)}${where} could not be stopped.`);
  return lines;
}

const FORGET_COST = 'Forgetting removes the record only. Anything still running there keeps running, with nothing pointing at it.';

/** The records the window already knows cannot be ended. */
function outOfReach(preview: ShutdownPreview, acts: ShutdownActs): WorkRecord[] {
  return preview.work.filter((w) => w.host !== null && acts.isDown(w.host.key));
}

/**
 * Shuts one desktop down, asking first when that ends anything. Resolves true when it is gone.
 * A desktop with nothing on it goes without a question.
 */
export async function confirmShutdownDesktop(target: ShutdownTarget, acts: ShutdownActs): Promise<boolean> {
  const kept = (message: string, quiet = false) => {
    acts.report(target, { phase: 'kept', message, ...(quiet ? { quiet } : {}) });
    return false;
  };
  acts.report(target, { phase: 'checking' });
  const looked = await acts.preview(target);
  if (!looked.ok) return kept(failureLines(target, looked, acts).join(' '));
  const preview = looked.value;

  const lost = outOfReach(preview, acts);
  const ending = preview.work.filter((w) => !lost.includes(w));
  const ends = workWords(ending);
  const work = workRows(ending, acts);
  let forget = lost.map((w) => w.id);
  const unreachable = unreachableLines(lost, acts.hostLabel);

  if (preview.work.length > 0 || preview.editors > 0) {
    const lines: string[] = [];
    if (ends) lines.push(`This ends ${ends}. It cannot be undone.`);
    if (preview.editors > 0) lines.push(`${many(preview.editors, 'file editor')} on it ${preview.editors === 1 ? 'closes' : 'close'}; unsaved changes are lost.`);
    const ok = await acts.ask({
      title: `Shut down “${target.name}”?`,
      lines: [...lines, ...unreachable, ...(lost.length > 0 ? [FORGET_COST] : [])],
      ...(work ? { work } : {}),
      confirmLabel: lost.length > 0 ? 'Forget it anyway' : 'Shut down',
      ...(lost.length > 0 ? { forgets: true } : {})
    });
    if (!ok) {
      if (unreachable.length > 0) return kept(unreachable.join(' '), true);
      acts.report(target, null);
      return false;
    }
  }

  const seen = preview.work.map((w) => w.id);
  for (;;) {
    acts.report(target, { phase: 'stopping' });
    const result = await acts.shutdown(target.id, { seen, ...(forget.length > 0 ? { forget } : {}) });
    if (result.ok) {
      acts.report(target, { phase: 'done' });
      return true;
    }
    const why = failureLines(target, result, acts);
    const fresh = result.failures.filter((f) => !forget.includes(f.id));
    // Only records that could not be ended can be forgotten; every other refusal is simply the reason.
    if (result.code !== 'work-running' || fresh.length === 0) return kept(why.join(' '));
    const ok = await acts.ask({
      title: `“${target.name}” was not shut down`,
      lines: [...why, FORGET_COST],
      confirmLabel: 'Forget it anyway',
      forgets: true
    });
    if (!ok) return kept(why.join(' '), true);
    forget = [...forget, ...fresh.map((f) => f.id)];
  }
}

export interface ClearOutResult {
  shutDown: string[];
  kept: { name: string; why: string }[];
  /** The user said no. */
  declined?: boolean;
}

/**
 * Shuts several closed desktops down with one question. Each is tried whatever the others do, and the
 * result says which were kept and why. One that is open somewhere and holds work is never among them,
 * whatever the caller's listing said; one with work on a host that is down is kept and named, because
 * forgetting work is asked about one desktop at a time.
 */
export async function clearOutDesktops(targets: readonly ShutdownTarget[], acts: ShutdownActs): Promise<ClearOutResult> {
  const kept: ClearOutResult['kept'] = [];
  const keep = (t: ShutdownTarget, why: string) => {
    kept.push({ name: t.name, why });
    acts.report(t, { phase: 'kept', message: why, quiet: true });
  };

  for (const t of targets) acts.report(t, { phase: 'checking' });
  const looked = await Promise.all(targets.map(async (t) => ({ t, seen: await acts.preview(t) })));
  const go: { t: ShutdownTarget; preview: ShutdownPreview }[] = [];
  for (const { t, seen } of looked) {
    if (!seen.ok) { keep(t, failureLines(t, seen, acts).join(' ')); continue; }
    const preview = seen.value;
    if (preview.known && !preview.detached && (preview.work.length > 0 || preview.editors > 0)) {
      keep(t, 'It is open in a window and is not empty.');
      continue;
    }
    const lost = unreachableLines(outOfReach(preview, acts), acts.hostLabel);
    if (lost.length > 0) keep(t, lost.join(' '));
    else go.push({ t, preview });
  }
  if (go.length === 0) return { shutDown: [], kept };

  const editors = go.reduce((n, g) => n + g.preview.editors, 0);
  const ok = await acts.ask({
    title: `Shut down ${many(go.length, 'desktop')}?`,
    lines: [
      'This ends everything still running on them. It cannot be undone.',
      ...(editors > 0 ? [`${many(editors, 'file editor')} on them ${editors === 1 ? 'closes' : 'close'}; unsaved changes are lost.`] : []),
      ...kept.map((k) => `“${k.name}” is kept. ${k.why}`)
    ],
    desktops: go.map(({ t, preview }) => ({ id: t.id, name: t.name, detail: workWords(preview.work) ?? 'nothing running' })),
    confirmLabel: `Shut down ${many(go.length, 'desktop')}`
  });
  if (!ok) {
    for (const { t } of go) acts.report(t, null);
    return { shutDown: [], kept, declined: true };
  }

  const gone = new Set<string>();
  await Promise.all(go.map(async ({ t, preview }) => {
    acts.report(t, { phase: 'stopping' });
    const result = await acts.shutdown(t.id, { seen: preview.work.map((w) => w.id) });
    if (result.ok) {
      gone.add(t.id);
      acts.report(t, { phase: 'done' });
    } else {
      keep(t, failureLines(t, result, acts).join(' '));
    }
  }));
  return { shutDown: go.filter((g) => gone.has(g.t.id)).map((g) => g.t.name), kept };
}

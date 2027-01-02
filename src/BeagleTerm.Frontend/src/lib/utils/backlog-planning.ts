/**
 * What a host says of an item's plan: whether it is ready to run, why not, and what the plan covers (the daemon's
 * `planning`, docs/design/backlog/READY.md). Reading only: the daemon decides every word of it.
 */

/** Why an item is not ready; the text is the daemon's sentence. A code this build does not know is kept as it is. */
export interface NotReadyWhy {
  code: string;
  /** The item it waits for, or whose files it shares. */
  itemId: string | null;
  about: string | null;
  text: string;
}

export interface ItemPlan {
  summary: string;
  touches: string[];
  /** More than `touches` holds where the list was cut for the wire. */
  touchesTotal: number;
  /** The plan says so: the work leaves every file of the repository as it is. */
  changesNothing: boolean;
  reliesOn: string[];
  reliesOnTotal: number;
  changedSince: string[];
  changedSinceTotal: number;
  /** Null: the project has no git history to check against. */
  commit: string | null;
  checkedAt: number | null;
  testedBy: string | null;
  needs: { cores: number | null; memMb: number | null; kind: string | null } | null;
  /** s, m, l or xl; null where the plan does not say. */
  size: string | null;
  /** What is refactored before the work; without `serves`, `what` says why nothing is. */
  refactorFirst: { what: string; serves: string[] } | null;
  dependsOn: string[];
  questions: string[];
  writtenBy: string | null;
  writtenAt: number | null;
}

export interface PlanUsage {
  tries: number;
  seconds: number;
  inputTokens: number;
  cachedTokens: number;
  outputTokens: number;
  /** What it costs at list prices; null where the model has none. */
  listCostUsd: number | null;
}

export interface ItemPlanning {
  /** Named with every act on the plan, so that it is not made on another one than was seen. */
  revision: number;
  /** An agent is writing its plan. */
  now: boolean;
  /** Since when, epoch ms. */
  since: number | null;
  /** The user asked for a plan, ahead of the others. */
  asked: boolean;
  /** The user answered every question of this plan. */
  answered: boolean;
  /** Its plan's questions wait for the user, in the post that names the item (`planRoundOf`). */
  asks: boolean;
  /** Why the last try gave none. */
  problem: string | null;
  /** The put-back item this one waits behind, or how many wait behind it when it is one, in the daemon's words; `why` says it too. */
  waitsBehind: string | null;
  /** It starts as soon as there is a place. */
  startAsked: boolean;
  /** Null once nothing keeps it from being ready. */
  why: NotReadyWhy | null;
  plan: ItemPlan | null;
  answers: { question: string; answer: string }[];
  used: PlanUsage | null;
  /** `waiting`: the agent is done, and its work is not on main yet. */
  landing: string | null;
  /** Its plan says that it changes nothing, and nothing it changed was seen: it holds nobody's files. An older daemon does not say it. */
  changesNoFile: boolean;
  /** Its agent has ended or stopped: the user may say that its work is on main, or was given up. */
  maySettle: boolean;
}

/** What a host does about plans as a whole. */
export interface BacklogPlans {
  onItsOwn: boolean;
  /** There is an agent on the host that can write them. */
  writer: boolean;
  /** Planning rests: an AI account would run out before it refills. */
  accountShort: boolean;
  /** Work can be added to be planned at once, with a notice when that ended. */
  tellsWhenPlanned: boolean;
  used: PlanUsage | null;
  usedItems: number;
}

export interface SharedFile { path: string; merge: string }

type Raw = Record<string, unknown>;
const obj = (v: unknown): Raw | null => (v && typeof v === 'object' && !Array.isArray(v) ? (v as Raw) : null);
const str = (v: unknown): string | null => (typeof v === 'string' && v !== '' ? v : null);
const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null);
const strs = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === 'string' && x !== '') : []);
const total = (v: unknown, listed: string[]): number => Math.max(num(v) ?? 0, listed.length);

function parsePlan(raw: unknown): ItemPlan | null {
  const r = obj(raw);
  if (!r) return null;
  const [touches, reliesOn, changedSince] = [strs(r.touches), strs(r.reliesOn), strs(r.changedSince)];
  const n = obj(r.needs);
  const first = obj(r.refactorFirst);
  const what = str(first?.what);
  return {
    summary: str(r.summary) ?? '',
    touches, touchesTotal: total(r.touchesTotal, touches),
    changesNothing: r.changesNothing === true,
    reliesOn, reliesOnTotal: total(r.reliesOnTotal, reliesOn),
    changedSince, changedSinceTotal: total(r.changedSinceTotal, changedSince),
    commit: str(r.commit),
    checkedAt: num(r.checkedAt),
    testedBy: str(r.testedBy),
    needs: n ? { cores: num(n.cores), memMb: num(n.memMb), kind: str(n.kind) } : null,
    size: str(r.size),
    refactorFirst: what ? { what, serves: strs(first?.serves) } : null,
    dependsOn: strs(r.dependsOn),
    questions: strs(r.questions),
    writtenBy: str(r.writtenBy),
    writtenAt: num(r.writtenAt)
  };
}

function parseUsage(raw: unknown): PlanUsage | null {
  const r = obj(raw);
  if (!r) return null;
  return {
    tries: num(r.tries) ?? 0, seconds: num(r.seconds) ?? 0,
    inputTokens: num(r.inputTokens) ?? 0, cachedTokens: num(r.cachedTokens) ?? 0, outputTokens: num(r.outputTokens) ?? 0,
    listCostUsd: num(r.listCostUsd)
  };
}

/** Null: the host starts its items without a plan, as it did before there were any. */
export function parsePlanning(raw: unknown): ItemPlanning | null {
  const r = obj(raw);
  if (!r) return null;
  const why = obj(r.why);
  const code = str(why?.code);
  return {
    revision: num(r.revision) ?? 0,
    now: r.now === true,
    since: num(r.since),
    asked: r.asked === true,
    answered: r.answered === true,
    // A daemon from before it said so asks until it says that the answer waits for a plan.
    asks: typeof r.asks === 'boolean' ? r.asks : code === 'question' && r.waits !== true,
    problem: str(r.problem),
    waitsBehind: str(r.waitsBehind),
    startAsked: r.startAsked === true,
    why: why && code ? { code, itemId: str(why.itemId), about: str(why.about), text: str(why.text) ?? 'Not ready' } : null,
    plan: parsePlan(r.plan),
    answers: (Array.isArray(r.answers) ? r.answers : []).flatMap((a) => {
      const x = obj(a);
      const question = str(x?.question);
      return question ? [{ question, answer: str(x?.answer) ?? '' }] : [];
    }),
    used: parseUsage(r.used),
    landing: str(r.landing),
    changesNoFile: r.changesNoFile === true,
    // An older daemon says it only of an agent that has ended.
    maySettle: r.maySettle === true || r.landing === 'waiting'
  };
}

export function parsePlans(raw: unknown): BacklogPlans | null {
  const r = obj(raw);
  if (!r) return null;
  return {
    onItsOwn: r.onItsOwn === true, writer: r.writer === true, accountShort: r.accountShort === true, tellsWhenPlanned: r.tellsWhenPlanned === true,
    used: parseUsage(r.used), usedItems: num(r.usedItems) ?? 0
  };
}

/** The shared files the daemon names for one project; null where it was not asked for one. */
export function parseSharedFiles(raw: unknown): SharedFile[] | null {
  const r = obj(raw);
  if (!r || !Array.isArray(r.shared)) return null;
  return r.shared.flatMap((f) => {
    const x = obj(f);
    const path = str(x?.path);
    return path ? [{ path, merge: str(x?.merge) ?? '' }] : [];
  });
}

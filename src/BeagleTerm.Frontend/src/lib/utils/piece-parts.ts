/**
 * What belongs to a piece of work, as the user can correct it: its parts by the ids `piece:correct` takes, the requests that
 * take one out or put it with other work, and what undoes them. The daemon decides what is allowed (ProjectGoalRpcHandler.cs);
 * here is only what a page may offer without being refused.
 */
import type { LinkProof, WorkCorrection, WorkCorrectionChange } from '$lib/types/project-plan';
import { hostInText } from './host-name';
import { joined } from './plan-words';
import type { FromHost, PlanPiece, PlanProject } from './project-plan';

export interface PiecePart {
  /** `pr:`, `item:`, `terminal:` or `task:`, and the id. */
  id: string;
  kind: string;
  name: string;
  by: LinkProof;
  /** Who has to be told: a terminal and an item are on one host, a pull request on each that lists it here, a task on each that knows the piece. */
  hosts: FromHost[];
}

/** One request, for one host. `again`: this undoes a word, and puts back what it had replaced, if anything. */
export interface CorrectStep { hostKey: string; hostLabel: string; project: string; piece: string; part: string; belongs: boolean | null; seen: string | null; again?: WorkCorrection[] }

const TASK = 'task:';
const ITEM = 'item:';
const TERMINAL = 'terminal:';
const BRANCH = 'branch:';
const ENDED = new Set(['finished', 'failed']);
export const isTask = (part: string) => part.startsWith(TASK);
export const branchPiece = (branch: string): string => BRANCH + branch;

/** Its parts that can be corrected. A plain shell and an item that has ended are none, and a running item is one with its terminal. */
export function partsOf(p: PlanPiece): PiecePart[] {
  const at = (x: FromHost): FromHost[] => [{ hostKey: x.hostKey, hostLabel: x.hostLabel, ...(x.old ? { old: true } : {}) }];
  const items = p.backlog.filter((b) => !ENDED.has(b.state));
  const started = new Set(items.flatMap((b) => (b.processId === null ? [] : [`${b.hostKey} ${b.processId}`])));
  return [
    ...p.pullRequests.map((r) => ({ id: `pr:${r.number}`, kind: 'Pull request', name: `#${r.number}`, by: r.by, hosts: r.onHosts })),
    ...items.map((b) => ({ id: ITEM + b.id, kind: 'Backlog', name: b.title, by: b.by, hosts: at(b) })),
    ...p.terminals.filter((t) => t.agent !== null && !started.has(`${t.hostKey} ${t.processId}`)).map((t) => ({ id: TERMINAL + t.processId, kind: 'Agent', name: t.name, by: t.by, hosts: at(t) })),
    ...p.tasks.map((t) => ({ id: TASK + t.id, kind: 'Task', name: t.title ?? t.id, by: t.by, hosts: p.onHosts }))
  ];
}

/** What a piece is about cannot be taken out of it, only put with other work. What was taken out elsewhere is here by the user's word too, and is all there is. */
export const canTakeOut = (p: PlanPiece, part: PiecePart): boolean =>
  isTask(part.id) || p.branch !== null || (part.by === 'user' && p.corrections.some((c) => c.part === part.id && c.belongs));

/**
 * Who has to be told where a part goes: of a pull request every host that lists it, though one may have it with other work already;
 * of a task those that have `target` too, which need not have the piece it leaves.
 */
export function hostsTo(project: Pick<PlanProject, 'pieces'>, part: PiecePart, target?: PlanPiece): FromHost[] {
  if (!isTask(part.id) && !part.id.startsWith('pr:')) return part.hosts;
  const all = isTask(part.id) ? [...part.hosts, ...(target?.onHosts ?? [])] : [...part.hosts, ...project.pieces.flatMap((p) => p.pullRequests.filter((r) => `pr:${r.number}` === part.id).flatMap((r) => r.onHosts))];
  return all.filter((h, i) => all.findIndex((x) => x.hostKey === h.hostKey) === i);
}

/** The other pieces a part can be put with. One without a branch is known only to its own hosts, and a task is put on those. */
export function placesFor(project: Pick<PlanProject, 'pieces'>, p: PlanPiece, part: PiecePart): PlanPiece[] {
  if (isTask(part.id)) return project.pieces.filter((x) => x.id !== p.id && x.onHosts.some((h) => !h.old));
  const asked = hostsTo(project, part).filter((h) => !h.old);
  return project.pieces.filter((x) => x.id !== p.id && (x.branch !== null || asked.every((h) => x.onHosts.some((on) => on.hostKey === h.hostKey))));
}

const later = (a: WorkCorrection, b: WorkCorrection) => a.at - b.at || (a.version < b.version ? -1 : 1);
const lastOf = <T extends WorkCorrection>(list: T[]): T | undefined => [...list].sort(later).at(-1);
const keyOn = (project: Pick<PlanProject, 'key' | 'parts'>, hostKey: string) => project.parts.find((x) => x.hostKey === hostKey)?.key ?? project.key;

/** What a host keeps a correction of this piece under: a terminal the backlog started is named by its item (`GoalRules.RecordedBy`). */
function recordedAs(p: PlanPiece, hostKey: string): string {
  const item = p.backlog.find((b) => b.hostKey === hostKey && !ENDED.has(b.state) && b.processId !== null && TERMINAL + b.processId === p.id);
  return item ? ITEM + item.id : p.id;
}

/** Whether a correction names this piece, by its id or by an item that is part of it now. */
const isNamed = (p: PlanPiece, piece: string): boolean => p.id === piece || p.backlog.some((b) => ITEM + b.id === piece);

/** What the user said last of a part on a host. A task can serve several pieces, so of a task it is what they said about this one. */
function seenOf(project: Pick<PlanProject, 'pieces'>, p: PlanPiece, part: string, hostKey: string): string | null {
  const said = [p, ...project.pieces].flatMap((x) => x.corrections).filter((c) => c.hostKey === hostKey && c.part === part);
  return lastOf(isTask(part) ? said.filter((c) => c.piece === recordedAs(p, hostKey)) : said)?.version ?? null;
}

const stepsOn = (project: Pick<PlanProject, 'key' | 'parts'>, part: PiecePart, of: (h: FromHost) => Pick<CorrectStep, 'piece' | 'belongs' | 'seen'>): CorrectStep[] =>
  part.hosts.filter((h) => !h.old).map((h) => ({ hostKey: h.hostKey, hostLabel: h.hostLabel, project: keyOn(project, h.hostKey), part: part.id, ...of(h) }));

export function stepsOut(project: Pick<PlanProject, 'key' | 'parts' | 'pieces'>, p: PlanPiece, part: PiecePart): CorrectStep[] {
  return stepsOn(project, part, (h) => {
    // What is here only by the user's word is taken back by that word's version, whatever this piece was called then.
    const put = part.by === 'user' ? lastOf(p.corrections.filter((c) => c.hostKey === h.hostKey && c.part === part.id && c.belongs)) : undefined;
    return { piece: p.id, belongs: false, seen: put?.version ?? seenOf(project, p, part.id, h.hostKey) };
  });
}

/**
 * `to`: a piece, or, for anything but a task, `branch:` and a name that nothing is on yet. A task is put there on the hosts that
 * have that piece, and taken out of here on those that have this one: they need not be the same. None where no host that
 * answers has this one: it would be in both.
 */
export function stepsTo(project: Pick<PlanProject, 'key' | 'parts' | 'pieces'>, p: PlanPiece, part: PiecePart, to: string): CorrectStep[] {
  const target = project.pieces.find((x) => x.id === to);
  if (!isTask(part.id)) return stepsOn(project, { ...part, hosts: hostsTo(project, part) }, (h) => ({ piece: to, belongs: true, seen: seenOf(project, p, part.id, h.hostKey) }));
  const put = target ? stepsOn(project, { ...part, hosts: target.onHosts }, (h) => ({ piece: to, belongs: true, seen: seenOf(project, target, part.id, h.hostKey) })) : [];
  const out = stepsOut(project, p, part);
  return put.length > 0 && out.length > 0 ? [...put, ...out] : [];
}

/** A tracker's task that nothing shows to belong here. */
export const stepsWithTask = (project: Pick<PlanProject, 'key' | 'parts' | 'pieces'>, p: PlanPiece, task: { id: string; title: string }): CorrectStep[] =>
  stepsOn(project, { id: TASK + task.id, kind: 'Task', name: task.title, by: 'user', hosts: p.onHosts }, (h) => ({ piece: p.id, belongs: true, seen: seenOf(project, p, TASK + task.id, h.hostKey) }));

export type KeptCorrection = PlanPiece['corrections'][number];
export const stepBack = (project: Pick<PlanProject, 'key' | 'parts'>, c: KeptCorrection): CorrectStep =>
  ({ hostKey: c.hostKey, hostLabel: c.hostLabel, project: keyOn(project, c.hostKey), piece: c.piece, part: c.part, belongs: null, seen: c.version });

/**
 * What undoes a step: the new word is taken back and what it replaced put back, in one request, so that a host has all of it as
 * it was or nothing changed: also with nothing to put back, for the part may be somewhere else since. Null where nothing was written. `known`: the user's words as they were before.
 */
export function undoStep(step: CorrectStep, did: WorkCorrectionChange, known: WorkCorrection[]): CorrectStep | null {
  const { set, removed } = did;
  const at = set ?? removed[0];
  // Said before already: nothing was written now.
  if (!at || (set && known.some((c) => c.version === set.version))) return null;
  return { ...step, piece: at.piece, part: at.part, belongs: null, seen: set?.version ?? null, again: removed };
}

/** Who could not be told, to follow what was done; empty where all were. */
export function untold(hosts: FromHost[]): string {
  const away = hosts.filter((h) => h.old).map((h) => hostInText(h.hostLabel));
  return away.length > 0 && away.length < hosts.length ? ` Not on ${joined(away)}, which gives no answer now.` : '';
}

export const isPlaceable = (branch: string): boolean => branch !== '' && !/[\s~^:?*[\\\x00-\x1f\x7f]/.test(branch);

/** A part by its id, wherever in the project it is now. */
export function partName(project: Pick<PlanProject, 'pieces'>, part: string): string {
  for (const p of project.pieces) {
    const found = partsOf(p).find((x) => x.id === part);
    if (found) return part.startsWith('pr:') ? `Pull request ${found.name}` : `“${found.name}”`;
  }
  return part.startsWith('pr:') ? `Pull request #${part.slice(3)}` : isTask(part) ? `Task ${part.slice(TASK.length)}` : part.startsWith(ITEM) ? 'A backlog item' : 'An agent';
}

const pieceName = (project: Pick<PlanProject, 'pieces' | 'piecesTotal'>, piece: string): string => {
  const known = project.pieces.find((x) => isNamed(x, piece));
  // What is not among the pieces that were read may only not be listed.
  return known ? `“${known.title}”` : piece.startsWith(BRANCH) ? `the branch ${piece.slice(BRANCH.length)}`
    : project.piecesTotal > project.pieces.length ? 'work that is not listed here' : 'work that has ended';
};

/** What the user said, on the piece `p`, as a sentence. */
export function correctionWords(project: Pick<PlanProject, 'pieces' | 'piecesTotal'>, p: PlanPiece, c: WorkCorrection): string {
  const name = partName(project, c.part);
  const here = isNamed(p, c.piece);
  if (!c.belongs) return `${name}: you said it does not belong ${here ? 'here' : `to ${pieceName(project, c.piece)}`}.`;
  const isHere = isTask(c.part) ? p.tasks.some((t) => TASK + t.id === c.part) : partsOf(p).some((x) => x.id === c.part && x.by === 'user');
  return isHere ? `${name}: you put it here.` : `${name}: you put it with ${pieceName(project, c.piece)}, which does not hold now.`;
}

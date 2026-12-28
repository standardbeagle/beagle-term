/**
 * What the user corrects about which work belongs together (`piece:correct`), with a way back. A correction stays on the host
 * it is made on, so a pull request or a task that several hosts list is corrected on each of them, one after the other.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { planAccess } from './plan-access.svelte';
import { REQUEST_TIMEOUT_MS } from './plan-source.svelte';
import { projectPlanStore } from './project-plan.svelte';
import { hostInText } from '$lib/utils/host-name';
import { joined } from '$lib/utils/plan-words';
import { undoStep, type CorrectStep } from '$lib/utils/piece-parts';
import { parseCorrectionChange } from '$lib/utils/project-plan-parse';
import type { WorkCorrection, WorkCorrectionChange } from '$lib/types/project-plan';

export const MAY_NOT_CORRECT = 'What belongs together is corrected in the BeagleTerm window on your computer.';
const NO_WORD = 'No answer came, so it is not known whether this was done. The work is being read again.';

type Answer = { did: WorkCorrectionChange } | { reason: string; text: string };
/** `did`: whether it undoes a part being put somewhere, or taken out. */
type Did = 'put' | 'out';
type BackStep = CorrectStep & { did: Did };
const didOf = (step: CorrectStep): Did => (step.belongs === true ? 'put' : 'out');
/** The way back. `what`: the change it undoes. `unsure`: those whose answer never came, by host.
 * `outLost`: those of them that may have taken it out. `isBack`: some host has it back where it was, after a first try at undoing. */
interface Undo { what: string; text: string; steps: BackStep[]; unsure: Map<string, string>; outLost: Set<string>; isBack?: boolean }

/** It may be taken away from where it was put: it is back where it was, or was never taken out there. */
const mayTakeAway = (u: Undo): boolean => !!u.isBack || (u.outLost.size === 0 && !u.steps.some((s) => s.did === 'out'));
const canUndo = (u: Undo): boolean => u.steps.some((s) => s.did === 'out') || (u.steps.length > 0 && mayTakeAway(u));
interface Refused { step: CorrectStep; reason: string; text: string }

/** What was refused, each with its computer where several were asked. */
const telling = (refused: Refused[], asked: CorrectStep[]): string => {
  const several = new Set(asked.map((s) => s.hostKey)).size > 1;
  return refused.map((r) => (several ? `On ${hostInText(r.step.hostLabel)}: ${r.text}` : r.text)).join(' ');
};

function createPieceCorrections() {
  let busy = $state(false);
  let fault = $state.raw<{ at: string; text: string } | null>(null);
  let undo = $state.raw<Undo | null>(null);
  let said = $state('');
  let turn = 0;

  async function ask({ hostKey, project, piece, part, belongs, seen, again }: CorrectStep): Promise<Answer> {
    const r = await tryRequest<unknown>('piece:correct', { hostKey, project, piece, part, belongs, seen, ...(again ? { again } : {}) }, { timeoutMs: REQUEST_TIMEOUT_MS });
    if (r.ok) return { did: parseCorrectionChange(r.value) };
    const reason = r.error.code === 'backend' ? String((r.error.payload as { code?: unknown } | undefined)?.code ?? 'failed') : 'no-word';
    if (reason === 'no-word') return { reason, text: NO_WORD };
    if (reason === 'forbidden') return { reason, text: `Nothing was changed. ${MAY_NOT_CORRECT}` };
    const text = /[.!?]$/.test(r.error.message) ? r.error.message : `${r.error.message}.`;
    return { reason, text: reason === 'changed' ? `${text} Look at it as it is now, and choose again.` : text };
  }

  /** One at a time. The buttons work again once the work is shown as it is now. */
  async function change(act: () => Promise<boolean>): Promise<boolean> {
    if (busy || !planAccess.mayManage) return false;
    const mine = ++turn;
    [busy, fault, said] = [true, null, ''];
    try {
      const done = await act();
      if (mine === turn) await projectPlanStore.rereadPieces();
      return done;
    } finally {
      if (mine === turn) { busy = false; flushSync(); }
    }
  }

  /** The same change again is for the hosts that had not done it: what the others did before can still be undone. */
  function remember(at: string, asked: CorrectStep[], back: BackStep[], refused: Refused[], answered: Set<string>, had: CorrectStep[], text: string) {
    if (asked.length === 0) return;
    // `at`: a number or a branch means other work in another project.
    const what = [at, asked[0].part, asked[0].piece, asked[0].belongs].join(' ');
    const before = undo?.what === what ? undo : null;
    const wrote = new Set(back.map((s) => s.hostKey));
    // Back where it was first, on every host: a second try may have put it on one after another had taken it out.
    // A host may have written one half of a move now and the other before: only the same half again replaces its way back.
    const steps = [...back, ...(before?.steps ?? []).filter((s) => !back.some((b) => b.hostKey === s.hostKey && b.did === s.did))]
      .sort((a, b) => Number(a.did === 'put') - Number(b.did === 'put'));
    const unsure = new Map([...(before?.unsure ?? []), ...refused.filter((r) => r.reason === 'no-word').map((r) => [r.step.hostKey, hostInText(r.step.hostLabel)] as const)]
      // One that had part of it already may have done that when its answer was lost, and then that part has no way back.
      .filter(([hostKey]) => !wrote.has(hostKey) || had.some((h) => h.hostKey === hostKey && !steps.some((s) => s.hostKey === hostKey && s.did === didOf(h))) || refused.some((r) => r.step.hostKey === hostKey)));
    // Nobody has anything to undo: who has answered by now is not unsure, though it had made the change before.
    if (steps.length === 0) for (const hostKey of answered) if (!refused.some((r) => r.step.hostKey === hostKey)) unsure.delete(hostKey);
    if (steps.length + unsure.size === 0) { if (before) undo = null; return; }
    const outLost = new Set([...(before?.outLost ?? []), ...refused.filter((r) => r.reason === 'no-word' && r.step.belongs === false).map((r) => r.step.hostKey)]
      .filter((hostKey) => !steps.some((s) => s.hostKey === hostKey && s.did === 'out')));
    undo = { what, text, steps, unsure, outLost };
  }

  /** What the bar says: the piece may be gone, and what was refused with it. */
  function barText(u: Undo): string {
    const { text, steps, unsure, outLost } = u;
    // Taken away from where it was put, it could be nowhere.
    if (steps.length > 0 && !canUndo(u)) return `${text} An answer from ${joined([...unsure].filter(([hostKey]) => outLost.has(hostKey)).map(([, name]) => name))} did not come, so it is not known whether it was taken out there. Take back by hand what should not hold.`;
    // A task is moved in two steps, and a host may have answered to one alone.
    const named = (did: boolean) => [...unsure].filter(([hostKey]) => steps.some((s) => s.hostKey === hostKey) === did).map(([, name]) => name);
    const [half, none] = [named(true), named(false)];
    return [
      ...(steps.length > 0 ? [text] : []),
      ...(none.length > 0 ? [`No answer came from ${joined(none)}, so ${steps.length > 0 ? 'Undo leaves that as it is.' : 'it is not known whether the change was made there.'}`] : []),
      ...(half.length > 0 ? [`An answer from ${joined(half)} did not come, so Undo may not put everything back there.`] : [])
    ].join(' ');
  }

  /**
   * Asks the hosts for `steps`. `at`: the piece it is about, where a refusal is said. `known`: what the user had said of its
   * parts, by host. `words`: what was done, for the way back; null offers none.
   */
  const correct = (at: string, steps: CorrectStep[], known: Array<WorkCorrection & { hostKey: string }>, words: string): Promise<boolean> => change(async () => {
    const back: BackStep[] = [];
    const refused: Refused[] = [];
    const answered = new Set<string>();
    /** What a host had already. */
    const had: CorrectStep[] = [];
    let made = 0;
    const puts = steps.some((s) => s.belongs === true);
    let isThere = false;
    for (const step of steps) {
      // A task is taken out of here only once some host has it where it was to go, and not on one that refused to put it there.
      if (refused.some((r) => r.step.hostKey === step.hostKey) || (step.belongs === false && puts && !isThere)) continue;
      const a = await ask(step);
      if (!('did' in a)) { refused.push({ step, ...a }); continue; }
      made++;
      answered.add(step.hostKey);
      isThere ||= step.belongs === true;
      const undone = undoStep(step, a.did, known.filter((c) => c.hostKey === step.hostKey));
      if (undone) back.unshift({ ...undone, did: didOf(step) });
      else had.push(step);
    }
    // A host that does not list it here has nothing to take out.
    const told = refused.filter((r) => !(made > 0 && r.reason === 'not-found' && r.step.belongs === false));
    remember(at, steps, back, refused, answered, had, words);
    if (made > 0) said = words;
    if (told.length > 0) fault = { at, text: telling(told, steps) };
    else if (steps.length === 0) fault = { at, text: 'Nothing was changed. Its computer is not connected.' };
    return made > 0 && told.length === 0;
  });

  return {
    get busy(): boolean { return busy; },
    /** For a screen reader: what was done. */
    get said(): string { return said; },
    faultAt: (at: string): string | null => (fault?.at === at ? fault.text : null),
    get undoable(): { text: string; can: boolean } | null { return undo && { text: barText(undo), can: canUndo(undo) }; },
    get undoFault(): string | null { return fault?.at === 'undo' ? fault.text : null; },
    correct,
    /** Each host by itself. What could not be undone on one stays to be tried again. */
    undo: (): Promise<boolean> => change(async () => {
      const from = undo;
      if (!from || !canUndo(from)) return false;
      const refused: Refused[] = [];
      const left: BackStep[] = [];
      let wasGone = false;
      // As on the way there: it is taken away from where it was put only once some host has it back where it was.
      let isBack = mayTakeAway(from);
      for (const step of from.steps) {
        // What was done first on a host is undone last there.
        if (refused.some((r) => r.step.hostKey === step.hostKey) || (step.did === 'put' && !isBack)) { left.push(step); continue; }
        const a = await ask(step);
        if ('did' in a) {
          isBack ||= step.did === 'out';
          // Taken back before, here or in another window, which may have said something else since.
          wasGone ||= step.again?.length === 0 && a.did.removed.length === 0;
          continue;
        }
        refused.push({ step, ...a });
        left.push(step);
      }
      if (left.length === 0) said = `${wasGone ? 'The change had been taken back already' : 'It is as it was before'}${from.unsure.size > 0 ? `, except perhaps on ${joined([...from.unsure.values()])}` : ''}.`;
      // Unless it was put away meanwhile.
      if (undo === from) {
        undo = left.length > 0 ? { ...from, steps: left, isBack } : null;
        if (left.length > 0) fault = { at: 'undo', text: telling(refused, from.steps) };
      }
      return left.length === 0;
    }),
    forgetUndo() {
      undo = null;
      if (fault?.at === 'undo') fault = null;
    },
    /** Test reset. */
    reset() { turn++; busy = false; fault = null; undo = null; said = ''; }
  };
}

export const pieceCorrections = createPieceCorrections();

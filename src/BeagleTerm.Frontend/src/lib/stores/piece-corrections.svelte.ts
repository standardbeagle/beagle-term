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
import { undoStep, type CorrectStep } from '$lib/utils/piece-parts';
import { parseCorrectionChange } from '$lib/utils/project-plan-parse';
import type { WorkCorrection, WorkCorrectionChange } from '$lib/types/project-plan';

export const MAY_NOT_CORRECT = 'What belongs together is corrected in the BeagleTerm window on your computer.';
const NO_WORD = 'No answer came, so it is not known whether this was done. The work is being read again.';

type Answer = { did: WorkCorrectionChange } | { reason: string; text: string };
interface Refused { step: CorrectStep; reason: string; text: string }

/** What was refused, each with its computer where several were asked. */
const telling = (refused: Refused[], asked: CorrectStep[]): string => {
  const several = new Set(asked.map((s) => s.hostKey)).size > 1;
  return refused.map((r) => (several ? `On ${hostInText(r.step.hostLabel)}: ${r.text}` : r.text)).join(' ');
};

function createPieceCorrections() {
  let busy = $state(false);
  let fault = $state.raw<{ at: string; text: string } | null>(null);
  let undo = $state.raw<{ text: string; steps: CorrectStep[] } | null>(null);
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

  /**
   * Asks the hosts for `steps`. `at`: the piece it is about, where a refusal is said. `known`: what the user had said of its
   * parts, by host. `words`: what was done, for the way back; null offers none.
   */
  const correct = (at: string, steps: CorrectStep[], known: Array<WorkCorrection & { hostKey: string }>, words: string): Promise<boolean> => change(async () => {
    const back: CorrectStep[] = [];
    const refused: Refused[] = [];
    let made = 0;
    for (const step of steps) {
      // On a host a task is taken out of here only once it is where it was to go. The other hosts go on.
      if (refused.some((r) => r.step.hostKey === step.hostKey)) continue;
      const a = await ask(step);
      if (!('did' in a)) { refused.push({ step, ...a }); continue; }
      made++;
      const undone = undoStep(step, a.did, known.filter((c) => c.hostKey === step.hostKey));
      if (undone) back.unshift(undone);
    }
    // A host that does not list it here has nothing to take out.
    const told = refused.filter((r) => !(made > 0 && r.reason === 'not-found' && r.step.belongs === false));
    if (back.length > 0) undo = { text: words, steps: back };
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
    get undoable(): { text: string } | null { return undo; },
    get undoFault(): string | null { return fault?.at === 'undo' ? fault.text : null; },
    correct,
    /** Each host by itself. What could not be undone on one stays to be tried again. */
    undo: (): Promise<boolean> => change(async () => {
      const from = undo;
      if (!from) return false;
      const refused: Refused[] = [];
      const left: CorrectStep[] = [];
      for (const step of from.steps) {
        // What was done first on a host is undone last there.
        if (refused.some((r) => r.step.hostKey === step.hostKey)) { left.push(step); continue; }
        const a = await ask(step);
        if ('did' in a) continue;
        refused.push({ step, ...a });
        left.push(step);
      }
      if (left.length === 0) said = 'It is as it was before.';
      // Unless it was put away meanwhile.
      if (undo === from) {
        undo = left.length > 0 ? { ...from, steps: left } : null;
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

/**
 * What a failed check found, for the words on its item: "2 failed" says more than "tests failed". The output is read
 * once the run has failed and its end sent to the session server of its host, which counts it with the parser of the
 * Checks panel (`process.describeWork`, `WorkFindings`). Nothing here reads a tool's output. No answer, or a server too
 * old to count, leaves the words the exit code gave.
 */
import { flushSync } from 'svelte';
import { tryRequest } from './rpc';
import { backgroundCommands } from './background-commands.svelte';
import type { WorkAsk } from './work-kinds.svelte';
import { findingWords, outputEnd } from '$lib/utils/work-items';

/** A background command that ended as a failed check. */
export interface FailedCheck {
  id: string;
  ask: WorkAsk;
}

/** The daemon reads this much of an output at most (`WorkFindings.MaxOutputChars`). */
export const MAX_SENT_CHARS = 64 * 1024;

function createWorkFindings() {
  let words = $state.raw<ReadonlyMap<string, string>>(new Map());
  /** The length of the output each was last asked about: its last lines can come after the word that it ended. */
  const asked = new Map<string, number>();
  let generation = 0;

  async function count({ id, ask }: FailedCheck, output: string, cut: boolean, length: number): Promise<void> {
    const mine = generation;
    const outcome = await tryRequest<{ result?: { findings?: Record<string, unknown> } }>('process:describe-work', {
      sessionManagerId: ask.sessionManagerId,
      items: [{ key: '0', command: ask.command, output, ...(cut ? { outputCut: true } : {}), ...(ask.cwd ? { cwd: ask.cwd } : {}) }]
    });
    // A later request, with more of the output, answers for this run.
    if (mine !== generation || asked.get(id) !== length || !outcome.ok) return;
    const said = findingWords(outcome.value.result?.findings?.['0']);
    if (!said || words.get(id) === said) return;
    words = new Map(words).set(id, said);
    flushSync();
  }

  return {
    /** `2 failed`, `3 errors`; null until it is known. */
    of(id: string): string | null {
      return words.get(id) ?? null;
    },
    /** Run whenever the failed checks or their output change: reads what is not read, sends what is. */
    note(failed: readonly FailedCheck[]): void {
      const ids = new Set(failed.map((f) => f.id));
      for (const id of [...asked.keys()]) if (!ids.has(id)) asked.delete(id);
      if ([...words.keys()].some((id) => !ids.has(id))) words = new Map([...words].filter(([id]) => ids.has(id)));
      for (const check of failed) {
        backgroundCommands.read(check.id);
        const { items, dropped, loading } = backgroundCommands.outputOf(check.id);
        const length = items.length + dropped;
        if (loading || length === 0 || asked.get(check.id) === length) continue;
        asked.set(check.id, length);
        const end = outputEnd(items, MAX_SENT_CHARS);
        void count(check, end.text, end.cut || dropped > 0, length);
      }
    },
    /** Test reset. */
    reset(): void {
      generation += 1;
      asked.clear();
      words = new Map();
    }
  };
}

export const workFindings = createWorkFindings();

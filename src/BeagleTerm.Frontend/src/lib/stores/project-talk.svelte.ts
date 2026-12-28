/** "Plan work": asks a project's host what it can hold a talk with and what to open for one, and keeps the choice made last. */
import { parseTalkChoice, parseTalkLaunch, parseTalkOptions, type TalkChoice, type TalkOptions } from '$lib/utils/project-talk';
import { send } from './messages';
import { answerOf } from './plan-source.svelte';
import { planShell } from './plan-shell';
import { loadUiPrefs } from './ui-prefs';

const KEY = 'project.talk';
const SILENT = 'The host did not answer. Try again in a moment.';

/** Where a talk is about: a project by its key on a host. */
export interface TalkPlace { hostKey: string; project: string }

function createProjectTalk() {
  let last = $state.raw<TalkChoice | null>(null);
  let asked = false;

  async function ask<T>(type: string, payload: Record<string, unknown>, parse: (v: unknown) => T | null): Promise<{ value: T } | { error: string }> {
    try {
      const host = (await answerOf(type, payload, parse))[0];
      return host?.result ? { value: host.result } : { error: host?.error ?? SILENT };
    } catch (e) {
      return { error: e instanceof Error && e.message ? e.message : (e as { message?: string })?.message ?? SILENT };
    }
  }

  return {
    /** The choice that was started last, in any project. */
    get last() { return last; },
    /** Reads the last choice once; one made before the answer stays. */
    load(): void {
      if (asked) return;
      asked = true;
      void loadUiPrefs([KEY], (_, v) => { last ??= parseTalkChoice(v); }, { signal: new AbortController().signal, label: 'plan work' });
    },
    options: (at: TalkPlace): Promise<{ value: TalkOptions } | { error: string }> => ask('plan:talkOptions', { ...at }, parseTalkOptions),
    /** Null once the terminal or chat is open, else why not. When `left` is aborted before the host has answered, nothing opens. */
    async start(at: TalkPlace, choice: TalkChoice, left: AbortSignal): Promise<string | null> {
      const { way, agent, model, effort } = choice;
      const answer = await ask('plan:talkLaunch', { ...at, way, agent, ...(model ? { model } : {}), ...(effort ? { effort } : {}) }, parseTalkLaunch);
      if (left.aborted) return null;
      if ('error' in answer) return answer.error;
      const refused = await planShell.openTalk!(at.hostKey, answer.value);
      if (refused) return refused;
      last = { way, agent, model, effort };
      send('ui:pref:set', { key: KEY, value: JSON.stringify(last) });
      return null;
    },
    reset(): void { [last, asked] = [null, false]; }
  };
}

export const projectTalk = createProjectTalk();

/**
 * The Add work form, one for the whole window: the sidebar, the planning pages and the leader command all open it. It starts as
 * the user last chose, and closing it keeps what was typed for the next time, so nothing is lost and nothing has to ask.
 */
import { BACKLOG_AGENTS, BACKLOG_PRIORITIES, lastChosen, type BacklogAgent, type BacklogPriority, type BacklogStart } from '$lib/utils/backlog';
import type { PickerChoice } from '$lib/utils/project-picker';
import { backlogStore, type BacklogAddRequest } from './backlog.svelte';
import { notOffered } from './picker-projects';

const shortened = (s: string) => (s.length > 60 ? `${s.slice(0, 59).trimEnd()}…` : s);

/** What the form holds. */
interface Draft {
  prompt: string;
  title: string;
  place: PickerChoice;
  agent: BacklogAgent;
  model: string | null;
  effort: string | null;
  priority: BacklogPriority;
  /** The agent or the priority was chosen in this form: another project no longer changes them. */
  byHand: boolean;
}

const emptyDraft = (): Draft => ({
  prompt: '', title: '', place: { hostKey: 'local', project: '' }, agent: 'claude', model: null, effort: null, priority: 'normal', byHand: false
});

function createAddWork() {
  let isOpen = $state(false);
  const draft = $state(emptyDraft());
  let busy = $state(false);
  let error = $state<string | null>(null);
  /** What became of a piece of work the form no longer shows. */
  let told = $state<string | null>(null);

  function put(c: { hostKey?: string; project?: string }) {
    const last = lastChosen(backlogStore.hosts, c, notOffered);
    draft.place = { hostKey: last.hostKey, project: last.project };
    if (draft.byHand) return;
    if (draft.agent !== last.agent) Object.assign(draft, { model: null, effort: null });
    Object.assign(draft, { agent: last.agent, priority: last.priority });
  }

  /** What the chosen host can start; a model it does not know is not sent there. */
  const takes = $derived(backlogStore.host(draft.place.hostKey)?.agents ?? []);
  const start = $derived.by((): BacklogStart => {
    const { agent, model, effort } = draft;
    const its = takes.find((t) => t.agent === agent);
    return { agent, model: model && its?.models.includes(model) ? model : null, effort: effort && its?.efforts.includes(effort) ? effort : null };
  });

  /** The draft as its host gets it. */
  const request = (): BacklogAddRequest => ({
    ...draft.place, prompt: draft.prompt, ...start, agent: draft.agent, priority: draft.priority, title: draft.title.trim() || undefined
  });
  /** The next piece of work goes to the same place, by the same agent, unless `put` says otherwise. */
  const clear = () => Object.assign(draft, { ...emptyDraft(), place: draft.place, agent: draft.agent, priority: draft.priority });

  return {
    get isOpen() { return isOpen; },
    get place() { return draft.place; },
    get agent() { return draft.agent; },
    get start() { return start; },
    get takes() { return takes; },
    get priority() { return draft.priority; },
    get busy() { return busy; },
    get error() { return error; },
    get told() { return told; },
    get prompt() { return draft.prompt; },
    set prompt(v: string) { draft.prompt = v; },
    get title() { return draft.title; },
    set title(v: string) { draft.title = v; },

    /** `at`: the project it was opened from; else the one last added to. */
    open(at: { hostKey?: string; project?: string } = {}) {
      if (isOpen) return;
      isOpen = true;
      // Nothing was typed the last time: an agent or a priority chosen then was for work that never came.
      if (!draft.prompt.trim()) draft.byHand = false;
      if (!draft.prompt.trim() || at.project) put(at);
    },
    /** What it said was seen. A refusal that comes after this shows when it is opened again. */
    close() { [isOpen, error, told] = [false, null, null]; },
    choose(c: PickerChoice) {
      if (c.project) put(c);
      else draft.place = c;
    },
    setStart(v: BacklogStart) {
      if (!(BACKLOG_AGENTS as readonly string[]).includes(v.agent)) return;
      Object.assign(draft, { agent: v.agent, model: v.model, effort: v.effort, byHand: true });
    },
    setPriority(v: string) {
      if ((BACKLOG_PRIORITIES as readonly string[]).includes(v)) Object.assign(draft, { priority: v, byHand: true });
    },
    /** True once the host has it. */
    async add(): Promise<boolean> {
      if (busy) return false;
      told = null;
      error = !draft.prompt.trim() ? 'Write what the agent should do.' : !draft.place.project ? 'Choose a project.' : null;
      if (error) return false;
      busy = true;
      const now = () => JSON.stringify([request(), draft.title]);
      const sent = now();
      const name = `“${shortened(draft.title.trim() || draft.prompt.trim().split('\n')[0])}”`;
      error = await backlogStore.add(request());
      busy = false;
      const isShown = now() === sent;
      if (error) {
        if (!isOpen || !isShown) error = `${name} was not added: ${error}`;
        return false;
      }
      // What was typed or chosen meanwhile stays: it may be the next piece of work, or a correction that came too late.
      if (isShown) { clear(); isOpen = false; }
      else told = `${name} was added as it was when you pressed Add. What the form says now was not.`;
      return true;
    }
  };
}

export const addWork = createAddWork();

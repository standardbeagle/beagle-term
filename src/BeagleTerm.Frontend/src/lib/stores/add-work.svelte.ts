/**
 * The Add work form, one for the whole window: the sidebar, the planning pages and the leader command all open it. It starts as
 * the user last chose, and closing it keeps what was typed for the next time, so nothing is lost and nothing has to ask.
 */
import { BACKLOG_AGENTS, BACKLOG_PRIORITIES, lastChosen, type BacklogAgent, type BacklogPriority } from '$lib/utils/backlog';
import type { PickerChoice } from '$lib/utils/project-picker';
import { backlogStore } from './backlog.svelte';

function createAddWork() {
  let isOpen = $state(false);
  let place = $state.raw<PickerChoice>({ hostKey: 'local', project: '' });
  let agent = $state<BacklogAgent>('claude');
  let priority = $state<BacklogPriority>('normal');
  /** The agent or the priority was chosen in this form: another project no longer changes them. */
  let byHand = false;
  let prompt = $state('');
  let title = $state('');
  let busy = $state(false);
  let error = $state<string | null>(null);

  function put(c: { hostKey?: string; project?: string }) {
    const last = lastChosen(backlogStore.hosts, c);
    place = { hostKey: last.hostKey, project: last.project };
    if (!byHand) ({ agent, priority } = last);
  }

  return {
    get isOpen() { return isOpen; },
    get place() { return place; },
    get agent() { return agent; },
    get priority() { return priority; },
    get busy() { return busy; },
    get error() { return error; },
    get prompt() { return prompt; },
    set prompt(v: string) { prompt = v; },
    get title() { return title; },
    set title(v: string) { title = v; },

    /** `at`: the project it was opened from; else the one last added to. */
    open(at: { hostKey?: string; project?: string } = {}) {
      if (isOpen) return;
      isOpen = true;
      if (!prompt.trim() || at.project) put(at);
    },
    /** What it said was seen. A refusal that comes after this shows when it is opened again. */
    close() { [isOpen, error] = [false, null]; },
    choose(c: PickerChoice) {
      if (c.project) put(c);
      else place = c;
    },
    setAgent(v: string) {
      if ((BACKLOG_AGENTS as readonly string[]).includes(v)) { agent = v as BacklogAgent; byHand = true; }
    },
    setPriority(v: string) {
      if ((BACKLOG_PRIORITIES as readonly string[]).includes(v)) { priority = v as BacklogPriority; byHand = true; }
    },
    /** True once the host has it. */
    async add(): Promise<boolean> {
      if (busy) return false;
      error = !prompt.trim() ? 'Write what the agent should do.' : !place.project ? 'Choose a project.' : null;
      if (error) return false;
      busy = true;
      const sent = { prompt, title };
      error = await backlogStore.add({ hostKey: place.hostKey, project: place.project, prompt, agent, priority, title: title.trim() || undefined });
      busy = false;
      if (error) return false;
      // What was typed meanwhile is the next piece of work, and stays.
      if (prompt === sent.prompt && title === sent.title) [prompt, title, byHand, isOpen] = ['', '', false, false];
      return true;
    }
  };
}

export const addWork = createAddWork();

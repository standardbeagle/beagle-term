/**
 * The Add work form, one for the whole window: the sidebar, the planning pages and the leader command all open it. It starts as
 * the user last chose, and closing it keeps what was typed for the next time, so nothing is lost and nothing has to ask.
 */
import { BACKLOG_AGENTS, BACKLOG_PRIORITIES, lastChosen, type BacklogAgent, type BacklogPriority } from '$lib/utils/backlog';
import type { PickerChoice } from '$lib/utils/project-picker';
import { backlogStore } from './backlog.svelte';
import { notOffered } from './picker-projects';

const shortened = (s: string) => (s.length > 60 ? `${s.slice(0, 59).trimEnd()}…` : s);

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
  /** What became of a piece of work the form no longer shows. */
  let told = $state<string | null>(null);

  function put(c: { hostKey?: string; project?: string }) {
    const last = lastChosen(backlogStore.hosts, c, notOffered);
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
    get told() { return told; },
    get prompt() { return prompt; },
    set prompt(v: string) { prompt = v; },
    get title() { return title; },
    set title(v: string) { title = v; },

    /** `at`: the project it was opened from; else the one last added to. */
    open(at: { hostKey?: string; project?: string } = {}) {
      if (isOpen) return;
      isOpen = true;
      // Nothing was typed the last time: an agent or a priority chosen then was for work that never came.
      if (!prompt.trim()) byHand = false;
      if (!prompt.trim() || at.project) put(at);
    },
    /** What it said was seen. A refusal that comes after this shows when it is opened again. */
    close() { [isOpen, error, told] = [false, null, null]; },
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
      told = null;
      error = !prompt.trim() ? 'Write what the agent should do.' : !place.project ? 'Choose a project.' : null;
      if (error) return false;
      busy = true;
      const now = () => JSON.stringify([prompt, title, place.hostKey, place.project, agent, priority]);
      const sent = now();
      const name = `“${shortened(title.trim() || prompt.trim().split('\n')[0])}”`;
      error = await backlogStore.add({ hostKey: place.hostKey, project: place.project, prompt, agent, priority, title: title.trim() || undefined });
      busy = false;
      const isShown = now() === sent;
      if (error) {
        if (!isOpen || !isShown) error = `${name} was not added: ${error}`;
        return false;
      }
      // What was typed or chosen meanwhile stays: it may be the next piece of work, or a correction that came too late.
      if (isShown) [prompt, title, byHand, isOpen] = ['', '', false, false];
      else told = `${name} was added as it was when you pressed Add. What the form says now was not.`;
      return true;
    }
  };
}

export const addWork = createAddWork();

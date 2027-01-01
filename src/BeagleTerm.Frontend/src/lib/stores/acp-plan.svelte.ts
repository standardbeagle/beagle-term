/**
 * The plan an `/acp` agent handed over and waits for a word on. ACP has no request for it: the agent ends its turn, and what
 * the user says next is the answer. So a plan is open until the user's next message, whoever shows it: read live or from the record.
 */
import type { AcpConfigOption } from './acp-chat-state.svelte';

export interface OpenPlan {
  /** The call that handed it over. */
  callId: string;
  text: string;
  /** It was longer than its host keeps: `text` is its beginning. */
  cut: boolean;
  /** The version it replaces, when the user did not approve that. */
  before?: string;
}

/** What the three answers say to the agent. */
export const APPROVE_PLAN = 'I approve the plan. Carry it out.';
export const REJECT_PLAN = 'I do not approve the plan. Do not carry it out.';
export const changePlan = (what: string): string => `Change the plan, and show it to me again before you carry it out:\n\n${what}`;

/** A plan with its links to files of the project at `folder` written from there: where they go stays to be read. */
export function linksFromProject(text: string, folder: string | null | undefined): string {
  const root = folder?.replace(/\\/g, '/').replace(/\/+$/, '');
  if (!root) return text;
  const url = `file://${root.startsWith('/') ? '' : '/'}${root}/`;
  return text.replaceAll(`](${url}`, '](').replaceAll(`](${encodeURI(url)}`, '](');
}

export function createAcpPlan() {
  let open = $state<OpenPlan | null>(null);
  let before: string | undefined;
  /** The record is being replayed: its plans were answered, but for the last one perhaps. */
  let held = $state(false);

  return {
    get open() { return held ? null : open; },
    hold(): void { held = true; },
    release(): void { held = false; },
    handedOver(callId: string, { text, cut }: { text: string; cut: boolean }): void {
      // One that is written again before the user said a word is the same question, in new words.
      open = { callId, text, cut, ...(before !== undefined ? { before } : {}) };
    },
    /** The user's next message, `text`: it answers the plan. */
    answered(text: string): void {
      if (!open) return;
      before = text.trim() === APPROVE_PLAN ? undefined : open.text;
      open = null;
    },
    /** Closed without a word to the agent. */
    dismiss(): void { open = null; },
    clear(): void { open = null; before = undefined; held = false; }
  };
}

/**
 * The agent's own setting that keeps it planning, with the value it works under when it does not; null when it is not in such a mode, or
 * offers none that is plainly its usual one. Its other modes differ in what they ask about, and that is not for this to choose.
 */
export function leavePlanMode(options: AcpConfigOption[]): { optionId: string; value: string; name: string; from: string } | null {
  for (const option of options) {
    if (option.currentValue !== 'plan') continue;
    const usual = option.options?.find((o) => o.value === 'default');
    if (usual) return { optionId: option.id, value: usual.value, name: usual.name ?? usual.value, from: option.options?.find((o) => o.value === 'plan')?.name ?? 'Plan' };
  }
  return null;
}

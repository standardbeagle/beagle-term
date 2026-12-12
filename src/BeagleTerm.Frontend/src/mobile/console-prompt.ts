/**
 * A PowerShell console command's prompt (`Read-Host`, `Read-Host -AsSecureString`, `Get-Credential`, `PromptForChoice`,
 * `-Confirm`), as the phone answers it (docs/design/shared-attention.md, "Console prompts").
 *
 * The prompt's record in the shared model is the host notice its daemon posts once it has waited
 * (`HostNotices.PromptWaiting`, key `beagleterm.server.prompt.<promptId>`): the phone finds it in its post feed, reads
 * what it asks from the daemon by that id (`prompt:get`), and answers it there. Whichever client answers first wins;
 * the daemon withdraws the notice, so the card leaves every phone and the block closes on the desktop.
 *
 * Two roads in, by what the answer is:
 *  - a plain value, a choice or a cancel: `prompt:answer` on the socket (the device's Full terminal scope — answering
 *    a shell's prompt is typing into it);
 *  - a secret (a masked field, a credential): `/api/prompt/answer` with a fresh Face ID / fingerprint assertion bound
 *    to this prompt (`approvals.ts`). The value goes phone → web host → daemon and is never kept here past the send.
 */
import type { Post } from '$lib/stores/post-model';

export const PROMPT_KEY_PREFIX = 'beagleterm.server.prompt.';

export interface ConsolePromptField {
  name: string;
  label: string;
  secure: boolean;
  helpMessage: string | null;
  /** Never sent for a masked field. */
  defaultValue: string | null;
  isList: boolean;
}

export interface ConsolePromptChoice {
  label: string;
  helpMessage: string | null;
}

/** What a prompt asks (`sm.promptOpened`'s / `sm.promptGet`'s `prompt`): never an answer. */
export interface ConsolePromptWire {
  promptId: string;
  kind: 'fields' | 'credential' | 'choice';
  caption: string | null;
  message: string | null;
  fields: ConsolePromptField[];
  choices: ConsolePromptChoice[] | null;
  defaultChoices: number[] | null;
  multipleChoice: boolean;
  /** Its answer is a secret: answered from the phone only with Face ID / a fingerprint. */
  sensitive: boolean;
}

/** How a prompt ended, when it has (`sm.promptGet`'s `ended`). */
export interface ConsolePromptEnded {
  outcome: string;
  on: 'desktop' | 'web' | null;
}

/** The prompt a host notice names, or null for any other post. */
export function promptIdOf(p: Pick<Post, 'key' | 'category' | 'from'>): string | null {
  if (p.category !== 'beagleterm.server' || p.from.processId || !p.key?.startsWith(PROMPT_KEY_PREFIX)) return null;
  const id = p.key.slice(PROMPT_KEY_PREFIX.length);
  return /^[0-9a-f]{32}$/.test(id) ? id : null;
}

function str(v: unknown): string | null {
  return typeof v === 'string' ? v : null;
}

/** A `prompt:get` reply's prompt, or null when it is not one. */
export function parsePrompt(raw: unknown): ConsolePromptWire | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const promptId = str(r.promptId);
  const kind = r.kind === 'credential' || r.kind === 'choice' ? r.kind : r.kind === 'fields' ? 'fields' : null;
  if (!promptId || !kind) return null;
  const fields = Array.isArray(r.fields)
    ? r.fields.flatMap((f): ConsolePromptField[] => {
        if (!f || typeof f !== 'object') return [];
        const o = f as Record<string, unknown>;
        const name = str(o.name);
        if (name === null) return [];
        const secure = o.secure === true;
        return [{
          name,
          label: str(o.label) ?? name,
          secure,
          helpMessage: str(o.helpMessage),
          defaultValue: secure ? null : str(o.defaultValue),
          isList: o.isList === true
        }];
      })
    : [];
  const choices = Array.isArray(r.choices)
    ? r.choices.map((c) => {
        const o = (c && typeof c === 'object' ? c : {}) as Record<string, unknown>;
        return { label: str(o.label) ?? '', helpMessage: str(o.helpMessage) };
      })
    : null;
  return {
    promptId,
    kind,
    caption: str(r.caption),
    message: str(r.message),
    fields,
    choices,
    defaultChoices: Array.isArray(r.defaultChoices) ? r.defaultChoices.filter((n): n is number => Number.isInteger(n)) : null,
    multipleChoice: r.multipleChoice === true,
    // Decided here too, from what is asked: a reply that forgot the flag must never send a secret down the socket.
    sensitive: r.sensitive === true || kind === 'credential' || fields.some((f) => f.secure)
  };
}

/** A choice's label without its accelerator (`&Yes` → `Yes`). */
export function choiceLabel(label: string): string {
  return label.replace(/&(.)/g, '$1').replace(/&$/, '');
}

/** What one answer is: values by field name, or choice indexes. */
export type PromptAnswer = { values: Record<string, string> } | { choices: number[] };

/** The values a fields prompt starts from: each plain field's default, every masked one empty. */
export function initialValues(p: ConsolePromptWire): Record<string, string> {
  return Object.fromEntries(p.fields.map((f) => [f.name, f.secure ? '' : (f.defaultValue ?? '')]));
}

/** The refusals a phone's answer can get, in words. */
const REFUSAL_WORDS: Record<string, string> = {
  scope: 'Answering a shell’s prompt needs Full terminal for this phone. Turn it on in Settings › Remote access on your computer.',
  forbidden: 'Answering a shell’s prompt needs Full terminal for this phone. Turn it on in Settings › Remote access on your computer.',
  'verification-required': 'This answer is a secret: it needs Face ID or your fingerprint.',
  'remote-host': 'Type this secret on that computer.',
  'not-registered': 'Set up Face ID first (bottom of the inbox) to type secrets from this phone.',
  invalid: 'That answer does not fit the question.',
  gone: 'This prompt is no longer waiting.',
  'prompt-gone': 'This prompt is no longer waiting.'
};

export function promptRefusalWords(code: string | null | undefined, fallback: string): string {
  return (code && REFUSAL_WORDS[code]) || fallback;
}

/** "Answered on the desktop." for a prompt that ended by someone's answer, else how it ended. */
export function endedWords(e: ConsolePromptEnded | null): string {
  if (!e) return 'This prompt is no longer waiting.';
  const where = e.on === 'desktop' ? ' on the desktop' : e.on === 'web' ? ' on the web client' : '';
  if (e.outcome === 'answered') return `Answered${where}.`;
  if (e.outcome === 'cancelled') return `Cancelled${where}.`;
  if (e.outcome === 'timed-out') return 'Nobody answered in time; the command was stopped.';
  return 'The command stopped.';
}

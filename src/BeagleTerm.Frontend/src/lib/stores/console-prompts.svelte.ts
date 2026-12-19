/**
 * The questions running console commands ask: `Read-Host`, `Get-Credential`, `-Confirm`, `$Host.UI.PromptForChoice`,
 * a missing mandatory parameter. The daemon's host asks (ConsolePromptBroker); the command's block draws the question
 * inline (`ConsolePrompt.svelte`) and answers it through `sm:prompt-answer`.
 *
 * What lives here is what is ASKED and how it ended, never an answer: a masked field's value goes from the input to
 * the request and nowhere else — not into this store, not into the block's outputs, not into a log. A closed prompt
 * keeps the daemon's `display` (`token: [hidden input]`), which is also what the transcript a reload rebuilds from
 * says.
 */
import { flushSync } from 'svelte';
import { tryRequest } from '$lib/stores/rpc';

export interface ConsolePromptField {
  name: string;
  label: string;
  secure: boolean;
  helpMessage?: string | null;
  /** Never sent for a masked field. */
  defaultValue?: string | null;
  /** Several values, one per line. */
  isList?: boolean;
}

export interface ConsolePromptChoice {
  /** PowerShell's label, `&` marking the hotkey. */
  label: string;
  helpMessage?: string | null;
}

export type ConsolePromptOutcome = 'answered' | 'cancelled' | 'timed-out' | 'stopped';

/** The wire shape of `sm:prompt-opened`'s `prompt` and `sm:prompts`' entries. */
export interface ConsolePromptWire {
  promptId: string;
  sessionId: string;
  executionId: string;
  kind: 'fields' | 'credential' | 'choice';
  caption?: string | null;
  message?: string | null;
  fields: ConsolePromptField[];
  choices?: ConsolePromptChoice[] | null;
  defaultChoices?: number[] | null;
  multipleChoice?: boolean;
  openedAt?: string;
  expiresAt?: string;
}

export interface ConsolePrompt extends ConsolePromptWire {
  /** `open`: waiting for the user; `sending`: an answer is on its way; `closed`: ended (see `outcome`). */
  state: 'open' | 'sending' | 'closed';
  outcome?: ConsolePromptOutcome;
  /** What the block shows once it closed. Never a masked value. */
  display?: string;
  /** Why the last answer was refused (shown under the inputs). */
  error?: string;
}

/** `sm:prompt-answer` errors whose `code` means the prompt is over: the block stops offering inputs. */
const GONE_CODES = new Set(['answered', 'prompt-gone', 'not-owner']);

function createConsolePromptStore() {
  let prompts = $state<Record<string, ConsolePrompt>>({});

  function update(promptId: string, patch: Partial<ConsolePrompt>) {
    const current = prompts[promptId];
    if (!current) return;
    prompts = { ...prompts, [promptId]: { ...current, ...patch } };
  }

  /** A prompt the daemon opened (live, or listed after a reload). The same prompt again keeps its state. */
  function opened(wire: ConsolePromptWire): ConsolePrompt | null {
    if (!wire || typeof wire.promptId !== 'string' || !wire.promptId || !wire.executionId) return null;
    const existing = prompts[wire.promptId];
    if (existing) return existing;
    const next: ConsolePrompt = {
      ...wire,
      fields: Array.isArray(wire.fields) ? wire.fields : [],
      state: 'open'
    };
    prompts = { ...prompts, [wire.promptId]: next };
    flushSync();
    return next;
  }

  /** The daemon closed it: answered here or elsewhere, cancelled, timed out, or the command stopped. */
  function closed(promptId: string, outcome: ConsolePromptOutcome, display: string | undefined) {
    if (!prompts[promptId]) return;
    update(promptId, { state: 'closed', outcome, display, error: undefined });
    flushSync();
  }

  async function send(promptId: string, body: Record<string, unknown>): Promise<boolean> {
    const prompt = prompts[promptId];
    if (!prompt || prompt.state !== 'open') return false;
    update(promptId, { state: 'sending', error: undefined });
    flushSync();
    const outcome = await tryRequest('sm:prompt-answer', {
      sessionManagerId: prompt.sessionId,
      promptId,
      ...body
    });
    if (outcome.ok) {
      // Closed for good by sm:prompt-closed, which carries what to show; until then it is not answerable again.
      return true;
    }
    // The backend's own reason is on its error reply (`code`), not the transport failure code.
    const payload = outcome.error.payload as { code?: unknown } | undefined;
    const code = typeof payload?.code === 'string' ? payload.code : undefined;
    if (code && GONE_CODES.has(code)) {
      if (prompts[promptId]?.state !== 'closed') update(promptId, { state: 'closed', outcome: code === 'answered' ? 'answered' : 'stopped' });
    } else {
      update(promptId, { state: 'open', error: outcome.error.message });
    }
    flushSync();
    return false;
  }

  return {
    /** Every prompt this page knows, by id. */
    get all(): Readonly<Record<string, ConsolePrompt>> {
      return prompts;
    },
    get(promptId: string): ConsolePrompt | undefined {
      return prompts[promptId];
    },
    opened,
    closed,
    /**
     * Answers a fields or credential prompt. `values` maps each field's name to what was typed; masked ones are passed
     * straight through and kept nowhere.
     */
    answer(promptId: string, values: Record<string, string>): Promise<boolean> {
      return send(promptId, { values });
    },
    /** Answers a choice prompt with the picked indexes. */
    choose(promptId: string, choices: number[]): Promise<boolean> {
      return send(promptId, { choices });
    },
    /** Esc / Ctrl+C at the prompt: the command stops, "Cancelled by user at the prompt." */
    cancel(promptId: string): Promise<boolean> {
      return send(promptId, { cancel: true });
    },
    /** Test seam. */
    resetForTest() {
      prompts = {};
    }
  };
}

export const consolePrompts = createConsolePromptStore();

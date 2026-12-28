/**
 * What the user typed into a terminal and its program never read, once the program has ended.
 *
 * In a terminal, a line typed while `sleep 2` runs is the shell's next line. Here the keys go to the program's own
 * terminal and used to vanish with it. The daemon decides what was unread and what may be shown
 * (`process:take-unread`, UnreadTyping.cs); this store only decides where the answer goes:
 *
 * - The command box of the pane is empty: the text goes into it, never run.
 * - It holds something, or got something before the answer came: it is left alone, and the text is offered on one line
 *   in the ended program's own block (UnreadTypingStrip), with "Put in command box" and "Copy".
 * - The daemon withheld it, because it may have been hidden input: the line says so and nothing more.
 *
 * In memory only, bounded, and never put in an execution, a layout row or a message to anyone.
 */
import { SvelteMap } from 'svelte/reactivity';
import { on } from '$lib/stores/messages';
import { appendToInput } from '$lib/utils/append-to-input';
import { processStore } from '$lib/stores/process.svelte';
import { desktopStore } from '$lib/stores/desktop.svelte';
import { centerFocus } from '$lib/stores/center-focus.svelte';
import { MAX_EDITED, type LeftOver } from '$lib/terminal/typing-queue';

/** Terminals typed into, and lines shown; the oldest go first past this many. */
export const MAX_UNREAD_ENTRIES = 64;

/** What the window kept for a program waits this long for the program's exit to be reported. */
const EXIT_WAIT_MS = 3_000;

/**
 * Who typed: this page. The daemon gives unread keys back to this id only, and once, so another window, a phone or an
 * agent never gets them. A reload is a new page: what was typed before it does not come back.
 */
export const TYPIST = crypto.randomUUID();

/** The terminal block the keys were typed in. */
export interface TypedBlock {
  executionId: string;
  processId: string;
  /** The desktop process whose pane holds the block; its command box is where the text belongs. */
  ownerProcessId: string | null;
  sessionManagerId?: string;
  /** The program's name, for the line. */
  program: string;
}

/** One line in an ended block. */
export interface UnreadLine {
  program: string;
  /** Empty when only withheld typing is to be told of. */
  text: string;
  withheld: boolean;
  ownerProcessId: string | null;
}

export interface UnreadTypingDeps {
  /** The answer, or null when the daemon could not be asked. */
  take(processId: string, typist: string, sessionManagerId?: string): Promise<{ text: string; withheld: boolean } | null>;
  /** The text in this pane's command box; null when the pane has none (a terminal tile, a page). */
  boxOf(ownerProcessId: string): string | null;
  setBox(ownerProcessId: string, value: string): void;
  /** The user asked for the text: the keyboard goes to the box. */
  focusBox(ownerProcessId: string): void;
  onExited(heard: (processId: string) => void): void;
}

function bounded<K, V>(map: Map<K, V>, key: K, value: V): void {
  map.delete(key);
  map.set(key, value);
  while (map.size > MAX_UNREAD_ENTRIES) {
    const oldest = map.keys().next().value;
    if (oldest === undefined) break;
    map.delete(oldest);
  }
}

export function createUnreadTyping(deps: UnreadTypingDeps) {
  interface Typed extends TypedBlock {
    /** The box held nothing when the program's end was first heard of. */
    boxWasEmpty?: boolean;
    asking?: boolean;
    /** The program's exit was reported: the answer to a question asked from now on is the last one. */
    exitHeard?: boolean;
    /** What the window still held for it (typing-queue.ts). It comes after what the program was given. */
    left?: LeftOver;
  }

  const typed = new Map<string, Typed>();
  const lines = new SvelteMap<string, UnreadLine>();
  let listening = false;

  /** Keys are on their way to a program. */
  function noteTyped(block: TypedBlock): void {
    if (!listening) {
      listening = true;
      deps.onExited((processId) => ended(processId, true));
    }
    const known = typed.get(block.processId);
    if (known) Object.assign(known, block);
    else bounded(typed, block.processId, { ...block });
  }

  /**
   * The program is over. `reported`: by its exit. Otherwise a refused key said so, which can be before the daemon has
   * collected what was unread; that question is asked again when the exit is reported.
   */
  function ended(processId: string, reported: boolean): void {
    const entry = typed.get(processId);
    if (!entry || (entry.exitHeard && reported)) return;
    entry.boxWasEmpty ??= entry.ownerProcessId !== null && deps.boxOf(entry.ownerProcessId) === '';
    if (reported) entry.exitHeard = true;
    if (!entry.asking) void ask(entry);
  }

  async function ask(entry: Typed): Promise<void> {
    entry.asking = true;
    const last = entry.exitHeard === true;
    const answer = await deps.take(entry.processId, TYPIST, entry.sessionManagerId).catch(() => null);
    entry.asking = false;
    if ((answer && (answer.text || answer.withheld)) || (last && entry.left)) {
      typed.delete(entry.processId);
      deliver(entry, (answer?.text ?? '') + (entry.left?.text ?? ''), answer?.withheld === true || entry.left?.withheld === true);
    } else if (last) {
      typed.delete(entry.processId);
    } else if (entry.exitHeard) {
      await ask(entry);
    } else if (entry.left) {
      // Its host knows no such program: no exit may ever be reported.
      setTimeout(() => ended(entry.processId, true), EXIT_WAIT_MS);
    }
  }

  function deliver(entry: Typed, typedText: string, withheld: boolean): void {
    // The Enter of the last line would leave an empty line at the prompt; it is never pressed for the user.
    const text = typedText.replace(/\n+$/, '');
    const owner = entry.ownerProcessId;
    const toBox = text !== '' && text.length <= MAX_EDITED && owner !== null && entry.boxWasEmpty === true && deps.boxOf(owner) === '';
    if (toBox) deps.setBox(owner, text);
    if (withheld || (text && !toBox)) {
      bounded(lines, entry.executionId, { program: entry.program, text: toBox ? '' : text, withheld, ownerProcessId: owner });
    }
  }

  /** Keys that never left the window, for a program that is over: they join what it did not read. */
  function kept(processId: string, left: LeftOver): void {
    const entry = typed.get(processId);
    if (entry) entry.left = left;
  }

  /** Keys held for a program that never started. How it would have read them is unknown, so they are not shown. */
  function neverSent(block: Omit<TypedBlock, 'processId'>): void {
    bounded(lines, block.executionId, { program: block.program, text: '', withheld: true, ownerProcessId: block.ownerProcessId });
  }

  /** Whether the line's pane has a command box to put the text in. One that is too long for a text box can be copied. */
  function canPut(line: UnreadLine): boolean {
    return line.text.length <= MAX_EDITED && line.ownerProcessId !== null && deps.boxOf(line.ownerProcessId) !== null;
  }

  /** "Put in command box": after what it holds. Nothing is run, however many lines there are. */
  function put(executionId: string): void {
    const line = lines.get(executionId);
    const box = line?.ownerProcessId ? deps.boxOf(line.ownerProcessId) : null;
    if (!line?.ownerProcessId || !line.text || box === null) return;
    deps.setBox(line.ownerProcessId, appendToInput(box, line.text));
    if (line.withheld) lines.set(executionId, { ...line, text: '' });
    else lines.delete(executionId);
    deps.focusBox(line.ownerProcessId);
  }

  return {
    noteTyped, ended, kept, neverSent, canPut, put,
    lineOf: (executionId: string): UnreadLine | undefined => lines.get(executionId),
    close: (executionId: string): void => { lines.delete(executionId); },
    /** Test seam. */
    reset(): void { typed.clear(); lines.clear(); }
  };
}

export const unreadTyping = createUnreadTyping({
  async take(processId, typist, sessionManagerId) {
    const answer = await processStore.takeUnread(processId, typist, sessionManagerId);
    return answer.ok ? { text: answer.value.text ?? '', withheld: answer.value.withheld === true } : null;
  },
  boxOf: (processId) => desktopStore.commandBoxOf(processId)?.text ?? null,
  setBox: (processId, value) => desktopStore.setInputOf(processId, value),
  focusBox: (processId) => { centerFocus.request(desktopStore.commandBoxOf(processId)?.desktopId); },
  onExited: (heard) => { on<{ processId: string }>('process:exited', (payload) => heard(payload.processId)); }
});

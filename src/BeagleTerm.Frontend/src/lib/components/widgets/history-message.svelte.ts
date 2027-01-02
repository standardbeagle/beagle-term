import { tick } from 'svelte';
import { type Plan, type Texts, leads, reword } from './history-edit';
import { pieceKey } from './history-split';

/** Writing a new message for a commit of the draft. */
export function createMessageEditor(history: {
  readonly canEdit: boolean;
  readonly plan: Plan;
  /** Every commit by its name, newest first. */
  readonly order: string[];
  readonly texts: Texts;
  /** The message the commit has on the branch. */
  original: (hash: string) => string;
  onLeave: (hash: string) => void;
  /** The plan with the new message; null when nothing changed. */
  onSave: (plan: Plan | null, hash: string) => void;
}) {
  /** The message being written. It stays open, whatever else is selected, until it is saved or left. */
  let writing = $state<string | null>(null);
  /** A message being written was started from the old one: saving it would undo a joined one. */
  let writingAs = $state('');
  const writingNow = $derived(writing !== null && history.order.includes(writing) && pieceKey(history.plan, writing) === writingAs);
  /** Not cleared with `writing`: the text field reads it once more after its last input. */
  let written = $state('');
  let messageField = $state<HTMLTextAreaElement | null>(null);
  const canWrite = (hash: string): boolean => history.canEdit && leads(history.plan, hash) && history.texts.message(hash) !== null;

  async function write(hash: string): Promise<void> {
    if (!canWrite(hash)) return;
    // One at a time: what is written already is not thrown away for another commit.
    if (!writingNow) {
      writing = hash;
      writingAs = pieceKey(history.plan, hash);
      written = history.texts.message(hash)!;
    }
    await tick();
    messageField?.focus();
  }

  function stopWriting(): void {
    const hash = writing;
    writing = null;
    if (hash) history.onLeave(hash);
  }

  function saveMessage(): void {
    if (!writing || !writingNow || !history.canEdit || !written.trim()) return;
    const hash = writing;
    const original = history.original(hash);
    const next = reword(history.plan, hash, written, original);
    stopWriting();
    history.onSave(next, hash);
  }

  function onMessageKeydown(event: KeyboardEvent): void {
    if (event.key === 'Escape') stopWriting();
    else if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) saveMessage();
    else return;
    event.preventDefault();
    event.stopPropagation();
  }

  return {
    get writing() { return writing; },
    get writingNow() { return writingNow; },
    get written() { return written; },
    set written(value) { written = value; },
    get field() { return messageField; },
    set field(value) { messageField = value; },
    canWrite, write, stopWriting, saveMessage, onMessageKeydown
  };
}

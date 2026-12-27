/**
 * Files dropped on or pasted into a terminal on the desktop: each goes to that terminal's host, and its path is typed at the
 * prompt once it is whole (docs/design/file-transfer.md; the states are tests/Statewalk/models/window/terminal-file.kdl).
 *
 * Held per terminal and not in its component, which goes when the terminal is moved or another pane comes to the front: an upload
 * goes on, and the path is typed when the terminal is drawn again. A program that ended gets nothing, and its files are given up.
 */
import { flushSync } from 'svelte';
import { on } from '$lib/stores/messages';
import { notificationStore } from '$lib/stores/notifications.svelte';
import { tryRequest } from '$lib/stores/rpc';
import { DAEMON_RESTARTED_CODE } from '$lib/utils/pty-attach';
import { insertTextFor, type TryRequest } from '$lib/utils/host-file-transfer';
import { ChatAttachments } from './chat-attachments.svelte';

export interface TerminalFilesDeps {
  tryRequest: TryRequest;
  notify(title: string, body: string): void;
  /** Calls back with the id of each program that ended. */
  onEnded(ended: (processId: string) => void): void;
}

/** Puts text at a terminal's prompt. */
type TypeText = (text: string) => void;

export function createTerminalFiles(deps: TerminalFilesDeps) {
  /** `places`: where the terminal is drawn now, each with its way to the prompt. More than one while it moves; the last one types. */
  interface Entry { files: ChatAttachments; places: { type: TypeText }[] }
  const held = new Map<string, Entry>();
  let listening = false;

  /** Types what is whole. A file that failed stays with its Retry, and is typed by itself when it arrives. */
  function typeComplete(entry: Entry): void {
    const place = entry.places.at(-1);
    if (!place || entry.files.sending) return;
    const files = entry.files.takeComplete();
    if (files.length) place.type(insertTextFor(files));
  }

  function entryOf(terminalId: string): Entry {
    if (!listening) {
      listening = true;
      deps.onEnded(ended);
    }
    let entry = held.get(terminalId);
    if (!entry) {
      const files = new ChatAttachments(deps.tryRequest);
      const made: Entry = { files, places: [] };
      files.settled = () => typeComplete(made);
      held.set(terminalId, (entry = made));
    }
    return entry;
  }

  function ended(terminalId: string): void {
    const entry = held.get(terminalId);
    if (!entry) return;
    held.delete(terminalId);
    entry.places = [];
    entry.files.clear();
  }

  return {
    /** The files on their way to a terminal: made when first asked for, and the same ones from then on. */
    of: (terminalId: string): ChatAttachments => entryOf(terminalId).files,

    /** The terminal is drawn, and `type` reaches its prompt. What arrived meanwhile is typed now. Returns what ends that. */
    shown(terminalId: string, type: TypeText): () => void {
      const entry = entryOf(terminalId);
      const place = { type };
      entry.places.push(place);
      typeComplete(entry);
      return () => { entry.places = entry.places.filter((p) => p !== place); };
    },

    /** The session manager that reaches the terminal now: another one after its host was connected again. */
    routed(terminalId: string, sessionManagerId: string): void {
      const entry = held.get(terminalId);
      if (entry) entry.files.sessionManagerId = sessionManagerId;
    },

    /**
     * Sends files to the host of a terminal. Never to another one: without a session manager nothing is sent, and the user is told.
     * A page cannot read a folder: `folders` says how many were left out.
     */
    attach(terminalId: string | null | undefined, sessionManagerId: string | null | undefined, files: readonly File[], folders = 0): void {
      if (folders) deps.notify('Folders are not attached', 'Drop a folder on a directory listing to copy it to the host.');
      if (!files.length) return;
      if (!terminalId || !sessionManagerId) {
        deps.notify(files.length === 1 ? 'Could not attach the file' : 'Could not attach the files', 'This terminal is not connected to its host yet.');
        return;
      }
      const { files: list } = entryOf(terminalId);
      list.sessionManagerId = sessionManagerId;
      list.add(files);
    },

    /** Files that lay beside a pasted text, which was typed: the picture of what was copied. None takes the last offer back. */
    offer(terminalId: string | null | undefined, sessionManagerId: string | null | undefined, files: readonly File[]): void {
      if (!terminalId || !sessionManagerId || (!files.length && !held.has(terminalId))) return;
      const { files: list } = entryOf(terminalId);
      list.sessionManagerId = sessionManagerId;
      list.offer(files);
    },

    /** The program ended or the console was closed: its files are given up. For an end that no message to the window tells of. */
    ended
  };
}

export const terminalFiles = createTerminalFiles({
  tryRequest,
  notify: (title, body) => notificationStore.showToast(title, body, 'error'),
  onEnded(ended) {
    const over = (ids: readonly (string | undefined)[]) => {
      for (const id of ids) if (id) ended(id);
      flushSync();
    };
    for (const type of ['process:exited', 'process:killed']) on<{ processId?: string }>(type, (p) => over([p?.processId]));
    // The end of a terminal another window holds: only that window hears process:exited.
    on<{ processId?: string; gone?: boolean }>('process:activity', (p) => { if (p?.gone) over([p.processId]); });
    on<{ processIds?: string[]; reason?: string }>('process:interrupted', (p) => {
      if (p?.reason === DAEMON_RESTARTED_CODE) over(p.processIds ?? []);
    });
  }
});

/**
 * Files on the phone (DESIGN.md "Files"): attach a file to a terminal — it is put on the terminal's host and its path
 * typed at the prompt, as a file pasted or dropped into a terminal is on the desktop — send one to the computer
 * without typing anything, and save a file from the terminal's host to the phone (`device-download.ts`). One mechanism with the desktop
 * (`$lib/utils/host-file-transfer`): the host decides where a file goes, how its path is typed, and what a path a
 * terminal printed means.
 *
 * Everything here needs the device's Transfer files scope (`files`, off until the user turns it on in Settings ›
 * Remote access). Typing the path is TYPING: it goes through the terminal view's own `keys` (`screen:input`, or
 * `screen:inputAny` with Full terminal), so the session server holds it to the same rules as any key the phone sends
 * — an agent's terminal, never a secret prompt, never beside an unsent line at the computer. When it refuses, the file
 * is still on the computer and the sheet says where.
 */
import { flushSync } from 'svelte';
import { formatBytes } from '$lib/utils/format-bytes';
import { count } from '$lib/utils/formats.svelte';
import type { RpcOptions, RpcOutcome } from '$lib/stores/rpc';
import {
  attachToHost,
  insertTextFor,
  TransferError,
  type AttachedFile,
  type TryRequest
} from '$lib/utils/host-file-transfer';
import type { SaveFile } from './device-download';
import { grewNote } from '$lib/utils/transfer-note';
import type { MobileTransport } from './transport';
import { holdUpdates } from './update-holds';

/** The device scope for file transfer (the web host's `DeviceGate.Files`). */
export const FILES_SCOPE = 'files';

export interface FileTransferStatus {
  kind: 'busy' | 'done' | 'error';
  text: string;
  /** Where the files went, when they did. */
  paths?: string[];
  /** Stops it, while it is busy and can be stopped. */
  cancel?: () => void;
  /** Types the paths at the prompt after all, when that was refused. */
  typePaths?: () => void;
}

export interface FileTransferTarget {
  processId: string;
  /** The host's route id, or null for this computer. */
  sessionManagerId: string | null;
}

export interface FileTransferDeps {
  /**
   * Types text at the terminal's prompt the way the view's key bar does; resolves to whether it was typed. `onTyped` runs
   * when it goes in, also when that is only after the user's "Type anyway".
   */
  type(text: string, onTyped: () => void): Promise<boolean>;
  save?: SaveFile;
}

/** The phone's words for a transfer that did not happen. */
export function transferRefusalText(err: unknown): string {
  const code = err instanceof TransferError ? err.code : null;
  switch (code) {
    case 'forbidden':
      return 'This phone may not transfer files. Turn on “Transfer files” for it in BeagleTerm › Settings › Remote access on your computer.';
    case 'too-large':
      return 'BeagleTerm on that computer is older and takes files up to 50 MB. Update it to send larger ones.';
    case 'not-found':
      return 'There is no such file on that computer.';
    case 'too-old':
      return 'BeagleTerm on that computer is too old to transfer files. Update it to use this.';
    case 'limit':
      return 'Too many transfers at once. Try again in a moment.';
    default:
      return err instanceof Error && err.message ? err.message : 'It could not be transferred.';
  }
}

/** How far a file is: its share once there is one to tell, and its sizes. */
function progressText(sent: number, total: number): string {
  if (total <= 0) return '';
  return `${count(Math.floor((sent / total) * 100))}% of ${formatBytes(total)}`;
}

export function createFileTransfer(
  transport: MobileTransport,
  target: () => FileTransferTarget,
  scopes: () => readonly string[],
  deps: FileTransferDeps
) {
  let status = $state<FileTransferStatus | null>(null);
  let getting: AbortController | null = null;

  const tryRequest: TryRequest = <T>(method: string, payload?: Record<string, unknown>, options?: RpcOptions) =>
    transport.request<T>(method, payload, options) as Promise<RpcOutcome<T>>;
  const route = (): Record<string, unknown> => {
    const sm = target().sessionManagerId;
    return sm ? { sessionManagerId: sm } : {};
  };
  // A transfer in flight holds an automatic update off (`app-update.ts`): a reload would cut it short.
  let releaseHold: (() => void) | null = null;
  const set = (next: FileTransferStatus | null) => {
    status = next;
    if (next?.kind === 'busy') releaseHold ??= holdUpdates();
    else {
      releaseHold?.();
      releaseHold = null;
    }
    flushSync();
  };
  const allowed = (): boolean => {
    if (scopes().includes(FILES_SCOPE)) return true;
    set({ kind: 'error', text: transferRefusalText(new TransferError('', 'forbidden')) });
    return false;
  };

  async function put(files: readonly File[]): Promise<AttachedFile[]> {
    const done: AttachedFile[] = [];
    for (const [i, file] of files.entries()) {
      set({ kind: 'busy', text: files.length > 1 ? `Sending ${file.name} (${i + 1} of ${files.length})…` : `Sending ${file.name}…` });
      done.push(
        await attachToHost(file, file.name, route(), tryRequest, {
          onProgress: (sent, total) => {
            if (total > 512 * 1024) set({ kind: 'busy', text: `Sending ${file.name}… ${Math.floor((sent / total) * 100)}%` });
          }
        })
      );
    }
    return done;
  }

  /** Types where the files went. Refused, that can be tried again from the status line: another send may take the place of its "Type anyway". */
  async function typePaths(attached: AttachedFile[]): Promise<boolean> {
    const paths = attached.map((a) => a.path);
    const many = attached.length > 1;
    set({ kind: 'busy', text: many ? 'Typing their paths…' : 'Typing its path…', paths });
    // The line saying the path is not typed yet; when it goes in later, only that line is replaced, never another transfer's.
    let notYet: FileTransferStatus | null = null;
    const typed = await deps.type(insertTextFor(attached), () => {
      if (notYet && status !== notYet) return;
      set({ kind: 'done', text: many ? 'Attached. Their paths are at the prompt.' : 'Attached. Its path is at the prompt.', paths });
    });
    if (!typed) {
      set({
        kind: 'error',
        text: many ? 'Sent to the computer, but their paths are not typed here yet.' : 'Sent to the computer, but its path is not typed here yet.',
        paths,
        typePaths: () => void typePaths(attached)
      });
      notYet = status;
    }
    return typed;
  }

  return {
    get status(): FileTransferStatus | null {
      return status;
    },
    get allowed(): boolean {
      return scopes().includes(FILES_SCOPE);
    },

    /** Puts the files on the terminal's computer and types their paths at its prompt. */
    async attach(files: readonly File[]): Promise<boolean> {
      if (!files.length || !allowed()) return false;
      let attached: AttachedFile[];
      try {
        attached = await put(files);
      } catch (err) {
        set({ kind: 'error', text: transferRefusalText(err) });
        return false;
      }
      return typePaths(attached);
    },

    /** Puts the files on the terminal's computer and says where, typing nothing. */
    async upload(files: readonly File[]): Promise<AttachedFile[] | null> {
      if (!files.length || !allowed()) return null;
      try {
        const attached = await put(files);
        set({ kind: 'done', text: attached.length > 1 ? 'Sent. They are on the computer at:' : 'Sent. It is on the computer at:', paths: attached.map((a) => a.path) });
        return attached;
      } catch (err) {
        set({ kind: 'error', text: transferRefusalText(err) });
        return null;
      }
    },

    /**
     * Saves a file from the terminal's computer to the phone. `path` may be as the terminal printed it: the computer
     * resolves it from where the terminal's programs are working. Any size: the browser's download manager writes it.
     */
    async download(path: string): Promise<boolean> {
      const p = path.trim();
      if (!p || !allowed()) return false;
      // Another save may still run: it goes on, and this one takes the status line until it ends.
      const stop = (getting = new AbortController());
      const shown = () => getting === stop || getting === null;
      const busy = (text: string) => { if (shown()) set({ kind: 'busy', text, cancel: () => stop.abort() }); };
      busy(`Getting ${p}…`);
      try {
        const file = await (deps.save ?? transport.saveFile)({ path: p, ...target() }, {
          signal: stop.signal,
          onProgress: (sent, total, name) => busy(`Saving ${name}… ${progressText(sent, total)}`)
        });
        if (shown()) set({ kind: 'done', text: `${file.name} was sent to your browser's downloads (${formatBytes(file.size)}); its list shows when it is complete. ${grewNote(file.asOf)}`.trim() });
        return true;
      } catch (err) {
        if (!shown()) return false;
        if (err instanceof TransferError && err.code === 'cancelled') set({ kind: 'done', text: 'Cancelled.' });
        else set({ kind: 'error', text: transferRefusalText(err) });
        return false;
      } finally {
        if (getting === stop) getting = null;
      }
    },

    dismiss(): void {
      set(null);
    }
  };
}

export type FileTransferStore = ReturnType<typeof createFileTransfer>;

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
  giveUpUpload,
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
  /** Goes on with the files that are not sent yet, where the last try stopped. */
  retry?: () => void;
  /** Types the paths at the prompt after all, when that was refused or not every file was sent. */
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

/** Files on their way to the terminal's computer, as one send. */
interface Sending {
  /** Not there yet, the current one first. */
  left: File[];
  sent: AttachedFile[];
  /** The current file's upload on the host: a retry goes on with it. */
  upload: { uploadId: string | null };
  /** How much of the current file is there, as the status line says it, or ''. */
  share: string;
  /** The host does not answer at the moment. */
  waiting: boolean;
  /** Whether their paths are typed at the prompt once all are there. */
  type: boolean;
  stop: AbortController;
  /** The try that is running, or null: it stopped, and waits for a retry. */
  running: Promise<boolean> | null;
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
  let sending: Sending | null = null;
  /** Transfers that run, whichever of them the status line shows. */
  let running = 0;

  const tryRequest: TryRequest = <T>(method: string, payload?: Record<string, unknown>, options?: RpcOptions) =>
    transport.request<T>(method, payload, options) as Promise<RpcOutcome<T>>;
  const route = (): Record<string, unknown> => {
    const sm = target().sessionManagerId;
    return sm ? { sessionManagerId: sm } : {};
  };
  // A transfer in flight holds an automatic update off (`app-update.ts`): a reload would cut it short.
  let releaseHold: (() => void) | null = null;
  const holdWhileBusy = () => {
    if (running > 0 || status?.kind === 'busy') releaseHold ??= holdUpdates();
    else {
      releaseHold?.();
      releaseHold = null;
    }
  };
  const set = (next: FileTransferStatus | null) => {
    status = next;
    holdWhileBusy();
    flushSync();
  };
  const allowed = (): boolean => {
    if (scopes().includes(FILES_SCOPE)) return true;
    set({ kind: 'error', text: transferRefusalText(new TransferError('', 'forbidden')) });
    return false;
  };

  /**
   * Sends files. Chosen while others are on their way, they join them, but never a send that is being cancelled. After a send that
   * stopped they take the place of what it did not send, and what it did send is typed or shown with them.
   */
  function send(files: readonly File[], type: boolean): Promise<boolean> {
    if (sending?.running && !sending.stop.signal.aborted) {
      sending.left.push(...files);
      tell(sending);
      return sending.running;
    }
    const sent = sending && !sending.running ? [...sending.sent] : [];
    forgetStopped();
    sending = { left: [...files], sent, upload: { uploadId: null }, share: '', waiting: false, type, stop: new AbortController(), running: null };
    return start(sending);
  }

  function start(job: Sending): Promise<boolean> {
    job.stop = new AbortController();
    job.share = '';
    job.waiting = false;
    return (job.running = run(job));
  }

  /** A send that stopped and is not tried again: what the host has of its current file is given up. */
  function forgetStopped(): void {
    if (!sending || sending.running) return;
    if (sending.upload.uploadId) giveUpUpload(sending.upload.uploadId, route(), tryRequest);
    sending = null;
  }

  /** Says how a send is doing. A save that is started meanwhile has the status line until it ends. */
  function tell(job: Sending): void {
    if (getting || sending !== job) return;
    // The host's answer to what is on its way can take a while.
    if (job.stop.signal.aborted) return set({ kind: 'busy', text: 'Cancelling…' });
    const all = job.sent.length + job.left.length;
    const name = all > 1 ? `${job.left[0].name} (${job.sent.length + 1} of ${all})` : job.left[0].name;
    set({
      kind: 'busy',
      text: job.waiting ? `Waiting for the connection to send ${name}…` : `Sending ${name}…${job.share}`,
      cancel: () => {
        job.stop.abort();
        tell(job);
      }
    });
  }

  async function run(job: Sending): Promise<boolean> {
    running++;
    try {
      while (job.left.length) {
        const file = job.left[0];
        tell(job);
        const attached = await attachToHost(file, file.name, route, tryRequest, {
          signal: job.stop.signal,
          resume: job.upload,
          onProgress: (sent, total) => {
            if (total <= 512 * 1024) return;
            job.share = ` ${Math.floor((sent / total) * 100)}%`;
            tell(job);
          },
          onWaiting: (waiting) => {
            job.waiting = waiting;
            tell(job);
          }
        });
        job.sent.push(attached);
        job.left.shift();
        job.upload = { uploadId: null };
        job.share = '';
      }
    } catch (err) {
      stopped(job, err);
      return false;
    } finally {
      running--;
      holdWhileBusy();
    }
    sending = null;
    if (job.type) return typePaths(job.sent);
    set({ kind: 'done', text: job.sent.length > 1 ? 'Sent. They are on the computer at:' : 'Sent. It is on the computer at:', paths: job.sent.map((a) => a.path) });
    return true;
  }

  /** Cancelled or failed: says so, and what is on the computer already. */
  function stopped(job: Sending, err: unknown): void {
    job.running = null;
    // Cancelled, and other files were chosen since: the line is theirs.
    if (sending !== job) return;
    const there = job.sent.length
      ? { paths: job.sent.map((a) => a.path), ...(job.type ? { typePaths: () => { forgetStopped(); void typePaths(job.sent); } } : {}) }
      : {};
    const already = job.sent.length ? ' Already on the computer:' : '';
    const code = err instanceof TransferError ? err.code : null;
    if (code === 'cancelled') {
      sending = null;
      set({ kind: 'done', text: `Cancelled.${already}`, ...there });
      return;
    }
    const failed = job.left[0].name;
    const notSent = job.left.length > 1 ? `${failed} and ${job.left.length - 1} more were not sent.` : `${failed} was not sent.`;
    // The browser can't read this one any more: only the others can still be sent.
    if (code === 'changed') job.left.shift();
    if (!job.left.length) sending = null;
    set({
      kind: 'error',
      text: `${notSent} ${transferRefusalText(err)}${already}`,
      ...there,
      ...(job.left.length ? { retry: () => { if (sending === job && !job.running) void start(job); } } : {})
    });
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

    /** Puts the files on the terminal's computer and types their paths at its prompt. Resolves to whether they were typed. */
    async attach(files: readonly File[]): Promise<boolean> {
      return files.length > 0 && allowed() && send(files, true);
    },

    /** Puts the files on the terminal's computer and says where, typing nothing. */
    async upload(files: readonly File[]): Promise<boolean> {
      return files.length > 0 && allowed() && send(files, false);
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
      // A send that stopped keeps the line: its Retry is nowhere else.
      const shown = () => (getting === stop || getting === null) && (!sending || sending.running !== null);
      const busy = (text: string) => { if (shown()) set({ kind: 'busy', text, cancel: () => stop.abort() }); };
      forgetStopped();
      busy(`Getting ${p}…`);
      running++;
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
        running--;
        holdWhileBusy();
      }
    },

    dismiss(): void {
      forgetStopped();
      set(null);
    }
  };
}

export type FileTransferStore = ReturnType<typeof createFileTransfer>;

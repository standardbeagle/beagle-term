/**
 * The files attached to a chat's next message, to the answer to a question or to new work (docs/design/file-transfer.md; the states are
 * tests/Statewalk/models/window/chat-attachment.kdl). Each goes to the host the agent runs on, one after the other, and the
 * message or answer is sent only when all of them are complete.
 *
 * On the chat's session, not the component: a desktop switch or a move to another pane shows the same list, and an upload goes on.
 */
import { flushSync } from 'svelte';
import { attachToHost, giveUpUpload, TransferError, type AttachedFile, type TryRequest } from '$lib/utils/host-file-transfer';
import { formatBytes } from '$lib/utils/format-bytes';
import { isOfKind, kindWords } from '$lib/utils/file-kinds';

export interface ChatAttachment {
  readonly id: string;
  readonly name: string;
  readonly size: number;
  /** `reconnecting`: the host does not answer, and the upload goes on when it does. */
  state: 'waiting' | 'sending' | 'reconnecting' | 'complete' | 'failed';
  sent: number;
  error: string | null;
  /** Where it is on the agent's host, once complete. */
  file: AttachedFile | null;
}

/** The question (or the new work) the files are attached to, and the way to its host now: a reconnect can change it. */
export interface QuestionTarget {
  readonly for: string;
  /** The kinds of file it asks for (none: any); absent when it asks for none. */
  readonly kinds?: readonly string[];
  route(): Record<string, unknown>;
  /** Told whether there are files on it now. */
  held?(some: boolean): void;
}

interface Source {
  file: File;
  upload: { uploadId: string | null };
  stop: AbortController | null;
  /** What it is sent for, and where: `retarget` can name another host while the last one is still to be told. */
  question: QuestionTarget | null;
}

/** As many as an answer or new work carries (`AnswerFiles.MaxFiles` in the session server). */
const MAX_ANSWER_FILES = 32;

export class ChatAttachments {
  items: ChatAttachment[] = $state([]);
  /** Files that lay on the clipboard beside a pasted text: offered, not taken. */
  offered: File[] = $state.raw([]);
  /** Why something was not taken, or why the message waits. */
  note: string | null = $state(null);
  /** The note of the last {@link add}: what it did not take. */
  #leftOut: string | null = null;
  /** The session manager of the chat's agent; null is this computer's. Set by the chat; another one after a reconnect. */
  sessionManagerId: string | null = null;
  /** Asked for every request, where nothing that is drawn keeps `sessionManagerId` right: a terminal's files go on without it. */
  manager: (() => string | null | undefined) | null = null;
  /** The chat closes only to open again on the same agent (`restartChat`): `clear` leaves the files. */
  kept = false;
  /** Told when no file is on its way any more: each is complete, failed or gone. */
  settled: (() => void) | null = null;

  /** The page's own files, by item id. Not reactive: nothing draws them. */
  #sources = new Map<string, Source>();
  #sending = false;
  /** Where the files are that went with a message from this page. */
  #gave = new Set<string>();
  #tryRequest: TryRequest;
  #question: QuestionTarget | null;

  constructor(tryRequest: TryRequest, question: QuestionTarget | null = null) {
    this.#tryRequest = tryRequest;
    this.#question = question;
  }

  /** Why the message cannot go yet, or null. */
  get blocked(): string | null {
    const failed = this.items.filter((i) => i.state === 'failed').length;
    if (failed) return failed === 1 ? 'A file was not sent. Retry or remove it first.' : `${failed} files were not sent. Retry or remove them first.`;
    const going = this.items.filter((i) => i.state !== 'complete').length;
    if (going) return going === 1 ? 'Waiting for a file to arrive.' : `Waiting for ${going} files to arrive.`;
    return null;
  }

  /** The kinds of file the question asks for (none: any), or undefined when it asks for none. */
  get kinds(): readonly string[] | undefined {
    return this.#question?.kinds;
  }

  add(dropped: readonly File[], folders = 0): void {
    const kinds = this.kinds ?? [];
    const files = dropped.filter((f) => isOfKind(kinds, f));
    const left = folders ? ['Folders cannot be attached. Drop a folder on a file listing to copy it.'] : [];
    const room = this.#question ? MAX_ANSWER_FILES - this.items.length : files.length;
    if (files.length > room) left.push(`At most ${MAX_ANSWER_FILES} files can be attached. The others were not.`);
    const other = dropped.filter((f) => !files.includes(f)).map((f) => f.name || 'file');
    if (other.length) left.push(`This question takes ${kindWords(kinds)}. Not attached: ${other.join(', ')}.`);
    this.note = this.#leftOut = left.join(' ') || null;
    for (const file of files.slice(0, room)) {
      const id = crypto.randomUUID();
      this.#sources.set(id, { file, upload: { uploadId: null }, stop: null, question: this.#question });
      this.items.push({ id, name: file.name || 'file', size: file.size, state: 'waiting', sent: 0, error: null, file: null });
    }
    this.#told();
    void this.#sendAll();
  }

  offer(files: readonly File[]): void {
    this.offered = [...files];
  }

  takeOffer(): void {
    const files = this.offered;
    this.offered = [];
    this.add(files);
  }

  /** Cancels a file on its way, or takes a complete one off the message and off the host. */
  remove(id: string): void {
    this.items = this.items.filter((i) => i.id !== id);
    this.note = null;
    this.#drop(id);
    this.#told();
  }

  /** They go to another host: each is given up where it was, and sent anew from the start. */
  retarget(question: QuestionTarget): void {
    this.#question = question;
    this.note = null;
    for (const item of this.items) {
      const source = this.#sources.get(item.id);
      if (!source) continue;
      this.#drop(item.id);
      this.#sources.set(item.id, { file: source.file, upload: { uploadId: null }, stop: null, question });
      Object.assign(item, { state: 'waiting', sent: 0, error: null, file: null });
    }
    void this.#sendAll();
  }

  retry(id: string): void {
    const item = this.items.find((i) => i.id === id);
    if (item?.state !== 'failed') return;
    item.state = 'waiting';
    item.error = null;
    this.note = null;
    void this.#sendAll();
  }

  /** The files for the message that is sent now, which are then the message's; null while one of them is not complete. */
  take(): AttachedFile[] | null {
    if (this.blocked) return null;
    for (const i of this.items) if (i.file) this.#gave.add(i.file.path);
    const files = this.items.flatMap((i) => (i.file ? [{ ...i.file, name: i.name }] : []));
    this.items = [];
    this.offered = [];
    this.note = null;
    this.#sources.clear();
    return files;
  }

  /** The user gave the agent this very file with a message, so reading it needs no other yes. */
  gave(path: unknown): boolean {
    return typeof path === 'string' && this.#gave.has(path);
  }

  /** Whether a file is on its way, or waits for its turn. */
  get sending(): boolean {
    return this.items.some((i) => i.state !== 'complete' && i.state !== 'failed');
  }

  /** The complete files, which are then the caller's. One that failed holds none of the others back, and stays with its Retry. */
  takeComplete(): AttachedFile[] {
    const whole = this.items.filter((i) => i.file);
    for (const item of whole) this.#sources.delete(item.id);
    this.items = this.items.filter((i) => !i.file);
    return whole.map((i) => ({ ...i.file!, name: i.name }));
  }

  /** The uploads of the files that are complete, for an answer: it carries these, never a path. */
  uploads(): string[] {
    return this.items.flatMap((i) => (i.state === 'complete' ? [this.#sources.get(i.id)?.upload.uploadId ?? []].flat() : []));
  }

  /** An answer took these uploads: they are the agent's, and nothing here takes them away any more. */
  given(uploadIds: readonly string[]): void {
    const gone = new Set([...this.#sources].filter(([, s]) => uploadIds.includes(s.upload.uploadId ?? '')).map(([id]) => id));
    for (const id of gone) this.#sources.delete(id);
    this.items = this.items.filter((i) => !gone.has(i.id));
    this.note = null;
    this.#told();
  }

  /** The chat or the question was closed: what was not sent is given up. */
  clear(): void {
    if (this.kept) return;
    const ids = [...this.#sources.keys()];
    this.items = [];
    this.offered = [];
    this.note = null;
    for (const id of ids) this.#drop(id);
    this.#told();
  }

  #told(): void {
    this.#question?.held?.(this.items.length > 0);
  }

  #route(question: QuestionTarget | null): Record<string, unknown> {
    if (question) return question.route();
    const sessionManagerId = this.manager?.() ?? this.sessionManagerId;
    return sessionManagerId ? { sessionManagerId } : {};
  }

  #drop(id: string): void {
    const source = this.#sources.get(id);
    this.#sources.delete(id);
    if (!source) return;
    // A running upload gives itself up when it is stopped.
    if (source.stop) source.stop.abort();
    else if (source.upload.uploadId) giveUpUpload(source.upload.uploadId, this.#route(source.question), this.#tryRequest);
  }

  async #sendAll(): Promise<void> {
    if (this.#sending) return;
    this.#sending = true;
    try {
      for (let next = this.#next(); next; next = this.#next()) await this.#send(next);
    } finally {
      this.#sending = false;
    }
    this.settled?.();
  }

  #next(): ChatAttachment | undefined {
    return this.items.find((i) => i.state === 'waiting');
  }

  async #send(item: ChatAttachment): Promise<void> {
    const source = this.#sources.get(item.id);
    if (!source) return;
    const stop = (source.stop = new AbortController());
    // Removed meanwhile: nothing here is shown any more.
    const change = (apply: () => void) => {
      if (this.#sources.get(item.id) !== source) return;
      apply();
      flushSync();
    };
    item.state = 'sending';
    try {
      const file = await attachToHost(source.file, item.name, () => this.#route(source.question), this.#tryRequest, {
        signal: stop.signal,
        resume: source.upload,
        ...(source.question ? { forQuestion: source.question.for } : {}),
        onProgress: (sent) => change(() => { item.sent = sent; }),
        onWaiting: (waiting) => change(() => { item.state = waiting ? 'reconnecting' : 'sending'; })
      });
      source.stop = null;
      if (this.#sources.get(item.id) !== source) {
        // Removed as the last answer came in.
        if (source.upload.uploadId) giveUpUpload(source.upload.uploadId, this.#route(source.question), this.#tryRequest);
        return;
      }
      change(() => {
        item.file = file;
        item.sent = item.size;
        item.state = 'complete';
        // What was not taken stays said; that the message waits is over.
        if (!this.blocked && this.note !== this.#leftOut) this.note = null;
      });
    } catch (err) {
      source.stop = null;
      change(() => {
        item.state = 'failed';
        item.error = failureText(err);
      });
    }
  }
}

function failureText(err: unknown): string {
  if (err instanceof TransferError && err.code === 'too-large') {
    return 'BeagleTerm on that computer is older and takes files up to 50 MB. Update it to send larger ones.';
  }
  return err instanceof Error && err.message ? err.message : 'It could not be sent.';
}

/** A file's own name for a line of a message: one line, without what would end the quotes around it. */
function quotedName(name: string): string {
  const plain = name.replace(/[\p{C}\p{Zl}\p{Zp}"]/gu, ' ').trim();
  const signs = [...plain];   // whole characters: half of one is no text any more
  return `"${signs.length > 120 ? `${signs.slice(0, 119).join('')}…` : plain}"`;
}

/** The message as the agent gets it: what the user wrote, then where each attached file is on the agent's host. */
export function messageWithFiles(text: string, files: readonly AttachedFile[]): string {
  if (!files.length) return text;
  const list = ['Attached files:', ...files.map((f) => `- ${f.path} (${quotedName(f.name)}, ${formatBytes(f.bytes)})`)].join('\n');
  return text ? `${text}\n\n${list}` : list;
}

/** A message that ends with the list {@link messageWithFiles} wrote: what the user wrote, and the files. Null for any other. */
export function splitFiles(text: string): { before: string; files: { path: string; name: string; size: string }[] } | null {
  const list = /(?:^|\n\n)Attached files:\n((?:- [^\n]+ \("[^"\n]*", [^()\n]+\)(?:\n|$))+)$/.exec(text);
  if (!list) return null;
  const files = [...list[1].matchAll(/^- (.+) \("([^"\n]*)", ([^()\n]+)\)$/gm)].map(([, path, name, size]) => ({ path, name, size }));
  return { before: text.slice(0, list.index), files };
}

/** Files let go on a chat, also on the small pane that shows only its last line. */
export function attachToChat(chat: { isConnected: boolean; attachments: ChatAttachments }, files: readonly File[], folders = 0): void {
  if (!files.length && !folders) return;
  if (chat.isConnected) chat.attachments.add(files, folders);
  else chat.attachments.note = 'Files can be attached only while the chat is connected.';
}

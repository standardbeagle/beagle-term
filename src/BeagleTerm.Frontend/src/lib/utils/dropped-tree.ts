/**
 * What a drop holds, folders and all, as one plain tar the host unpacks (`file.placeTree`; docs/design/file-transfer.md, section 7).
 *
 * The page never learns where a dropped file lies on this computer; it can only read it. The tar is not built: its size is known from
 * the start, and each slice is put together from the files when it is sent, so a drop of any size takes no memory.
 */
import { TransferError, type ByteSource } from '$lib/utils/host-file-transfer';

export interface DroppedEntry {
  /** Relative, with `/`. */
  path: string;
  /** Null for a folder. */
  file: File | null;
}

/** What was dropped, by its top names; `read` lists all of it. */
export interface DroppedItems {
  /** Folders end in `/`. */
  labels: string[];
  names: string[];
  read(signal?: AbortSignal): Promise<DroppedEntry[]>;
}

const BLOCK = 512;
/** What a ustar header's size field holds; past it the size stands in the pax header. */
const MAX_HEADER_SIZE = 0o77777777777;
const encoder = new TextEncoder();

/** Call it during the drop event: afterwards the browser has forgotten what was dropped. */
export function droppedItems(data: DataTransfer | null): DroppedItems {
  const tops: { name: string; file: File | null; folder: FileSystemDirectoryEntry | null }[] = [];
  const files = data?.files ?? [];
  const items = Array.from(data?.items ?? []).filter((item) => item.kind === 'file');
  for (let i = 0; i < files.length; i++) {
    const entry = items[i]?.webkitGetAsEntry?.() ?? null;
    tops.push(entry?.isDirectory
      ? { name: entry.name, file: null, folder: entry as FileSystemDirectoryEntry }
      : { name: files[i].name, file: files[i], folder: null });
  }
  return {
    names: tops.map((t) => t.name),
    labels: tops.map((t) => t.name + (t.folder ? '/' : '')),
    async read(signal) {
      const out: DroppedEntry[] = [];
      for (const top of tops) {
        if (top.folder) await walk(top.folder, top.name, out, signal);
        else out.push({ path: top.name, file: top.file });
      }
      // The host's reader of tar ends a name at a line break.
      const broken = out.find((e) => e.path.includes('\n'));
      if (broken) throw new TransferError(`"${broken.path.replace(/\s+/g, ' ')}" has a line break in its name. Nothing was sent.`, 'bad-name');
      return out;
    },
  };
}

async function walk(folder: FileSystemDirectoryEntry, path: string, out: DroppedEntry[], signal?: AbortSignal): Promise<void> {
  out.push({ path, file: null });
  const reader = folder.createReader();
  try {
    for (;;) {
      if (signal?.aborted) throw new TransferError('Cancelled', 'cancelled');
      // It gives a hundred at a time, and none at the end.
      const some = await new Promise<FileSystemEntry[]>((resolve, reject) => reader.readEntries(resolve, reject));
      if (!some.length) return;
      for (const entry of some) {
        const below = `${path}/${entry.name}`;
        if (entry.isDirectory) await walk(entry as FileSystemDirectoryEntry, below, out, signal);
        else out.push({ path: below, file: await new Promise<File>((resolve, reject) => (entry as FileSystemFileEntry).file(resolve, reject)) });
      }
    }
  } catch (err) {
    throw err instanceof TransferError ? err : new TransferError(`"${path}" can't be read on this computer. Nothing was sent.`, 'unreadable');
  }
}

const padded = (bytes: number) => Math.ceil(bytes / BLOCK) * BLOCK;

/** One pax record: its length counts itself. */
function record(key: string, value: string): Uint8Array {
  const rest = encoder.encode(` ${key}=${value}\n`).length;
  let length = rest + 1;
  while (String(length).length + rest !== length) length = String(length).length + rest;
  return encoder.encode(`${length} ${key}=${value}\n`);
}

function header(name: string, type: string, size: number, mode: number, modified: number): Uint8Array {
  const block = new Uint8Array(BLOCK);
  const text = (at: number, value: string) => block.set(encoder.encode(value), at);
  const octal = (at: number, width: number, value: number) => text(at, value.toString(8).padStart(width - 1, '0'));
  text(0, name);
  octal(100, 8, mode);
  octal(108, 8, 0);
  octal(116, 8, 0);
  octal(124, 12, size);
  octal(136, 12, Math.max(0, Math.floor(modified / 1000)));
  text(148, '        ');
  text(156, type);
  text(257, 'ustar');
  text(263, '00');
  text(148, block.reduce((sum, b) => sum + b, 0).toString(8).padStart(6, '0'));
  block[154] = 0;
  return block;
}

/** Everything before an entry's bytes. The name always stands in a pax header: any length, any script. */
function headOf(entry: DroppedEntry): Uint8Array {
  const size = entry.file?.size ?? 0;
  const records = [record('path', entry.file ? entry.path : `${entry.path}/`)];
  if (size > MAX_HEADER_SIZE) records.push(record('size', String(size)));
  const length = records.reduce((sum, r) => sum + r.length, 0);
  const head = new Uint8Array(BLOCK + padded(length) + BLOCK);
  head.set(header('pax', 'x', length, 0o644, 0), 0);
  let at = BLOCK;
  for (const r of records) {
    head.set(r, at);
    at += r.length;
  }
  head.set(header('entry', entry.file ? '0' : '5', size > MAX_HEADER_SIZE ? 0 : size, entry.file ? 0o644 : 0o755, entry.file?.lastModified ?? 0), head.length - BLOCK);
  return head;
}

/** The tar of `entries`. */
export function tarOf(entries: readonly DroppedEntry[]): ByteSource {
  const starts: number[] = [];
  let size = 0;
  for (const entry of entries) {
    starts.push(size);
    size += headOf(entry).length + padded(entry.file?.size ?? 0);
  }
  const end = size;
  size += 2 * BLOCK;

  async function read(from: number, to: number): Promise<ArrayBuffer> {
    const out = new Uint8Array(to - from);
    // The last entry that starts at or before `from`.
    let low = 0;
    for (let high = starts.length; low + 1 < high;) {
      const middle = (low + high) >> 1;
      if (starts[middle] <= from) low = middle; else high = middle;
    }
    const reads: Promise<void>[] = [];
    for (let i = low; i < entries.length && starts[i] < Math.min(to, end); i++) {
      const head = headOf(entries[i]);
      const put = (bytes: Uint8Array, at: number) => {
        const cut = bytes.subarray(Math.max(0, from - at), Math.max(0, to - at));
        if (cut.length) out.set(cut, Math.max(0, at - from));
      };
      put(head, starts[i]);
      const file = entries[i].file;
      const body = starts[i] + head.length;
      const [first, last] = [Math.max(0, from - body), Math.min(file?.size ?? 0, to - body)];
      if (!file || last <= first) continue;
      reads.push(file.slice(first, last).arrayBuffer().then((bytes) => {
        if (bytes.byteLength !== last - first) throw new Error('shorter than it was');
        out.set(new Uint8Array(bytes), body + first - from);
      }));
    }
    await Promise.all(reads);
    return out.buffer;
  }
  return { size, slice: (from, to) => ({ arrayBuffer: () => read(from, to) }) };
}

/**
 * One listing's interactive state, shared by every render mode so switching mode keeps what is
 * expanded, selected and sorted. Rows are converted to `FileEntry` once per listing (and once per
 * fetched directory), never per render.
 */
import { flushSync } from 'svelte';
import type { ChildrenResultPayload, ObjectData } from '$lib/types';
import { tryRequest, type RpcOutcome } from '$lib/stores/rpc';
import { viewerFormats } from '$lib/utils/formats.svelte';
import { rowPath, sortEntries, toFileEntry, type FileEntry, type SortSpec } from './file-entry';
import { forgetUploaded, rememberUploaded, rowsNamed, withUploaded } from './uploaded-rows.svelte';

export interface VisibleRow {
  entry: FileEntry;
  depth: number;
  parentId: string | null;
  /** `tree` guides for this row: `│   ├── ` and friends. */
  guide: string;
}

/** First paint renders this many rows; the rest follow in chunks, off the critical path. */
export const INITIAL_ROWS = 160;
export const ROW_CHUNK = 640;

/** The waits before a directory is asked for again after an upload into it. */
const LIST_AGAIN_MS = [1_000, 3_000, 10_000, 20_000, 30_000];

/** Counts the asks for a directory, of all listings: one that is built again goes on with the rows of the one before it. */
let asks = 0;

/** Where an upload from a listing belongs: the listing as it was then, and the session it went to. */
export interface UploadOrigin { key: string | symbol; sessionManagerId: string | undefined }

export class FileListingState {
  readonly #getObjects: () => ObjectData[];
  readonly #getSessionManagerId: () => string | undefined;
  /** One instant for the whole listing, so every date is relative to the same now. */
  readonly now = Date.now();

  sort = $state<SortSpec>({ key: 'none', desc: false });
  expanded = $state<Set<string>>(new Set());
  loading = $state<Set<string>>(new Set());
  childErrors = $state<Map<string, string>>(new Map());
  /** Directory path → its entries, in host order. */
  children = $state<Map<string, FileEntry[]>>(new Map());
  infoOpen = $state<Set<string>>(new Set());
  focusedId = $state<string | null>(null);

  /** Miller columns: the entry chosen in each pane (pane 0 is the listing itself). */
  columnSelection = $state<string[]>([]);
  /** Grid and tiles browse in place: the folders opened, outermost first. Empty means the listing itself. */
  browseStack = $state<FileEntry[]>([]);

  /** How many rows the current mode renders; grows in chunks after the first paint. */
  renderLimit = $state(INITIAL_ROWS);
  #growTimer: ReturnType<typeof setTimeout> | null = null;
  #destroyed = false;
  #byId = new Map<string, FileEntry>();

  #getMarked: () => { ids?: ReadonlySet<string>; label?: string };

  constructor(
    getObjects: () => ObjectData[],
    getSessionManagerId: () => string | undefined,
    getMarked: () => { ids?: ReadonlySet<string>; label?: string } = () => ({}),
    /**
     * `'listing'` asks the host for trimmed child rows (ListingRows: no duplicate timestamps or repeated paths, about
     * half the bytes of a full row). The viewer's file tree asks for them; a listing in a block gets a folder's rows whole,
     * as a session server that does not mark such rows `partial` would leave its info panel short.
     */
    getChildRows: () => 'listing' | undefined = () => undefined,
    /** Stable identity of this listing: what was uploaded from it is kept under it across a desktop switch. */
    getViewKey: () => string | undefined = () => undefined
  ) {
    this.#getViewKey = getViewKey;
    this.#getObjects = getObjects;
    this.#getSessionManagerId = getSessionManagerId;
    this.#getMarked = getMarked;
    this.#getChildRows = getChildRows;
  }

  readonly #getChildRows: () => 'listing' | undefined;
  readonly #getViewKey: () => string | undefined;
  /** For a listing without a view key. */
  readonly #ownKey = Symbol('listing');
  /** The latest ask of each directory that was answered: an answer to an earlier one may be older than an upload. */
  #answered = new Map<string, number>();

  /**
   * A row drawn struck through (an X-ray stage's samples the next stage dropped), in every mode: the listing
   * is one of the renderers the X-ray detail hands a stage's rows to.
   */
  isMarked(id: string): boolean {
    return this.#getMarked().ids?.has(id) ?? false;
  }

  /** The tooltip of a marked row. */
  markedTitle(id: string): string | undefined {
    return this.isMarked(id) ? this.#getMarked().label : undefined;
  }

  /** The session manager whose host the listed paths are on (thumbnails load from it). */
  get sessionManagerId(): string | undefined {
    return this.#getSessionManagerId();
  }

  /**
   * Each row's entry, by the row object: a listing that is still streaming gets a new objects array per flush
   * (every 500 rows), and converting every row again each time made a 10,000-row `ls` 20 full passes — quadratic.
   * An entry carries its dates and sizes as written, so a changed locale, zone or clock converts them again.
   */
  #converted = new WeakMap<ObjectData, FileEntry>();
  #convertedFor = viewerFormats();

  #entry(o: ObjectData): FileEntry {
    const formats = viewerFormats();
    if (formats !== this.#convertedFor) {
      this.#converted = new WeakMap();
      this.#convertedFor = formats;
    }
    let e = this.#converted.get(o);
    if (!e) {
      e = toFileEntry(o, this.now);
      this.#converted.set(o, e);
      this.#byId.set(e.id, e);
    }
    return e;
  }

  /** The listing's own rows, each converted once. */
  readonly baseEntries = $derived.by(() => {
    const objects = withUploaded(this.#getObjects(), this.#getViewKey() ?? this.#ownKey);
    const out = new Array<FileEntry>(objects.length);
    for (let i = 0; i < objects.length; i++) out[i] = this.#entry(objects[i]);
    return out;
  });

  readonly rootEntries = $derived(sortEntries(this.baseEntries, this.sort));

  entryById(id: string): FileEntry | undefined {
    return this.#byId.get(id);
  }

  /** A directory's loaded entries in the current sort, or undefined when not loaded yet. */
  childrenOf(entry: FileEntry): FileEntry[] | undefined {
    if (!entry.listPath) return undefined;
    const kids = this.children.get(entry.listPath);
    return kids ? sortEntries(kids.map((k) => this.#entry(k.obj)), this.sort) : undefined;
  }

  /**
   * Each entry's last row object. A keyed `{#each}` compares items by identity, so a row rebuilt on
   * every flush re-ran every rendered row's effects each time a streaming listing grew: a 10,000-row
   * `ls` spent seconds re-rendering rows that had not changed. A row is reused while it says the same.
   */
  #rowOf = new WeakMap<FileEntry, VisibleRow>();

  #row(entry: FileEntry, depth: number, parentId: string | null, guide: string): VisibleRow {
    const prev = this.#rowOf.get(entry);
    if (prev && prev.depth === depth && prev.parentId === parentId && prev.guide === guide) return prev;
    const row = { entry, depth, parentId, guide };
    this.#rowOf.set(entry, row);
    return row;
  }

  /** Depth-first flattening of the expanded tree, in display order, with tree guides. */
  readonly visibleRows = $derived.by<VisibleRow[]>(() => {
    const acc: VisibleRow[] = [];
    const walk = (list: FileEntry[], depth: number, parentId: string | null, prefix: string) => {
      for (let i = 0; i < list.length; i++) {
        const entry = list[i];
        const last = i === list.length - 1;
        acc.push(this.#row(entry, depth, parentId, prefix + (last ? '└── ' : '├── ')));
        if (this.expanded.has(entry.id)) {
          const kids = this.childrenOf(entry);
          if (kids?.length) walk(kids, depth + 1, entry.id, prefix + (last ? '    ' : '│   '));
        }
      }
    };
    walk(this.rootEntries, 0, null, '');
    return acc;
  });

  /** Loads a directory's entries on the producing session (cached by path). */
  async loadChildren(entry: FileEntry): Promise<FileEntry[] | null> {
    if (!entry.listPath) return null;
    const cached = this.children.get(entry.listPath);
    if (cached) return cached;
    if (this.loading.has(entry.id)) return null;

    this.loading = new Set(this.loading).add(entry.id);
    let { outcome, stale } = await this.#askChildren(entry.listPath);
    // Answered before an upload that ended meanwhile, whose own answer nobody kept: this directory was not open then.
    while (stale && !this.#destroyed && !this.children.has(entry.listPath)) ({ outcome, stale } = await this.#askChildren(entry.listPath));
    if (this.#destroyed) return null;
    const loading = new Set(this.loading);
    loading.delete(entry.id);
    this.loading = loading;

    const known = this.children.get(entry.listPath);
    if (!outcome.ok && known) {
      flushSync();
      return known;
    }
    if (!outcome.ok) {
      // On the row, not the console: a failed expand used to look like an empty folder.
      this.childErrors = new Map(this.childErrors).set(entry.id, outcome.error.message);
      flushSync();
      return null;
    }
    if (this.childErrors.has(entry.id)) {
      const next = new Map(this.childErrors);
      next.delete(entry.id);
      this.childErrors = next;
    }
    const newer = stale ? this.children.get(entry.listPath) : undefined;
    if (newer) {
      flushSync();
      return newer;
    }
    const kids = outcome.value.children.map((o) => this.#entry(o));
    // Keyed by the path ASKED for, which is what `childrenOf` looks up: the host may answer with a
    // normalised spelling of it.
    this.children = new Map(this.children).set(entry.listPath, kids);
    flushSync();
    return kids;
  }

  /** `stale`: a later ask of this directory was answered already. */
  async #askChildren(path: string, smId = this.#getSessionManagerId()): Promise<{ outcome: RpcOutcome<ChildrenResultPayload>; stale: boolean; ask: number }> {
    const ask = ++asks;
    const rows = this.#getChildRows();
    // Route to the session that PRODUCED the listing: the backend defaults a missing id to the
    // LOCAL session, which listed a WSL/SSH folder's children on this machine.
    const outcome = await tryRequest<ChildrenResultPayload>(
      'sm:children',
      {
        path,
        ...(smId ? { sessionManagerId: smId } : {}),
        ...(rows ? { rows } : {})
      },
      { resultTypes: ['children:result'] }
    );
    const stale = outcome.ok && (this.#answered.get(path) ?? 0) > ask;
    if (outcome.ok && !stale) this.#answered.set(path, ask);
    return { outcome, stale, ask };
  }

  /** Taken when an upload starts: the rows shown, the tab in front or the listing itself may be others when it ends. */
  uploadOrigin(sessionManagerId = this.#getSessionManagerId()): UploadOrigin {
    return { key: this.#getViewKey() ?? this.#ownKey, sessionManagerId };
  }

  /**
   * Shows what an upload put into `dir`. `names` are the files and folders sent; `listed` says that `dir` is the directory the
   * listing itself shows, not a folder opened in it. A shell that runs a command does not list a folder meanwhile: it is asked again
   * for about a minute, then the listing stays as it was. The console says how the upload ended.
   */
  async showUploaded(dir: string, names: readonly string[], listed: boolean, { key, sessionManagerId }: UploadOrigin = this.uploadOrigin()): Promise<void> {
    // A listing that is gone is built again under the same key, when it has one, and only for its own rows.
    const kept = listed && key !== this.#ownKey;
    if (this.#destroyed && !kept) return;
    let { outcome, stale, ask } = await this.#askChildren(dir, sessionManagerId);
    for (const wait of LIST_AGAIN_MS) {
      if (outcome.ok || (this.#destroyed && !kept)) break;
      await new Promise((r) => setTimeout(r, wait));
      ({ outcome, stale, ask } = await this.#askChildren(dir, sessionManagerId));
    }
    if (!outcome.ok) return;
    const rows = rowsNamed(outcome.value.children, names);
    if (kept || (listed && !this.#destroyed)) {
      rememberUploaded(key, rows, ask);
      flushSync();
    }
    if (this.#destroyed) return;
    if (!stale && this.children.has(dir)) this.#replaceChildren(dir, outcome.value.children);
    flushSync();
    // A folder that was there already is merged into: what is open of it shows the new files too.
    await this.#readOpenAgain(rows.map(rowPath), sessionManagerId);
  }

  /** After an upload into the directory listed, whose own rows the owner of this listing reads again. */
  async readOpenAgain(names: readonly string[], { sessionManagerId }: UploadOrigin = this.uploadOrigin()): Promise<void> {
    await this.#readOpenAgain(rowsNamed(this.baseEntries.map((e) => e.obj), names).map(rowPath), sessionManagerId);
  }

  async #readOpenAgain(sent: readonly string[], smId: string | undefined): Promise<void> {
    const open = [...this.children.keys()].filter((path) => sent.some((s) => path === s || path.startsWith(`${s}/`) || path.startsWith(`${s}\\`)));
    await Promise.all(open.map(async (path) => {
      const inner = await this.#askChildren(path, smId);
      if (this.#destroyed || inner.stale || !inner.outcome.ok) return;
      this.#replaceChildren(path, inner.outcome.value.children);
      flushSync();
    }));
  }

  /** New rows for a loaded directory. A row keeps its id by its path: what is expanded, chosen or focused goes by it. */
  #replaceChildren(dir: string, objects: readonly ObjectData[]): void {
    const ids = new Map((this.children.get(dir) ?? []).map((e) => [e.fullPath, e.id]));
    this.children = new Map(this.children).set(dir, objects.map((o) => this.#entry({ ...o, id: ids.get(rowPath(o)) ?? o.id })));
  }

  async toggleExpand(entry: FileEntry): Promise<void> {
    if (!entry.listPath) return;
    if (this.expanded.has(entry.id)) {
      const next = new Set(this.expanded);
      next.delete(entry.id);
      this.expanded = next;
      return;
    }
    this.expanded = new Set(this.expanded).add(entry.id);
    const kids = await this.loadChildren(entry);
    // A folder that could not be listed collapses again, so the next click is the retry.
    if (kids === null && !this.children.has(entry.listPath) && this.childErrors.has(entry.id)) {
      const next = new Set(this.expanded);
      next.delete(entry.id);
      this.expanded = next;
      flushSync();
    }
  }

  /**
   * Miller columns: choose `entry` in pane `pane`, dropping every deeper choice. A directory's
   * contents load into the next pane.
   */
  selectInColumn(pane: number, entry: FileEntry): void {
    this.columnSelection = [...this.columnSelection.slice(0, pane), entry.id];
    if (entry.isDir && entry.listPath) void this.loadChildren(entry);
  }

  /** The panes Miller columns show: the listing, then each chosen directory's contents. */
  readonly columnPanes = $derived.by<{ entries: FileEntry[]; selected: string | null; owner: FileEntry | null }[]>(() => {
    const panes: { entries: FileEntry[]; selected: string | null; owner: FileEntry | null }[] = [];
    let entries: FileEntry[] | undefined = this.rootEntries;
    let owner: FileEntry | null = null;
    for (let i = 0; entries; i++) {
      const selected: string | null = this.columnSelection[i] ?? null;
      panes.push({ entries, selected, owner });
      if (!selected) break;
      const chosen = entries.find((e) => e.id === selected);
      if (!chosen?.isDir) break;
      owner = chosen;
      entries = this.childrenOf(chosen);
      if (!entries) {
        // Still loading (or failed): an empty pane holds the place, so the layout does not jump.
        panes.push({ entries: [], selected: null, owner: chosen });
        break;
      }
    }
    return panes;
  });

  /** Grid / tiles: the folder being shown, or null for the listing itself. */
  get browseFolder(): FileEntry | null {
    return this.browseStack.length ? this.browseStack[this.browseStack.length - 1] : null;
  }

  readonly browseEntries = $derived.by<FileEntry[] | undefined>(() => {
    const folder = this.browseStack.length ? this.browseStack[this.browseStack.length - 1] : null;
    return folder ? this.childrenOf(folder) : this.rootEntries;
  });

  openFolder(entry: FileEntry): void {
    if (!entry.isDir || !entry.listPath) return;
    this.browseStack = [...this.browseStack, entry];
    void this.loadChildren(entry);
  }

  /** Back to depth `depth` (0 = the listing itself). */
  browseBack(depth: number): void {
    this.browseStack = this.browseStack.slice(0, Math.max(0, depth));
  }

  toggleInfo(entry: FileEntry): void {
    const next = new Set(this.infoOpen);
    if (next.has(entry.id)) next.delete(entry.id); else next.add(entry.id);
    this.infoOpen = next;
  }

  /**
   * Starts (or restarts) the chunked growth toward `total` rows. The first paint holds
   * INITIAL_ROWS; each later macrotask adds ROW_CHUNK, so a 5,000-entry directory shows its
   * top at once instead of blocking the terminal until every row exists.
   */
  growTo(total: number): void {
    if (this.#growTimer !== null || this.renderLimit >= total || this.#destroyed) return;
    this.#growTimer = setTimeout(() => {
      this.#growTimer = null;
      if (this.#destroyed) return;
      this.renderLimit = Math.min(total, this.renderLimit + ROW_CHUNK);
      flushSync();
      this.growTo(total);
    }, 0);
  }

  destroy(): void {
    this.#destroyed = true;
    forgetUploaded(this.#ownKey);
    if (this.#growTimer !== null) clearTimeout(this.#growTimer);
    this.#growTimer = null;
  }
}

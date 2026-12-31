/**
 * The file listing's row model: one `FileEntry` per file-system row, computed ONCE from the
 * `ObjectData` the host sent, so no render mode re-derives labels, colours or sizes per frame.
 *
 * Two producers feed it and they disagree on shape:
 *   - `Get-ChildItem` (`fileInfo` / `directoryInfo`): columns Mode, LastWriteTime, Length, Name;
 *     the property bag carries `Length` (number), `LastWriteTime` (ISO), `FullName`, and on Unix
 *     `UnixMode` / `User` / `Group`.
 *   - ps-bash `ls` / `find` / `stat` (`fileEntry`): `Name`, `FullPath`, `IsDirectory`,
 *     `SizeBytes`, `Permissions` (`-rwxr-xr-x`, `l…` for a link), `Owner`, `Group`,
 *     `LastModified` (a host-formatted string).
 * Everything below reads either, and degrades to what the row's own columns say.
 */
import { count, compareNames, dateText, dateTime, full, stamp, wallClock } from '$lib/utils/formats.svelte';
import { isAbsoluteHostPath, parentDirectory } from '$lib/utils/host-path';
import type { ObjectActionDef, ObjectData } from '$lib/types';

/** eza-style type families. Drives the name colour and the tile badge. */
export type FileCategory =
  | 'dir' | 'link' | 'broken' | 'exec' | 'archive' | 'image' | 'media' | 'doc'
  | 'code' | 'config' | 'data' | 'build' | 'junk' | 'file';

/** How long ago a file changed, bucketed for colour (newer is brighter). */
export type AgeBucket = 'now' | 'hour' | 'day' | 'week' | 'month' | 'old' | 'unknown';

/** Size magnitude bucket for colour, ls -h style. */
export type SizeBucket = 'b' | 'k' | 'm' | 'g' | 'none';

export interface FileEntry {
  id: string;
  obj: ObjectData;
  name: string;
  /** Absolute path on the session's host, when the row says. */
  fullPath: string;
  /** Present only for a directory the host can list (`sm:children` takes it). */
  listPath: string | null;
  isDir: boolean;
  isLink: boolean;
  /**
   * A link whose size, type and date are its TARGET's (the host followed it — the viewer's folder
   * listing). Categorised as the target; the `@` suffix is what says it is a link.
   */
  linkFollowed: boolean;
  /** A link whose target is missing. Categorised 'broken'. */
  isBrokenLink: boolean;
  isExec: boolean;
  isHidden: boolean;
  category: FileCategory;
  /** Lower-case extension without the dot, '' when none. */
  ext: string;
  /** `ls -F` classifier: '/', '@', '*' or ''. */
  suffix: string;
  sizeBytes: number | null;
  /** Human size split for colouring: `4.1` + `k`. Directories have none. */
  sizeNum: string;
  sizeUnit: string;
  sizeBucket: SizeBucket;
  mtime: number | null;
  /** `ls -l` date: `Nov 12 14:03` within six months, `Nov 12  2024` before. */
  dateLabel: string;
  /** Full local date-time for a tooltip / the details pane. */
  dateFull: string;
  age: AgeBucket;
  /** Ten-character permission string (`drwxr-xr-x`), '' when the host gave none. */
  perms: string;
  owner: string;
  group: string;
  /** Actions as the host sent them — never copied per render. */
  actions: ObjectActionDef[];
  hasProperties: boolean;
}

const ARCHIVE = new Set(['zip', 'tar', 'gz', 'tgz', 'bz2', 'xz', 'zst', '7z', 'rar', 'deb', 'rpm', 'jar', 'war', 'nupkg', 'whl', 'iso', 'dmg', 'cab']);
const IMAGE = new Set(['png', 'jpg', 'jpeg', 'gif', 'svg', 'webp', 'bmp', 'ico', 'tif', 'tiff', 'avif', 'heic', 'psd']);
const MEDIA = new Set(['mp3', 'mp4', 'mkv', 'wav', 'flac', 'mov', 'avi', 'ogg', 'webm', 'm4a', 'aac', 'opus', 'wmv']);
const DOC = new Set(['md', 'markdown', 'txt', 'pdf', 'doc', 'docx', 'rtf', 'odt', 'rst', 'adoc', 'tex', 'org', 'epub', 'html', 'htm']);
const CODE = new Set([
  'ts', 'tsx', 'js', 'jsx', 'mjs', 'cjs', 'svelte', 'vue', 'cs', 'fs', 'vb', 'py', 'rs', 'go', 'java', 'kt',
  'c', 'h', 'cc', 'cpp', 'hpp', 'm', 'swift', 'rb', 'php', 'lua', 'sh', 'bash', 'zsh', 'ps1', 'psm1', 'psd1',
  'css', 'scss', 'less', 'sql', 'dart', 'ex', 'exs', 'hs', 'scala', 'zig', 'r', 'pl', 'bat', 'cmd'
]);
const CONFIG = new Set([
  'json', 'jsonc', 'yaml', 'yml', 'toml', 'ini', 'xml', 'env', 'conf', 'cfg', 'kdl', 'props', 'targets',
  'csproj', 'fsproj', 'sln', 'slnx', 'editorconfig', 'gitignore', 'gitattributes', 'npmrc', 'lock'
]);
const DATA = new Set(['sqlite', 'sqlite3', 'db', 'csv', 'tsv', 'parquet', 'jsonl', 'ndjson', 'log']);
const JUNK = new Set(['bak', 'tmp', 'temp', 'swp', 'swo', 'orig', 'old', 'cache']);
/** Files a project is built around — eza underlines these. */
const BUILD_NAMES = new Set([
  'makefile', 'dockerfile', 'containerfile', 'justfile', 'rakefile', 'gemfile', 'cargo.toml', 'package.json',
  'go.mod', 'pyproject.toml', 'cmakelists.txt', 'build.gradle', 'pom.xml', 'readme', 'readme.md', 'license',
  'license.md', 'changelog.md', 'agents.md', 'claude.md', '.tman.kdl', 'directory.build.props'
]);

export function extensionOf(name: string): string {
  const base = name.startsWith('.') ? name.slice(1) : name;
  const dot = base.lastIndexOf('.');
  if (dot < 0) return name.startsWith('.') ? base.toLowerCase() : '';
  return base.slice(dot + 1).toLowerCase();
}

export function categorize(name: string, isDir: boolean, isLink: boolean, isExec: boolean,
  isBrokenLink = false): FileCategory {
  if (isBrokenLink) return 'broken';
  if (isDir) return 'dir';
  if (isLink) return 'link';
  const lower = name.toLowerCase();
  if (BUILD_NAMES.has(lower)) return 'build';
  if (lower.endsWith('~')) return 'junk';
  const ext = extensionOf(name);
  if (JUNK.has(ext)) return 'junk';
  if (ARCHIVE.has(ext)) return 'archive';
  if (IMAGE.has(ext)) return 'image';
  if (MEDIA.has(ext)) return 'media';
  if (DATA.has(ext)) return 'data';
  if (CONFIG.has(ext)) return 'config';
  if (DOC.has(ext)) return 'doc';
  if (CODE.has(ext)) return isExec && (ext === 'sh' || ext === 'bash') ? 'exec' : 'code';
  if (isExec || ext === 'exe' || ext === 'msi' || ext === 'appimage') return 'exec';
  return 'file';
}

const UNITS = ['', 'k', 'M', 'G', 'T'];

/** `ls -h` sizes: integers below 10 of a unit get one decimal (`4.1k`), bytes are bare. */
export function humanSize(bytes: number): { num: string; unit: string; bucket: SizeBucket } {
  if (!Number.isFinite(bytes) || bytes < 0) return { num: '', unit: '', bucket: 'none' };
  let value = bytes;
  let i = 0;
  while (value >= 1024 && i < UNITS.length - 1) { value /= 1024; i++; }
  const num = count(value, i > 0 && value < 10 ? 1 : 0);
  const bucket: SizeBucket = i === 0 ? 'b' : i === 1 ? 'k' : i === 2 ? 'm' : 'g';
  return { num, unit: UNITS[i], bucket };
}

const SIX_MONTHS = 182 * 24 * 3600 * 1000;

/** Like `ls`: the time within six months, the year beyond. */
export function lsDate(ms: number, now: number): string {
  return Math.abs(now - ms) < SIX_MONTHS ? dateTime(ms) : dateText(ms);
}

export function ageBucket(ms: number | null, now: number): AgeBucket {
  if (ms === null) return 'unknown';
  const age = now - ms;
  if (age < 0) return 'now';
  if (age < 5 * 60_000) return 'now';
  if (age < 3600_000) return 'hour';
  if (age < 24 * 3600_000) return 'day';
  if (age < 7 * 24 * 3600_000) return 'week';
  if (age < 31 * 24 * 3600_000) return 'month';
  return 'old';
}

function str(v: unknown): string {
  if (v === null || v === undefined) return '';
  return typeof v === 'string' ? v : String(v);
}

function num(v: unknown): number | null {
  if (typeof v === 'number' && Number.isFinite(v)) return v;
  if (typeof v === 'string' && v.trim() !== '') {
    const n = Number(v.replace(/,/g, ''));
    return Number.isFinite(n) ? n : null;
  }
  return null;
}

function column(obj: ObjectData, name: string): string {
  const idx = obj.columns?.findIndex((c) => c.name === name) ?? -1;
  return idx >= 0 ? obj.columnValues?.[idx] ?? '' : '';
}

/** A date and time that names no zone: the host's clock. */
const ZONELESS = /^\d{4}-\d\d-\d\dT\d\d:\d\d(:\d\d(\.\d+)?)?$/;

function parseDate(v: unknown): number | null {
  const s = str(v).trim();
  if (!s) return null;
  const t = ZONELESS.test(s) ? wallClock(s) : Date.parse(s);
  return Number.isFinite(t) ? t : null;
}

export function isFileKind(kind: string): boolean {
  return kind === 'fileInfo' || kind === 'directoryInfo' || kind === 'fileEntry';
}

/**
 * Whether a listing row is a directory, by every producer's own sign: pwsh's `directoryInfo`,
 * ps-bash's `IsDirectory`, or a `d` permission / Mode string. One rule for the listing views and the
 * row actions, so a folder can never be drawn as one and acted on as a file.
 */
export function isDirectoryObject(obj: ObjectData): boolean {
  const p = obj.properties ?? {};
  const perms = str(p.Permissions) || str(p.UnixMode) || '';
  const mode = column(obj, 'Mode') || str(p.Mode);
  return obj.kind === 'directoryInfo'
    || p.IsDirectory === true || str(p.IsDirectory) === 'True'
    || perms.startsWith('d') || mode.startsWith('d');
}

/** A row's path on its host. */
export function rowPath(obj: ObjectData): string {
  return obj.path || (obj.properties?.FullName as string) || (obj.properties?.FullPath as string) || obj.displayName || '';
}

/**
 * The folder a listing's rows are in, '' when they do not say. `ls -la` starts with `.` and `..`, whose paths are the
 * folder itself and the one above it, so their parent is a folder the listing does not show.
 */
export function listingFolder(rows: ObjectData[]): string {
  const isDots = (o: ObjectData) => /^\.\.?[\\/]?$/.test((o.properties?.Name as string) || o.displayName || '');
  const row = rows.find((o) => !isDots(o));
  if (row) return parentDirectory(rowPath(row));
  const itself = rows[0] ? rowPath(rows[0]).replace(/[\\/]\.?$/, '') : '';
  return isAbsoluteHostPath(itself) ? itself : '';
}

/**
 * Converts one host row. `now` is passed in so a whole listing is dated against one instant
 * (and tests are deterministic).
 */
export function toFileEntry(obj: ObjectData, now: number): FileEntry {
  const p = obj.properties ?? {};
  const name = str(p.Name) || column(obj, 'Name') || obj.displayName || '';
  const fullPath = obj.path || str(p.FullName) || str(p.FullPath) || name;

  // Permissions: ps-bash's own string, else pwsh's UnixMode (Linux/macOS), else nothing — the
  // Windows `darhsl` Mode is attributes, not permissions, and is read for flags only.
  const perms = str(p.Permissions) || str(p.UnixMode) || '';
  const mode = column(obj, 'Mode') || str(p.Mode);
  const isDir = isDirectoryObject(obj);
  const linkType = str(p.LinkType);
  const isLink = perms.startsWith('l') || mode[5] === 'l' || (linkType !== '' && linkType !== 'null');
  const isBrokenLink = p.LinkBroken === true;
  const linkFollowed = isLink && !isBrokenLink && p.LinkFollowed === true;
  const isExec = !isDir && /^-..x|^-.....x|^-........x/.test(perms);
  const isHidden = name.startsWith('.') || mode[3] === 'h' || /\bHidden\b/.test(str(p.Attributes));

  const sizeBytes = isDir ? null : num(p.SizeBytes) ?? num(p.Length) ?? num(column(obj, 'Length'));
  const size = sizeBytes === null ? { num: '', unit: '', bucket: 'none' as SizeBucket } : humanSize(sizeBytes);

  const mtime = parseDate(p.LastWriteTime) ?? parseDate(p.LastModified)
    ?? parseDate(column(obj, 'LastWriteTime')) ?? parseDate(column(obj, 'Modified'));
  const rawDate = str(p.LastModified) || column(obj, 'Modified') || column(obj, 'LastWriteTime');

  // A followed link is coloured as what it points at (a video, a folder); a raw link row (`ls -l`
  // of the link itself) stays 'link', a broken one 'broken'.
  const category = categorize(name, isDir, isLink && !linkFollowed, isExec, isBrokenLink);
  return {
    id: obj.id,
    obj,
    name,
    fullPath,
    listPath: obj.isExpandable && obj.path ? obj.path : null,
    isDir,
    isLink,
    linkFollowed,
    isBrokenLink,
    isExec,
    isHidden,
    category,
    ext: isDir ? '' : extensionOf(name),
    suffix: isDir ? '/' : isLink ? '@' : isExec ? '*' : '',
    sizeBytes,
    sizeNum: size.num,
    sizeUnit: size.unit,
    sizeBucket: size.bucket,
    mtime,
    dateLabel: mtime !== null ? lsDate(mtime, now) : rawDate,
    dateFull: mtime === null ? rawDate : ZONELESS.test(rawDate) ? `${stamp(mtime, true)} (the host's clock)` : full(mtime),
    age: ageBucket(mtime, now),
    perms,
    owner: str(p.Owner) || str(p.User),
    group: str(p.Group),
    actions: obj.actions ?? [],
    hasProperties: Object.keys(p).length > 0
  };
}

export type SortKey = 'none' | 'name' | 'ext' | 'size' | 'mtime';
export interface SortSpec { key: SortKey; desc: boolean }


/**
 * Sorts a copy. `none` keeps the host's order — the user may have piped through Sort-Object,
 * and silently re-sorting would undo it. Ties fall back to name so the order is stable.
 */
export function sortEntries(entries: readonly FileEntry[], sort: SortSpec): FileEntry[] {
  if (sort.key === 'none') return entries.slice();
  const dir = sort.desc ? -1 : 1;
  const byName = (a: FileEntry, b: FileEntry) => compareNames(a.name, b.name);
  const cmp = (a: FileEntry, b: FileEntry): number => {
    switch (sort.key) {
      case 'name': return byName(a, b);
      case 'ext': return compareNames(a.ext, b.ext) || byName(a, b);
      // Directories have no size: they sort below every file, either direction.
      case 'size': {
        if (a.sizeBytes === null || b.sizeBytes === null) {
          if (a.sizeBytes === b.sizeBytes) return byName(a, b);
          return a.sizeBytes === null ? 1 * dir : -1 * dir;
        }
        return a.sizeBytes - b.sizeBytes || byName(a, b);
      }
      case 'mtime': return (a.mtime ?? 0) - (b.mtime ?? 0) || byName(a, b);
      default: return 0;
    }
  };
  return entries.slice().sort((a, b) => cmp(a, b) * dir);
}

/** Next sort when a header is clicked: ascending → descending → host order. */
export function cycleSort(current: SortSpec, key: SortKey): SortSpec {
  if (current.key !== key) return { key, desc: key === 'size' || key === 'mtime' };
  const firstDesc = key === 'size' || key === 'mtime';
  if (current.desc === firstDesc) return { key, desc: !firstDesc };
  return { key: 'none', desc: false };
}

export interface ListingSummary { dirs: number; files: number; bytes: number; hidden: number }

export function summarize(entries: readonly FileEntry[]): ListingSummary {
  let dirs = 0, files = 0, bytes = 0, hidden = 0;
  for (const e of entries) {
    if (e.isDir) dirs++; else { files++; bytes += e.sizeBytes ?? 0; }
    if (e.isHidden) hidden++;
  }
  return { dirs, files, bytes, hidden };
}

/** A text's width in `ch`: a Chinese, Japanese or Korean character takes two. */
export function widthCh(text: string): number {
  let w = 0;
  for (const c of text) w += /[\u1100-\u115f\u2e80-\ua4cf\uac00-\ud7a3\uf900-\ufaff\ufe30-\ufe6f\uff00-\uff60\uffe0-\uffe6]/.test(c) ? 2 : 1;
  return w;
}

/** Column widths in `ch`, measured from the data like `ls -l` does — no cross-row layout pass. */
export interface ColumnWidths { name: number; size: number; date: number; perms: number; owner: number; group: number }

export function measureColumns(entries: readonly FileEntry[], nameCap = 48): ColumnWidths {
  let name = 4, size = 0, date = 0, perms = 0, owner = 0, group = 0;
  for (const e of entries) {
    const n = e.name.length + e.suffix.length;
    if (n > name) name = n;
    const s = e.sizeNum.length + e.sizeUnit.length;
    if (s > size) size = s;
    date = Math.max(date, widthCh(e.dateLabel));
    if (e.perms.length > perms) perms = e.perms.length;
    if (e.owner.length > owner) owner = e.owner.length;
    if (e.group.length > group) group = e.group.length;
  }
  return { name: Math.min(name, nameCap), size, date, perms, owner: Math.min(owner, 16), group: Math.min(group, 16) };
}

/**
 * One permission string as coloured runs, eza-style: type, then r/w/x per triad. Returned as
 * data so the template renders spans without re-parsing.
 */
export function permRuns(perms: string): { ch: string; cls: string }[] {
  const out: { ch: string; cls: string }[] = [];
  for (let i = 0; i < perms.length; i++) {
    const ch = perms[i];
    let cls = 'p-none';
    if (i === 0) cls = ch === 'd' ? 'p-dir' : ch === 'l' ? 'p-link' : 'p-none';
    else if (ch === 'r') cls = 'p-r';
    else if (ch === 'w') cls = 'p-w';
    else if (ch === 'x' || ch === 's' || ch === 't') cls = 'p-x';
    else if (ch === 'S' || ch === 'T') cls = 'p-w';
    out.push({ ch, cls });
  }
  return out;
}

/** The tile badge text: the extension, at most four characters, or a family glyph. */
export function badgeText(e: FileEntry): string {
  if (e.isDir) return '';
  if (e.ext && e.ext.length <= 4) return e.ext.toUpperCase();
  if (e.ext) return e.ext.slice(0, 3).toUpperCase();
  return e.isExec ? 'EXE' : '···';
}

/** Short lower-case label for an action, terminal style; the host's title stays the tooltip. */
export function actionLabel(a: ObjectActionDef): string {
  switch (a.actionType) {
    case 'view': return 'view';
    case 'edit': return 'edit';
    case 'copy': return 'copy';
    case 'download': return 'get';
    case 'database': return 'db';
    default: return a.label.toLowerCase().replace(/\s+/g, '-');
  }
}

/**
 * The action a click or Enter on the NAME performs: a directory opens, a file views. Null when
 * the row offers neither (then the details panel is the fallback).
 */
export function primaryAction(e: FileEntry): ObjectActionDef | null {
  if (e.isDir) return null;
  return e.actions.find((a) => a.actionType === 'view')
    ?? e.actions.find((a) => a.actionType === 'edit')
    ?? null;
}

/** Short relative time for touch tiles: `now`, `5m`, `3h`, `2d`, `6w`, then the ls date. */
export function relativeTime(ms: number | null, now: number): string {
  if (ms === null) return '';
  const s = Math.max(0, Math.round((now - ms) / 1000));
  if (s < 60) return 'now';
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ago`;
  if (s < 14 * 86400) return `${Math.floor(s / 86400)}d ago`;
  if (s < 60 * 86400) return `${Math.floor(s / (7 * 86400))}w ago`;
  return lsDate(ms, now);
}

/** Width in `ch` the action buttons of a listing need, so they form one aligned column. */
export function actionsWidth(labelsPerRow: readonly (readonly string[])[]): number {
  let max = 0;
  for (const labels of labelsPerRow) {
    let w = 0;
    for (const l of labels) w += l.length + 3;
    if (w > max) max = w;
  }
  return max;
}

const CATEGORY_LABELS: Record<FileCategory, string> = {
  dir: 'Folder', link: 'Symbolic link', broken: 'Broken link', exec: 'Executable', archive: 'Archive', image: 'Image',
  media: 'Audio / video', doc: 'Document', code: 'Source code', config: 'Configuration', data: 'Data',
  build: 'Project file', junk: 'Backup / temporary', file: 'File'
};

/** What an entry is, in words, for the details card: `Source code (.ts)`. */
export function kindLabel(e: FileEntry): string {
  const base = CATEGORY_LABELS[e.category];
  const label = e.ext && !e.isDir && !e.isBrokenLink ? `${base} (.${e.ext})` : base;
  // A followed link reads as its target, then says it is a link: `Audio / video (.webm), link`.
  return e.linkFollowed ? `${label}, link` : label;
}

/** `-rwxr-xr-x` → `755` (setuid/setgid/sticky add the leading digit). '' when not parseable. */
export function permOctal(perms: string): string {
  if (perms.length < 10) return '';
  let special = 0;
  let out = '';
  for (let t = 0; t < 3; t++) {
    const r = perms[1 + t * 3], w = perms[2 + t * 3], x = perms[3 + t * 3];
    let d = 0;
    if (r === 'r') d += 4;
    if (w === 'w') d += 2;
    if (x === 'x' || x === 's' || x === 't') d += 1;
    if (x === 's' || x === 'S') special += t === 0 ? 4 : 2;
    if ((x === 't' || x === 'T') && t === 2) special += 1;
    out += d;
  }
  return special ? `${special}${out}` : out;
}

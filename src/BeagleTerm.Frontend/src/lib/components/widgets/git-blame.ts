/**
 * Pure utility functions for git blame display logic.
 * Extracted from GitBlameWidget.svelte for testability.
 */

export interface BlameLine {
  Hash: string;
  ShortHash: string;
  Author: string;
  AuthorEmail: string;
  AuthorDate: string;
  LineNumber: number;
  Content: string;
  OriginalPath?: string;
  OriginalLineNumber?: number;
  IsRepeated: boolean;
}

export interface CommitDateRange {
  min: number;
  max: number;
}

export interface VirtualScrollState {
  startIndex: number;
  endIndex: number;
  offsetY: number;
  totalHeight: number;
}

/** Author color palette - muted, distinct backgrounds. */
const AUTHOR_PALETTE = [
  'hsl(210, 25%, 88%)',
  'hsl(340, 25%, 88%)',
  'hsl(120, 25%, 88%)',
  'hsl(45, 30%, 88%)',
  'hsl(270, 25%, 88%)',
  'hsl(180, 25%, 88%)',
  'hsl(15, 30%, 88%)',
  'hsl(150, 25%, 88%)',
  'hsl(300, 20%, 88%)',
  'hsl(60, 25%, 88%)',
  'hsl(240, 20%, 88%)',
  'hsl(90, 25%, 88%)',
] as const;

/**
 * Extract commit dates as a map from hash to timestamp.
 * Returns empty map if no lines or all dates are invalid.
 */
export function extractCommitDates(lines: BlameLine[]): Map<string, number> {
  const map = new Map<string, number>();
  for (const line of lines) {
    if (!map.has(line.Hash)) {
      const ts = new Date(line.AuthorDate).getTime();
      if (!isNaN(ts)) {
        map.set(line.Hash, ts);
      }
    }
  }
  return map;
}

/**
 * Compute the min/max timestamp range from commit dates.
 * Returns zeros if no valid timestamps.
 */
export function computeDateRange(commitDates: Map<string, number>): CommitDateRange {
  const timestamps = [...commitDates.values()];
  if (timestamps.length === 0) return { min: 0, max: 0 };
  return {
    min: Math.min(...timestamps),
    max: Math.max(...timestamps),
  };
}

/**
 * Heat map color: recent = warm (hue 0), old = cool (hue 240).
 * Returns neutral gray if hash not found or date range is empty.
 */
export function heatColor(
  hash: string,
  commitDates: Map<string, number>,
  dateRange: CommitDateRange,
): string {
  const ts = commitDates.get(hash);
  if (ts === undefined) return 'hsl(0, 0%, 90%)';
  const { min, max } = dateRange;
  const range = max - min;
  const normalized = range > 0 ? (ts - min) / range : 0.5;
  // normalized: 0 = oldest, 1 = newest
  const hue = (1 - normalized) * 240;
  const lightness = 87 + normalized * 5; // 87-92%
  const saturation = 22 + normalized * 8; // 22-30%
  return `hsl(${Math.round(hue)}, ${Math.round(saturation)}%, ${Math.round(lightness)}%)`;
}

/**
 * Compute a consistent color for an author name using string hashing.
 * Always returns a color from the palette.
 */
export function authorColor(author: string): string {
  let hash = 0;
  for (let i = 0; i < author.length; i++) {
    hash = ((hash << 5) - hash + author.charCodeAt(i)) | 0;
  }
  return AUTHOR_PALETTE[Math.abs(hash) % AUTHOR_PALETTE.length];
}

/**
 * Identify block start indices - first line of each commit block.
 * Always includes index 0 if any lines exist.
 */
export function computeBlockStarts(lines: BlameLine[]): Set<number> {
  const set = new Set<number>();
  if (lines.length === 0) return set;
  set.add(0);
  for (let i = 1; i < lines.length; i++) {
    if (lines[i].Hash !== lines[i - 1].Hash) {
      set.add(i);
    }
  }
  return set;
}

/**
 * Check if a line index is the start of a commit block.
 */
export function isBlockStart(lineIndex: number, blockStarts: Set<number>): boolean {
  return blockStarts.has(lineIndex);
}

/**
 * Check if a line index is the end of a commit block.
 * Returns true if it's the last line or the next line is a block start.
 */
export function isBlockEnd(
  lineIndex: number,
  lineCount: number,
  blockStarts: Set<number>,
): boolean {
  return lineIndex === lineCount - 1 || blockStarts.has(lineIndex + 1);
}

/**
 * Format a date string as a relative date (today, yesterday, Xd ago, etc.).
 * Returns the original string if the date is invalid.
 */
export function formatRelativeDate(dateStr: string): string {
  const d = new Date(dateStr);
  if (isNaN(d.getTime())) return dateStr;
  const now = new Date();
  const diffMs = now.getTime() - d.getTime();
  const diffDays = Math.floor(diffMs / (1000 * 60 * 60 * 24));

  if (diffDays === 0) return 'today';
  if (diffDays === 1) return 'yesterday';
  if (diffDays < 7) return `${diffDays}d ago`;
  if (diffDays < 30) return `${Math.floor(diffDays / 7)}w ago`;
  if (diffDays < 365) return `${Math.floor(diffDays / 30)}mo ago`;
  const years = Math.floor(diffDays / 365);
  return years === 1 ? '1y ago' : `${years}y ago`;
}

/**
 * Format a date string as a localized date string.
 * Returns the original string if the date is invalid.
 */
export function formatDate(dateStr: string): string {
  const d = new Date(dateStr);
  if (isNaN(d.getTime())) return dateStr;
  return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' });
}

/**
 * Generate tooltip text for a blame line.
 */
export function tooltipText(line: BlameLine): string {
  return `${line.ShortHash} - ${line.Author}, ${formatDate(line.AuthorDate)}`;
}

/**
 * Compute virtual scroll state for a list of lines.
 */
export function computeVirtualScroll(
  lines: BlameLine[],
  scrollTop: number,
  containerHeight: number,
  rowHeight: number,
  overscan: number,
): VirtualScrollState {
  const totalHeight = lines.length * rowHeight;
  const startIndex = Math.max(0, Math.floor(scrollTop / rowHeight) - overscan);
  const endIndex = Math.min(
    lines.length,
    Math.ceil((scrollTop + containerHeight) / rowHeight) + overscan,
  );
  const offsetY = startIndex * rowHeight;

  return { startIndex, endIndex, offsetY, totalHeight };
}

/**
 * Calculate the line number width (character count) for alignment.
 */
export function lineNumberWidth(lineCount: number): number {
  return String(lineCount).length;
}

/**
 * Slice lines for the visible window based on virtual scroll state.
 */
export function getVisibleLines(
  lines: BlameLine[],
  startIndex: number,
  endIndex: number,
): BlameLine[] {
  return lines.slice(startIndex, endIndex);
}

/**
 * The blamed lines from a panel's `data` (`Get-GitBlame`'s `BeagleGitBlame` object).
 *
 * Normalised rather than cast: every row calls `authorColor(line.Author)`, which reads
 * `.length`, so a single line without an author threw inside the render and the panel showed
 * the renderer's error instead of the file.
 */
export function extractBlameLines(value: unknown): BlameLine[] {
  if (!Array.isArray(value)) return [];
  const str = (v: unknown): string => (typeof v === 'string' ? v : '');
  const lines: BlameLine[] = [];
  for (const raw of value) {
    if (!raw || typeof raw !== 'object') continue;
    const l = raw as Record<string, unknown>;
    const hash = str(l.Hash);
    lines.push({
      Hash: hash,
      ShortHash: str(l.ShortHash) || hash.slice(0, 8),
      Author: str(l.Author),
      AuthorEmail: str(l.AuthorEmail),
      AuthorDate: str(l.AuthorDate),
      LineNumber: typeof l.LineNumber === 'number' ? l.LineNumber : lines.length + 1,
      Content: str(l.Content),
      OriginalPath: typeof l.OriginalPath === 'string' ? l.OriginalPath : undefined,
      OriginalLineNumber: typeof l.OriginalLineNumber === 'number' ? l.OriginalLineNumber : undefined,
      IsRepeated: l.IsRepeated === true,
    });
  }
  return lines;
}

/** `git blame`'s hash for a line that is not committed yet (all zeros). There is no commit to show. */
export function isUncommittedHash(hash: string): boolean {
  return /^0+$/.test(hash);
}

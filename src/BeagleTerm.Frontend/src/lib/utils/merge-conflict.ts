/**
 * Utilities for parsing and resolving git merge conflicts.
 */

/** A single conflict region parsed from conflict markers. */
export interface ConflictRegion {
  /** 0-based line index where the conflict starts (<<<<<<< line) */
  startLine: number;
  /** 0-based line index where the conflict ends (>>>>>>> line, inclusive) */
  endLine: number;
  /** Content from the current branch (ours) */
  ours: string;
  /** Content from the incoming branch (theirs) */
  theirs: string;
  /** Content from the common ancestor (if diff3 style) */
  base: string | null;
  /** Label from <<<<<<< marker */
  oursLabel: string;
  /** Label from >>>>>>> marker */
  theirsLabel: string;
  /** Resolution choice, null if unresolved */
  resolution: 'ours' | 'theirs' | 'both' | 'custom' | null;
  /** Custom resolved content (when resolution is 'custom') */
  customContent: string | null;
}

/** Parsed result of a conflicted file. */
export interface ConflictParseResult {
  /** All lines of the file */
  lines: string[];
  /** Parsed conflict regions */
  regions: ConflictRegion[];
  /** Number of unresolved conflicts */
  unresolvedCount: number;
  /** Total number of conflicts */
  totalCount: number;
}

/**
 * Parse conflict markers from file content.
 * Supports both standard and diff3 (with ||||||| base) formats.
 */
export function parseConflicts(content: string): ConflictParseResult {
  const lines = content.split('\n');
  const regions: ConflictRegion[] = [];

  let i = 0;
  while (i < lines.length) {
    if (lines[i].startsWith('<<<<<<<')) {
      const oursLabel = lines[i].substring(7).trim();
      const startLine = i;
      i++;

      // Collect ours content
      const oursLines: string[] = [];
      let baseLines: string[] | null = null;
      let inBase = false;

      while (i < lines.length && !lines[i].startsWith('=======')) {
        if (lines[i].startsWith('|||||||')) {
          // diff3 base marker
          baseLines = [];
          inBase = true;
          i++;
          continue;
        }
        if (inBase) {
          baseLines!.push(lines[i]);
        } else {
          oursLines.push(lines[i]);
        }
        i++;
      }

      // Skip ======= line
      if (i < lines.length) i++;

      // Collect theirs content
      const theirsLines: string[] = [];
      while (i < lines.length && !lines[i].startsWith('>>>>>>>')) {
        theirsLines.push(lines[i]);
        i++;
      }

      const theirsLabel = i < lines.length ? lines[i].substring(7).trim() : '';
      const endLine = i;

      regions.push({
        startLine,
        endLine,
        ours: oursLines.join('\n'),
        theirs: theirsLines.join('\n'),
        base: baseLines ? baseLines.join('\n') : null,
        oursLabel,
        theirsLabel,
        resolution: null,
        customContent: null,
      });
    }
    i++;
  }

  return {
    lines,
    regions,
    unresolvedCount: regions.length,
    totalCount: regions.length,
  };
}

/**
 * Apply conflict resolutions to produce the final file content.
 * Returns null if any conflicts are unresolved.
 */
export function applyResolutions(parsed: ConflictParseResult): string | null {
  if (parsed.regions.some(r => r.resolution === null)) return null;

  const resultLines: string[] = [];
  let lineIndex = 0;

  for (const region of parsed.regions) {
    // Add lines before this conflict
    while (lineIndex < region.startLine) {
      resultLines.push(parsed.lines[lineIndex]);
      lineIndex++;
    }

    // Add resolved content
    switch (region.resolution) {
      case 'ours':
        if (region.ours) resultLines.push(...region.ours.split('\n'));
        break;
      case 'theirs':
        if (region.theirs) resultLines.push(...region.theirs.split('\n'));
        break;
      case 'both':
        if (region.ours) resultLines.push(...region.ours.split('\n'));
        if (region.theirs) resultLines.push(...region.theirs.split('\n'));
        break;
      case 'custom':
        if (region.customContent) resultLines.push(...region.customContent.split('\n'));
        break;
    }

    // Skip past the conflict markers
    lineIndex = region.endLine + 1;
  }

  // Add remaining lines after last conflict
  while (lineIndex < parsed.lines.length) {
    resultLines.push(parsed.lines[lineIndex]);
    lineIndex++;
  }

  return resultLines.join('\n');
}

/**
 * Check if file content contains conflict markers.
 */
export function hasConflictMarkers(content: string): boolean {
  return content.includes('<<<<<<<') && content.includes('>>>>>>>');
}

/** Rebase todo action types */
export type RebaseTodoAction = 'pick' | 'reword' | 'edit' | 'squash' | 'fixup' | 'drop' | 'exec' | 'break' | 'label' | 'reset' | 'merge';

/** A single entry in a rebase todo list */
export interface RebaseTodoEntry {
  action: RebaseTodoAction;
  hash: string;
  subject: string;
}

/** State of an interactive rebase */
export interface RebaseState {
  isInteractive: boolean;
  currentStep: number;
  totalSteps: number;
  currentCommit: string | null;
  ontoCommit: string | null;
  headName: string | null;
  done: RebaseTodoEntry[];
  todo: RebaseTodoEntry[];
}

/** Valid action labels for display */
export const REBASE_ACTION_LABELS: Record<RebaseTodoAction, string> = {
  pick: 'Pick',
  reword: 'Reword',
  edit: 'Edit',
  squash: 'Squash',
  fixup: 'Fixup',
  drop: 'Drop',
  exec: 'Exec',
  break: 'Break',
  label: 'Label',
  reset: 'Reset',
  merge: 'Merge',
};

/** Colors for rebase actions */
export const REBASE_ACTION_COLORS: Record<RebaseTodoAction, string> = {
  pick: 'var(--accent-green, #22c55e)',
  reword: 'var(--accent-blue, #3b82f6)',
  edit: 'var(--accent-yellow, #eab308)',
  squash: 'var(--accent-purple, #a855f7)',
  fixup: 'var(--accent-purple, #a855f7)',
  drop: 'var(--accent-red, #ef4444)',
  exec: 'var(--fg-muted)',
  break: 'var(--fg-muted)',
  label: 'var(--fg-muted)',
  reset: 'var(--fg-muted)',
  merge: 'var(--accent-blue, #3b82f6)',
};

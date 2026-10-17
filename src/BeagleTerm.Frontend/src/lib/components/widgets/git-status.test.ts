import { describe, it, expect } from 'vitest';
import {
  extractBranchInfo,
  diffLinePrefix,
  hunkPatch,
  extractFileLists,
  extractGitStatusData,
  getDiffLineClass,
  normalizeStatusReply,
  fileStateName,
  type FileEntry,
} from './git-status';

describe('extractBranchInfo', () => {
  it('extracts all branch fields from complete data', () => {
    const data = {
      Branch: 'main',
      TrackingBranch: 'origin/main',
      Ahead: 3,
      Behind: 1,
    };
    const info = extractBranchInfo(data);
    expect(info.branch).toBe('main');
    expect(info.trackingBranch).toBe('origin/main');
    expect(info.ahead).toBe(3);
    expect(info.behind).toBe(1);
  });

  it('defaults missing fields to safe values', () => {
    const info = extractBranchInfo({});
    expect(info.branch).toBe('unknown');
    expect(info.trackingBranch).toBe('');
    expect(info.ahead).toBe(0);
    expect(info.behind).toBe(0);
  });

  it('handles partial data', () => {
    const data = { Branch: 'feature-branch' };
    const info = extractBranchInfo(data);
    expect(info.branch).toBe('feature-branch');
    expect(info.trackingBranch).toBe('');
    expect(info.ahead).toBe(0);
    expect(info.behind).toBe(0);
  });

  it('handles zero ahead/behind values', () => {
    const data = {
      Branch: 'main',
      Ahead: 0,
      Behind: 0,
    };
    const info = extractBranchInfo(data);
    expect(info.ahead).toBe(0);
    expect(info.behind).toBe(0);
  });
});

describe('extractFileLists', () => {
  const mockStaged: FileEntry[] = [
    { path: 'src/file.ts', state: 'M' },
    { path: 'src/new.ts', state: 'A' },
  ];
  const mockUnstaged: FileEntry[] = [
    { path: 'README.md', state: 'M' },
  ];
  const mockUntracked: FileEntry[] = [
    { path: 'temp.txt', state: '??' },
  ];

  it('extracts all file lists from complete data', () => {
    const data = {
      Staged: mockStaged,
      Unstaged: mockUnstaged,
      Untracked: mockUntracked,
    };
    const files = extractFileLists(data);
    expect(files.staged).toEqual(mockStaged);
    expect(files.unstaged).toEqual(mockUnstaged);
    expect(files.untracked).toEqual(mockUntracked);
  });

  it('defaults missing file lists to empty arrays', () => {
    const files = extractFileLists({});
    expect(files.staged).toEqual([]);
    expect(files.unstaged).toEqual([]);
    expect(files.untracked).toEqual([]);
  });

  it('handles partial file data', () => {
    const data = { Staged: mockStaged };
    const files = extractFileLists(data);
    expect(files.staged).toEqual(mockStaged);
    expect(files.unstaged).toEqual([]);
    expect(files.untracked).toEqual([]);
  });
});

describe('extractGitStatusData', () => {
  it('extracts complete status data with all fields', () => {
    const data = {
      Branch: 'main',
      TrackingBranch: 'origin/main',
      Ahead: 2,
      Behind: 0,
      Staged: [{ path: 'file.ts', state: 'M' }],
      Unstaged: [{ path: 'README.md', state: 'M' }],
      Untracked: [{ path: 'temp.txt', state: '??' }],
    };
    const status = extractGitStatusData(data);
    expect(status.branch.branch).toBe('main');
    expect(status.branch.trackingBranch).toBe('origin/main');
    expect(status.branch.ahead).toBe(2);
    expect(status.files.staged).toHaveLength(1);
    expect(status.files.unstaged).toHaveLength(1);
    expect(status.files.untracked).toHaveLength(1);
    expect(status.counts.staged).toBe(1);
    expect(status.counts.unstaged).toBe(1);
    expect(status.counts.untracked).toBe(1);
  });

  it('calculates correct counts for multiple files', () => {
    const data = {
      Staged: [
        { path: 'a.ts', state: 'M' },
        { path: 'b.ts', state: 'A' },
        { path: 'c.ts', state: 'D' },
      ],
      Unstaged: [{ path: 'd.ts', state: 'M' }],
      Untracked: [],
    };
    const status = extractGitStatusData(data);
    expect(status.counts.staged).toBe(3);
    expect(status.counts.unstaged).toBe(1);
    expect(status.counts.untracked).toBe(0);
  });

  it('handles empty data with safe defaults', () => {
    const status = extractGitStatusData({});
    expect(status.branch.branch).toBe('unknown');
    expect(status.files.staged).toEqual([]);
    expect(status.files.unstaged).toEqual([]);
    expect(status.files.untracked).toEqual([]);
    expect(status.counts.staged).toBe(0);
    expect(status.counts.unstaged).toBe(0);
    expect(status.counts.untracked).toBe(0);
  });
});

describe('getDiffLineClass', () => {
  it('returns diff-add for addition lines', () => {
    expect(getDiffLineClass('+new line')).toBe('diff-add');
    expect(getDiffLineClass('+++ /dev/null')).toBe('diff-add');
  });

  it('returns diff-del for deletion lines', () => {
    expect(getDiffLineClass('-removed line')).toBe('diff-del');
    expect(getDiffLineClass('--- a/file.txt')).toBe('diff-del');
  });

  it('returns diff-ctx for context lines', () => {
    expect(getDiffLineClass(' context line')).toBe('diff-ctx');
    expect(getDiffLineClass('@@ -1 +1 @@')).toBe('diff-ctx');
    expect(getDiffLineClass('')).toBe('diff-ctx');
  });

  it('handles edge cases', () => {
    expect(getDiffLineClass('+')).toBe('diff-add'); // Just plus sign
    expect(getDiffLineClass('-')).toBe('diff-del'); // Just minus sign
    expect(getDiffLineClass('   ')).toBe('diff-ctx'); // Spaces
  });
});

describe('git status workflow integration', () => {
  it('models a complete status with changes', () => {
    const data: Record<string, unknown> = {
      Branch: 'feature-branch',
      TrackingBranch: 'origin/feature-branch',
      Ahead: 2,
      Behind: 0,
      Staged: [
        { path: 'src/feature.ts', state: 'A' },
        { path: 'src/util.ts', state: 'M' },
      ],
      Unstaged: [{ path: 'README.md', state: 'M' }],
      Untracked: [{ path: 'temp.log', state: '??' }],
    };

    const status = extractGitStatusData(data);
    expect(status.branch.branch).toBe('feature-branch');
    expect(status.branch.trackingBranch).toBe('origin/feature-branch');
    expect(status.branch.ahead).toBe(2);
    expect(status.counts.staged).toBe(2);
    expect(status.counts.unstaged).toBe(1);
    expect(status.counts.untracked).toBe(1);
  });

  it('models a clean working tree', () => {
    const data: Record<string, unknown> = {
      Branch: 'main',
      TrackingBranch: 'origin/main',
      Ahead: 0,
      Behind: 0,
      Staged: [],
      Unstaged: [],
      Untracked: [],
    };

    const status = extractGitStatusData(data);
    expect(status.counts.staged).toBe(0);
    expect(status.counts.unstaged).toBe(0);
    expect(status.counts.untracked).toBe(0);
  });

  it('models a diverged branch', () => {
    const data: Record<string, unknown> = {
      Branch: 'main',
      TrackingBranch: 'origin/main',
      Ahead: 3,
      Behind: 5,
    };

    const branch = extractBranchInfo(data);
    expect(branch.ahead).toBe(3);
    expect(branch.behind).toBe(5);
    expect(branch.trackingBranch).toBe('origin/main');
  });

  it('models untracked-only changes', () => {
    const data: Record<string, unknown> = {
      Branch: 'main',
      Untracked: [{ path: 'build/output.exe', state: '??' }],
    };

    const files = extractFileLists(data);
    expect(files.untracked).toHaveLength(1);
  });
});

/**
 * The panel is fed by two producers that disagree: the PowerShell object it was spawned from
 * (PascalCase, string states) and the `git.status` RPC it refreshes with (camelCase, ordinal
 * enums). The widget renders one shape, so the reply is normalised into it — without this, a
 * stage or a commit refreshed the panel into blank fields.
 */
describe('normalizeStatusReply', () => {
  it('converts an RPC reply into the shape the widget renders', () => {
    const normalized = normalizeStatusReply({
      branch: 'main',
      trackingBranch: 'origin/main',
      ahead: 2,
      behind: 1,
      staged: [{ path: 'src/app.ts', state: 1 }],
      unstaged: [{ path: 'README.md', state: 1 }],
      untracked: [{ path: 'notes.md', state: 6 }],
      hasConflicts: false,
    });

    expect(normalized.Branch).toBe('main');
    expect(normalized.TrackingBranch).toBe('origin/main');
    expect(normalized.Ahead).toBe(2);
    expect(normalized.Behind).toBe(1);
    expect(normalized.Staged).toEqual([{ path: 'src/app.ts', state: 'Modified' }]);
    expect(normalized.Untracked).toEqual([{ path: 'notes.md', state: 'Untracked' }]);
    expect(normalized.HasConflicts).toBe(false);
  });

  it('round-trips through the widget extractor', () => {
    const normalized = normalizeStatusReply({
      branch: 'dev',
      staged: [{ path: 'a.ts', state: 0 }],
      unstaged: [],
      untracked: [],
    });

    const extracted = extractGitStatusData(normalized);
    expect(extracted.branch.branch).toBe('dev');
    expect(extracted.files.staged).toEqual([{ path: 'a.ts', state: 'Added' }]);
    expect(extracted.counts.staged).toBe(1);
  });

  it('fills safe defaults for an empty reply, rather than producing undefined fields', () => {
    const normalized = normalizeStatusReply({});
    expect(normalized.Branch).toBe('unknown');
    expect(normalized.Staged).toEqual([]);
    expect(normalized.HasConflicts).toBe(false);
  });
});

/** The ordinal IS the contract — the C# enum has no string converter on this path. */
describe('fileStateName', () => {
  it('maps the ordinal the RPC actually sends', () => {
    expect(fileStateName(0)).toBe('Added');
    expect(fileStateName(2)).toBe('Deleted');
    expect(fileStateName(6)).toBe('Untracked');
  });

  it('passes a name through, so a future string converter needs no change here', () => {
    expect(fileStateName('Modified')).toBe('Modified');
  });

  it('degrades instead of throwing on something unexpected', () => {
    expect(fileStateName(99)).toBe('99');
    expect(fileStateName(null)).toBe('');
    expect(fileStateName(undefined)).toBe('');
  });
});

describe('diffLinePrefix', () => {
  it('maps the ordinals the daemon sends', () => {
    expect([0, 1, 2].map(diffLinePrefix)).toEqual([' ', '+', '-']);
  });

  it('accepts names in either spelling', () => {
    expect(diffLinePrefix('addition')).toBe('+');
    expect(diffLinePrefix('Deletion')).toBe('-');
    expect(diffLinePrefix('context')).toBe(' ');
  });

  it('treats anything unknown as context', () => {
    expect(diffLinePrefix(9)).toBe(' ');
    expect(diffLinePrefix(undefined)).toBe(' ');
  });
});

describe('hunkPatch', () => {
  const hunk = { header: '@@ -1,3 +1,3 @@', lines: [' a', '-b', '+B', ' c'], selected: true };

  it('carries the file header git apply requires and ends in a newline', () => {
    expect(hunkPatch('f.txt', null, hunk)).toBe(
      '--- a/f.txt\n+++ b/f.txt\n@@ -1,3 +1,3 @@\n a\n-b\n+B\n c\n'
    );
  });

  it('names the old path of a renamed file', () => {
    expect(hunkPatch('new.txt', 'old.txt', hunk).split('\n').slice(0, 2)).toEqual([
      '--- a/old.txt',
      '+++ b/new.txt',
    ]);
  });
});

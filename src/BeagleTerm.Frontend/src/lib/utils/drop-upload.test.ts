import { describe, it, expect, vi, beforeEach } from 'vitest';

// Mock sessionManagerStore (used by isTransferEligible in source.ts)
const mockGetSessionManager = vi.fn();
vi.mock('$lib/stores/session-manager.svelte', () => ({
  sessionManagerStore: {
    getSessionManager: (...args: unknown[]) => mockGetSessionManager(...args),
  },
}));

import {
  getDropEligibilityError,
  validateDropFiles,
  getDropZoneLabel,
} from '$lib/utils/drop-upload';

beforeEach(() => {
  mockGetSessionManager.mockReset();
});

describe('getDropEligibilityError', () => {
  it('returns error when sessionManagerId is undefined', () => {
    expect(getDropEligibilityError(undefined)).toBe('No active session');
  });

  it('allows local sessions — a local drop is a copy through the same tree upload', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'local', connectionUri: null });
    expect(getDropEligibilityError('sm-local')).toBeNull();
  });

  it('returns error for a session manager the store does not know', () => {
    mockGetSessionManager.mockReturnValue(undefined);
    expect(getDropEligibilityError('sm-gone')).toContain('connected session');
  });

  it('returns null for SSH sessions', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'ssh', connectionUri: 'ssh://host' });
    expect(getDropEligibilityError('sm-ssh')).toBeNull();
  });

  it('returns null for WSL sessions', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'wsl', connectionUri: 'wsl://Ubuntu' });
    expect(getDropEligibilityError('sm-wsl')).toBeNull();
  });
});

describe('validateDropFiles', () => {
  function makeDataTransfer(
    files: Array<{ name: string; size: number; path?: string; isDirectory?: boolean }>
  ): DataTransfer {
    const fileList = files.map((f) => {
      const file = new File(['x'.repeat(Math.min(f.size, 100))], f.name);
      Object.defineProperty(file, 'size', { value: f.size });
      if (f.path !== undefined) {
        Object.defineProperty(file, 'path', { value: f.path });
      }
      return file;
    });

    // WebView2 answers a folder's DataTransferItem with a directory entry; mirror that.
    const items = files.map((f) => ({
      webkitGetAsEntry: () => ({ isDirectory: !!f.isDirectory, isFile: !f.isDirectory })
    }));

    return {
      files: {
        length: fileList.length,
        item: (i: number) => fileList[i],
        [Symbol.iterator]: function* () {
          for (let i = 0; i < fileList.length; i++) yield fileList[i];
        },
        ...Object.fromEntries(fileList.map((f, i) => [i, f])),
      },
      items,
    } as unknown as DataTransfer;
  }

  it('reports a dropped folder as a directory with its path, uncapped', () => {
    const dt = makeDataTransfer([
      { name: 'proj', size: 0, path: 'C:\\work\\proj', isDirectory: true },
      { name: 'big.iso', size: 900 * 1024 * 1024, path: 'C:\\work\\big.iso' }
    ]);

    const capped = validateDropFiles(dt);
    expect(capped.ok).toBe(false);

    const tree = validateDropFiles(dt, { enforceSizeLimit: false });
    expect(tree.ok).toBe(true);
    if (tree.ok) {
      expect(tree.files).toEqual([
        { name: 'proj', path: 'C:\\work\\proj', size: 0, isDirectory: true },
        { name: 'big.iso', path: 'C:\\work\\big.iso', size: 900 * 1024 * 1024, isDirectory: false }
      ]);
    }
  });

  it('returns error when no files', () => {
    const dt = { files: { length: 0 } } as unknown as DataTransfer;
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.error).toBe('No files dropped');
    }
  });

  it('returns error when files is null', () => {
    const dt = { files: null } as unknown as DataTransfer;
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(false);
  });

  it('rejects files without path property', () => {
    const dt = makeDataTransfer([{ name: 'test.txt', size: 100 }]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.error).toContain('file path not available');
    }
  });

  it('rejects files exceeding 100MB', () => {
    const dt = makeDataTransfer([{ name: 'huge.bin', size: 101 * 1024 * 1024, path: '/work/huge.bin' }]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.error).toContain('exceeds 100MB limit');
    }
  });

  it('accepts valid files with path', () => {
    const dt = makeDataTransfer([
      { name: 'readme.md', size: 1024, path: 'C:\\Users\\test\\readme.md' },
    ]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.files).toHaveLength(1);
      expect(result.files[0].name).toBe('readme.md');
      expect(result.files[0].path).toBe('C:\\Users\\test\\readme.md');
      expect(result.files[0].size).toBe(1024);
    }
  });

  it('accepts multiple valid files', () => {
    const dt = makeDataTransfer([
      { name: 'a.txt', size: 100, path: '/work/a.txt' },
      { name: 'b.txt', size: 200, path: '/work/b.txt' },
    ]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.files).toHaveLength(2);
    }
  });

  it('accepts files exactly at 100MB', () => {
    const dt = makeDataTransfer([
      { name: 'exact.bin', size: 100 * 1024 * 1024, path: '/work/exact.bin' },
    ]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(true);
  });
});

describe('getDropZoneLabel', () => {
  it('shows hostname and cwd when both available', () => {
    expect(getDropZoneLabel('myhost', '/home/user')).toBe('Drop to attach on myhost — folders copy to /home/user');
  });

  it('shows only hostname when cwd is missing', () => {
    expect(getDropZoneLabel('myhost', undefined)).toBe('Drop to attach on myhost');
  });

  it('shows generic label when nothing available', () => {
    expect(getDropZoneLabel(undefined, undefined)).toBe('Drop to attach');
  });

  it('shows generic label when hostname is empty', () => {
    expect(getDropZoneLabel('', '')).toBe('Drop to attach');
  });
});

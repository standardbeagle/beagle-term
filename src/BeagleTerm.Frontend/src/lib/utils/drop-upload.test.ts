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

  it('returns error for local sessions', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'local', connectionUri: null });
    const error = getDropEligibilityError('sm-local');
    expect(error).toContain('only available for remote sessions');
  });

  it('returns error for docker sessions', () => {
    mockGetSessionManager.mockReturnValue({ connectionKind: 'docker', connectionUri: 'docker://c' });
    const error = getDropEligibilityError('sm-docker');
    expect(error).toContain('only available for remote sessions');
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
  function makeDataTransfer(files: Array<{ name: string; size: number; path?: string }>): DataTransfer {
    const fileList = files.map((f) => {
      const file = new File(['x'.repeat(Math.min(f.size, 100))], f.name);
      Object.defineProperty(file, 'size', { value: f.size });
      if (f.path !== undefined) {
        Object.defineProperty(file, 'path', { value: f.path });
      }
      return file;
    });

    return {
      files: {
        length: fileList.length,
        item: (i: number) => fileList[i],
        [Symbol.iterator]: function* () {
          for (let i = 0; i < fileList.length; i++) yield fileList[i];
        },
        ...Object.fromEntries(fileList.map((f, i) => [i, f])),
      },
    } as unknown as DataTransfer;
  }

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
    const dt = makeDataTransfer([{ name: 'huge.bin', size: 101 * 1024 * 1024, path: '/tmp/huge.bin' }]);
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
      { name: 'a.txt', size: 100, path: '/tmp/a.txt' },
      { name: 'b.txt', size: 200, path: '/tmp/b.txt' },
    ]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.files).toHaveLength(2);
    }
  });

  it('accepts files exactly at 100MB', () => {
    const dt = makeDataTransfer([
      { name: 'exact.bin', size: 100 * 1024 * 1024, path: '/tmp/exact.bin' },
    ]);
    const result = validateDropFiles(dt);
    expect(result.ok).toBe(true);
  });
});

describe('getDropZoneLabel', () => {
  it('shows hostname and cwd when both available', () => {
    expect(getDropZoneLabel('myhost', '/home/user')).toBe('Drop to upload to myhost:/home/user');
  });

  it('shows only hostname when cwd is missing', () => {
    expect(getDropZoneLabel('myhost', undefined)).toBe('Drop to upload to myhost');
  });

  it('shows generic label when nothing available', () => {
    expect(getDropZoneLabel(undefined, undefined)).toBe('Drop to upload');
  });

  it('shows generic label when hostname is empty', () => {
    expect(getDropZoneLabel('', '')).toBe('Drop to upload');
  });
});

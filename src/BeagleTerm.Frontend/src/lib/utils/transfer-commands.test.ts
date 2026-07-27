import { describe, it, expect } from 'vitest';
import { parseTransferCommand } from './transfer-commands';

describe('parseTransferCommand', () => {
  // -- /download ---------------------------------------------------------

  describe('/download', () => {
    it('parses remote path only', () => {
      const result = parseTransferCommand('/download /var/log/syslog', 'sess-1');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:download',
          path: '/var/log/syslog',
          localPath: undefined,
          sessionId: 'sess-1',
        },
      });
    });

    it('parses remote path with local destination', () => {
      const result = parseTransferCommand('/download /etc/hosts C:\\tmp\\hosts', 'sess-1');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:download',
          path: '/etc/hosts',
          localPath: 'C:\\tmp\\hosts',
          sessionId: 'sess-1',
        },
      });
    });

    it('returns error when no path given', () => {
      const result = parseTransferCommand('/download', 'sess-1');
      expect(result).toEqual({
        ok: false,
        error: 'Usage: /download <remote-path> [local-path]',
      });
    });

    it('passes undefined sessionId when none provided', () => {
      const result = parseTransferCommand('/download /tmp/file.txt', undefined);
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect(result.payload.sessionId).toBeUndefined();
      }
    });
  });

  // -- /upload -----------------------------------------------------------

  describe('/upload', () => {
    it('parses local path only', () => {
      const result = parseTransferCommand('/upload C:\\docs\\report.pdf', 'sess-2');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: 'C:\\docs\\report.pdf',
          remotePath: undefined,
          sessionId: 'sess-2',
        },
      });
    });

    it('parses local path with remote destination', () => {
      const result = parseTransferCommand('/upload C:\\docs\\report.pdf /home/user/report.pdf', 'sess-2');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: 'C:\\docs\\report.pdf',
          remotePath: '/home/user/report.pdf',
          sessionId: 'sess-2',
        },
      });
    });

    it('returns error when no path given', () => {
      const result = parseTransferCommand('/upload', 'sess-2');
      expect(result).toEqual({
        ok: false,
        error: 'Usage: /upload <local-path> [remote-path]',
      });
    });
  });

  // -- /sync -------------------------------------------------------------

  describe('/sync', () => {
    it('parses sync down with default path', () => {
      const result = parseTransferCommand('/sync down', 'sess-3');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:download',
          path: '.',
          sessionId: 'sess-3',
          recursive: true,
        },
      });
    });

    it('parses sync down with explicit path', () => {
      const result = parseTransferCommand('/sync down /var/www', 'sess-3');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:download',
          path: '/var/www',
          sessionId: 'sess-3',
          recursive: true,
        },
      });
    });

    it('parses sync up with default path', () => {
      const result = parseTransferCommand('/sync up', 'sess-3');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: '.',
          sessionId: 'sess-3',
        },
      });
    });

    it('parses sync up with explicit path', () => {
      const result = parseTransferCommand('/sync up /home/user/project', 'sess-3');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: '/home/user/project',
          sessionId: 'sess-3',
        },
      });
    });

    it('returns error for missing direction', () => {
      const result = parseTransferCommand('/sync', 'sess-3');
      expect(result).toEqual({
        ok: false,
        error: 'Usage: /sync <down|up> [path]',
      });
    });

    it('returns error for invalid direction', () => {
      const result = parseTransferCommand('/sync left', 'sess-3');
      expect(result).toEqual({
        ok: false,
        error: 'Usage: /sync <down|up> [path]',
      });
    });
  });

  // -- non-transfer commands ---------------------------------------------

  describe('non-transfer commands', () => {
    it('returns null for unknown commands', () => {
      expect(parseTransferCommand('/help', undefined)).toBeNull();
    });

    it('returns null for /x command', () => {
      expect(parseTransferCommand('/x htop', undefined)).toBeNull();
    });

    it('returns null for plain text', () => {
      expect(parseTransferCommand('Get-Process', undefined)).toBeNull();
    });
  });

  // -- edge cases --------------------------------------------------------

  describe('edge cases', () => {
    it('handles extra whitespace', () => {
      const result = parseTransferCommand('  /download   /tmp/file.txt  ', 'sess-1');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect(result.payload.type).toBe('transfer:download');
        expect((result.payload as any).path).toBe('/tmp/file.txt');
      }
    });

    it('is case-insensitive for the command', () => {
      const result = parseTransferCommand('/DOWNLOAD /tmp/file.txt', 'sess-1');
      expect(result?.ok).toBe(true);
    });

    it('is case-insensitive for sync direction', () => {
      const result = parseTransferCommand('/sync DOWN /tmp', 'sess-1');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect(result.payload.type).toBe('transfer:download');
      }
    });
  });
});

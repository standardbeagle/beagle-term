import { describe, it, expect } from 'vitest';
import { parseTransferCommand, tokenizeTransferCommand } from './transfer-commands';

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
    const ctx = { sessionManagerId: 'sm-3', cwd: '/home/u/work' };

    it('sync up is a TREE upload into the session cwd, not a single-file upload', () => {
      const result = parseTransferCommand('/sync up C:\\src\\project', 'sess-3', ctx);
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:uploadTree',
          localPaths: ['C:\\src\\project'],
          targetDir: '/home/u/work',
          sessionManagerId: 'sm-3',
          sessionId: 'sess-3',
        },
      });
    });

    it('sync up takes an explicit remote directory', () => {
      const result = parseTransferCommand('/sync up /home/user/project /srv/in', 'sess-3', ctx);
      expect(result?.ok && result.payload).toMatchObject({
        type: 'transfer:uploadTree',
        localPaths: ['/home/user/project'],
        targetDir: '/srv/in',
      });
    });

    it('sync up needs a local folder: there is no local cwd to default to', () => {
      expect(parseTransferCommand('/sync up', 'sess-3', ctx)).toEqual({
        ok: false,
        error: 'Usage: /sync up <local-folder> [remote-dir]',
      });
    });

    it('sync up without a known session cwd asks for the remote directory', () => {
      const result = parseTransferCommand('/sync up /home/user/project', 'sess-3');
      expect(result?.ok).toBe(false);
    });

    it('sync down is refused rather than sent as a one-file download', () => {
      const result = parseTransferCommand('/sync down /var/www', 'sess-3', ctx);
      expect(result?.ok).toBe(false);
      if (result && !result.ok) expect(result.error).toContain('/download');
    });

    it('returns error for missing direction', () => {
      expect(parseTransferCommand('/sync', 'sess-3')).toEqual({
        ok: false,
        error: 'Usage: /sync up <local-folder> [remote-dir]',
      });
    });

    it('returns error for invalid direction', () => {
      expect(parseTransferCommand('/sync left', 'sess-3')).toEqual({
        ok: false,
        error: 'Usage: /sync up <local-folder> [remote-dir]',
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
      const result = parseTransferCommand('/sync UP /tmp/dir /srv', 'sess-1');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect(result.payload.type).toBe('transfer:uploadTree');
      }
    });
  });

  // -- quoted paths --------------------------------------------------------

  describe('quoted paths', () => {
    it('keeps a double-quoted Windows path with spaces whole', () => {
      const result = parseTransferCommand('/upload "C:\\My Files\\a.txt" /tmp/a.txt', 'sess-1');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: 'C:\\My Files\\a.txt',
          remotePath: '/tmp/a.txt',
          sessionId: 'sess-1',
        },
      });
    });

    it('quotes either argument of /download', () => {
      const result = parseTransferCommand(`/download '/var/my logs/app.log' "C:\\Users\\me\\My Docs"`, 's');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect((result.payload as any).path).toBe('/var/my logs/app.log');
        expect((result.payload as any).localPath).toBe('C:\\Users\\me\\My Docs');
      }
    });

    it('quotes the folder and the target of /sync up', () => {
      const result = parseTransferCommand('/sync up "C:\\My Project" "/srv/my app"', 's');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect((result.payload as any).localPaths).toEqual(['C:\\My Project']);
        expect((result.payload as any).targetDir).toBe('/srv/my app');
      }
    });

    it('reports an unterminated quote instead of guessing', () => {
      const result = parseTransferCommand('/upload "C:\\My Files\\a.txt /tmp/a.txt', 's');
      expect(result?.ok).toBe(false);
    });

    it('does not claim a non-transfer command with an odd quote', () => {
      expect(parseTransferCommand(`echo "it's`, 's')).toBeNull();
    });
  });

  describe('tokenizeTransferCommand', () => {
    it('leaves backslashes in a Windows path alone', () => {
      expect(tokenizeTransferCommand('/upload C:\\Users\\me\\a.txt')).toEqual(['/upload', 'C:\\Users\\me\\a.txt']);
    });

    it('treats a backslash before a space as an escaped space', () => {
      expect(tokenizeTransferCommand('/download /tmp/my\\ file.txt out')).toEqual(
        ['/download', '/tmp/my file.txt', 'out']);
    });

    it('joins a quoted run to the word it sits in', () => {
      expect(tokenizeTransferCommand('/upload C:\\"My Files"\\a.txt')).toEqual(['/upload', 'C:\\My Files\\a.txt']);
    });

    it('lets one kind of quote carry the other', () => {
      expect(tokenizeTransferCommand(`/upload "it's here.txt"`)).toEqual(['/upload', "it's here.txt"]);
    });

    it('keeps an empty quoted argument', () => {
      expect(tokenizeTransferCommand('/upload "" x')).toEqual(['/upload', '', 'x']);
    });

    it('returns null for an unterminated quote', () => {
      expect(tokenizeTransferCommand('/upload "abc')).toBeNull();
    });
  });
});

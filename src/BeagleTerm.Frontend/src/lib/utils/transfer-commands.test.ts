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
      const result = parseTransferCommand('/download /work/file.txt', undefined);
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

    it.each([
      ['public/assets', '/home/u/work/public/assets'],
      ['../other', '/home/u/other'],
      ['~/in', '~/in'],
    ])('sync up reads the remote directory %s from the session cwd', (typed, targetDir) => {
      const result = parseTransferCommand(`/sync up /home/user/project ${typed}`, 'sess-3', ctx);
      expect(result?.ok && result.payload).toMatchObject({ type: 'transfer:uploadTree', targetDir });
    });

    it('sync up refuses a relative remote directory while the session cwd is not known', () => {
      expect(parseTransferCommand('/sync up /home/user/project public', 'sess-3')?.ok).toBe(false);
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

    it('sync down sends the whole folder as a downloadTree, recursive by definition', () => {
      expect(parseTransferCommand('/sync down /var/www', 'sess-3', ctx)).toEqual({
        ok: true,
        payload: {
          type: 'transfer:downloadTree',
          path: '/var/www',
          localDir: undefined,
          sessionManagerId: ctx.sessionManagerId,
          sessionId: 'sess-3',
        },
      });
    });

    it('sync down resolves a relative folder against the session cwd, dots included', () => {
      const result = parseTransferCommand('/sync down ../site/./assets', 'sess-3', { ...ctx, cwd: '/srv/in/app' });
      expect(result?.ok && result.payload).toMatchObject({ type: 'transfer:downloadTree', path: '/srv/in/site/assets' });
    });

    it('sync down on a local Windows session joins in its own dialect', () => {
      const result = parseTransferCommand('/sync down "my proj" D:\\Backups', 'sess-3', { cwd: 'C:\\Users\\me' });
      expect(result?.ok && result.payload).toMatchObject({ path: 'C:\\Users\\me\\my proj', localDir: 'D:\\Backups' });
    });

    it('sync down keeps ~ for the host to expand', () => {
      const result = parseTransferCommand('/sync down ~/proj', 'sess-3');
      expect(result?.ok && result.payload).toMatchObject({ path: '~/proj' });
    });

    it('sync down without a folder, or a relative one with no known cwd, says how', () => {
      expect(parseTransferCommand('/sync down', 'sess-3', ctx)).toEqual({
        ok: false, error: 'Usage: /sync down <remote-dir> [local-dir]',
      });
      const result = parseTransferCommand('/sync down proj', 'sess-3');
      expect(result?.ok).toBe(false);
      if (result && !result.ok) expect(result.error).toContain('absolute');
    });

    it('returns error for missing direction', () => {
      expect(parseTransferCommand('/sync', 'sess-3')).toEqual({
        ok: false,
        error: 'Usage: /sync up <local-folder> [remote-dir]  |  /sync down <remote-dir> [local-dir]',
      });
    });

    it('returns error for invalid direction', () => {
      expect(parseTransferCommand('/sync left', 'sess-3')).toEqual({
        ok: false,
        error: 'Usage: /sync up <local-folder> [remote-dir]  |  /sync down <remote-dir> [local-dir]',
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
      const result = parseTransferCommand('  /download   /work/file.txt  ', 'sess-1');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect(result.payload.type).toBe('transfer:download');
        expect((result.payload as any).path).toBe('/work/file.txt');
      }
    });

    it('is case-insensitive for the command', () => {
      const result = parseTransferCommand('/DOWNLOAD /work/file.txt', 'sess-1');
      expect(result?.ok).toBe(true);
    });

    it('is case-insensitive for sync direction', () => {
      const result = parseTransferCommand('/sync UP /work/dir /srv', 'sess-1');
      expect(result?.ok).toBe(true);
      if (result?.ok) {
        expect(result.payload.type).toBe('transfer:uploadTree');
      }
    });
  });

  // -- quoted paths --------------------------------------------------------

  describe('quoted paths', () => {
    it('keeps a double-quoted Windows path with spaces whole', () => {
      const result = parseTransferCommand('/upload "C:\\My Files\\a.txt" /work/a.txt', 'sess-1');
      expect(result).toEqual({
        ok: true,
        payload: {
          type: 'transfer:upload',
          localPath: 'C:\\My Files\\a.txt',
          remotePath: '/work/a.txt',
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
      const result = parseTransferCommand('/upload "C:\\My Files\\a.txt /work/a.txt', 's');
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
      expect(tokenizeTransferCommand('/download /work/my\\ file.txt out')).toEqual(
        ['/download', '/work/my file.txt', 'out']);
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

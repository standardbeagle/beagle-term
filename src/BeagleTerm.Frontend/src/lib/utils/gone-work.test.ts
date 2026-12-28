import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { describeGone, parseGone, reopenedNote, type GoneWork } from './gone-work';
import { useFormats, viewerFormats, type ViewerFormats } from './formats.svelte';
import { lostSessionAction, parseContinuable } from './process-resume';

const at = Date.parse('2026-01-05T03:12:00Z');
const now = Date.parse('2026-01-05T08:00:00Z');
const shell: GoneWork = { cause: 'machine', at, shell: true, folder: 'there', cwd: '/work/api' };
let had: ViewerFormats;
beforeEach(() => { had = viewerFormats(); useFormats({ ...had, locale: 'en-GB', timeZone: 'UTC', hourCycle: 'h23' }); });
afterEach(() => useFormats(had));

describe('what a restart of the computer took', () => {
  it('reads the daemon\'s answer, and drops a line that holds a key', () => {
    const wire = (line: string) => ({ p: { restart: true, cwd: '/work/api', gone: {
      cause: 'machine', at: '2026-01-05T03:12:00Z', shell: true, folder: 'there', program: { name: 'npm', line } } } });
    expect(parseContinuable(wire('npm run dev')).p.gone).toEqual({ ...shell, program: { name: 'npm', line: 'npm run dev' } });
    expect(parseContinuable(wire('npm\rrm x')).p.gone?.program).toEqual({ name: 'npm' });
    expect(parseContinuable({ p: { restart: true } }).p.gone).toBeUndefined();
    expect(parseGone({ cause: 'machine' })).toBeUndefined();
    expect(parseGone({ shell: true, program: { name: 'deploy', line: null, withheld: true } })?.program).toEqual({ name: 'deploy', withheld: true });
  });

  it('says it in the user\'s time, and what ran', () => {
    expect(reopenedNote({ ...shell, program: { name: 'npm', line: 'npm run dev' } }, 'local', now))
      .toEqual({ message: 'Reopened after your computer restarted at 03:12. npm was running.', line: 'npm run dev' });
    expect(describeGone({ cause: 'machine', at, shell: false }, 'local', now)).toBe('This terminal ended when your computer restarted at 03:12.');
  });

  it('says that a command was left out, and why', () => {
    const note = reopenedNote({ ...shell, program: { name: 'deploy', withheld: true } }, 'local', now);
    expect(note.line).toBeUndefined();
    expect(note.message).toContain('deploy was running. The rest of its command was not kept, because it may hold a password or a key.');
  });

  it('never calls it a restart when that is not proven', () => {
    expect(describeGone({ cause: 'unknown', shell: false }, 'local', now)).toBe('This terminal ended when your computer restarted or you signed out.');
  });

  it('says why a shell was not reopened, and what to do', () => {
    expect(describeGone({ ...shell, folder: 'gone' }, 'local', now)).toContain('/work/api is no longer there. Choose another one');
    expect(describeGone({ ...shell, folder: 'unreachable' }, 'local', now)).toContain("/work/api can't be reached yet. Connect its drive or network");
    expect(describeGone({ ...shell, folder: 'unknown', cwd: undefined }, 'local', now)).toContain('not known. Choose one');
  });

  it('a shell opens as a shell, whatever its program could resume', () => {
    const entry = { reason: 'daemon-restarted', restart: () => {}, resume: () => {}, resumeCommand: () => ({ argv: ['claude'] }) };
    expect(lostSessionAction({ ...entry, gone: () => shell }, 'p')).toBe('restart');
    expect(lostSessionAction({ ...entry, gone: () => ({ ...shell, shell: false }) }, 'p')).toBe('resume');
  });
});

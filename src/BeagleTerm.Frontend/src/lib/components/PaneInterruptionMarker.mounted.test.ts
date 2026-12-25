// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach, beforeEach } from 'vitest';

// Mounts the REAL component; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

const h = vi.hoisted(() => ({
  restart: vi.fn(),
  resume: vi.fn(),
  resumeCommand: undefined as { argv: string[]; cwd?: string } | undefined,
  dismissLostSession: vi.fn(),
  dismissSession: vi.fn(),
  takeOverProcess: vi.fn(),
  reason: 'daemon-restarted' as string,
  needsCwd: false,
  gone: undefined as unknown,
  noteReopened: vi.fn(),
  runsAgain: false
}));

vi.mock('$lib/stores/interruptions.svelte', () => ({
  interruptions: {
    reasonFor: () => h.reason,
    entryFor: () => ({ sessionManagerId: 'sm-1', restart: h.restart, resume: h.resume, resumeCommand: () => h.resumeCommand, restartNeedsCwd: () => h.needsCwd, runsAgain: () => h.runsAgain, holderClientId: 'client-other', gone: () => h.gone }),
    dismissSession: (...a: unknown[]) => h.dismissSession(...a)
  },
  describeLostSession: (...a: unknown[]) => (a[3] ? 'It was not run again.' : 'The session server restarted; this terminal ended.')
}));
vi.mock('$lib/stores/process.svelte', () => ({
  processStore: { attachProcess: vi.fn(), takeOverProcess: (...a: unknown[]) => h.takeOverProcess(...a) }
}));
vi.mock('$lib/stores/desktop.svelte', () => ({
  desktopStore: { dismissLostSession: (...a: unknown[]) => h.dismissLostSession(...a), noteReopened: (...a: unknown[]) => h.noteReopened(...a) }
}));

import { mount, unmount, tick } from 'svelte';
import PaneInterruptionMarker from './PaneInterruptionMarker.svelte';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

async function mountMarker(reason: string) {
  h.reason = reason;
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(PaneInterruptionMarker, { target: host, props: { sessionId: 'p-1' } } as never) as Record<string, unknown>;
  await tick();
}

beforeEach(() => {
  h.restart.mockReset();
  h.resume.mockReset();
  h.resumeCommand = undefined;
  h.dismissLostSession.mockReset();
  h.dismissSession.mockReset();
  h.takeOverProcess.mockReset();
  h.noteReopened.mockReset();
  h.gone = undefined;
});

afterEach(() => {
  if (mounted) unmount(mounted);
  mounted = null;
  host?.remove();
  host = null;
});

async function click(testId: string) {
  (host!.querySelector(`[data-testid="${testId}"]`) as HTMLButtonElement).click();
  // The restart may be async (an alias expanded first): let it settle, then render.
  await Promise.resolve();
  await Promise.resolve();
  await tick();
}

const clickRestart = () => click('restart-interruption');

describe('PaneInterruptionMarker Restart', () => {
  beforeEach(() => mountMarker('daemon-restarted'));

  it('dismisses the tombstone once the restart says it started', async () => {
    h.restart.mockResolvedValue({ ok: true });
    await clickRestart();
    expect(h.restart).toHaveBeenCalledWith('p-1');
    expect(h.dismissLostSession).toHaveBeenCalledWith('p-1');
  });

  // A refused restart used to dismiss the tombstone anyway, with the reason posted to whichever
  // tab was in front — so clicking Restart made the pane go quiet and nothing ran.
  it('keeps the marker and shows why when the restart was refused', async () => {
    h.restart.mockReturnValue({ ok: false, message: 'Not restarted: no directory.' });
    await clickRestart();
    expect(h.dismissLostSession).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toBe('Not restarted: no directory.');
    expect(host!.querySelector('[data-testid="restart-interruption"]')).not.toBeNull();
  });

  it('keeps the marker when the restart throws', async () => {
    h.restart.mockRejectedValue(new Error('bridge down'));
    await clickRestart();
    expect(h.dismissLostSession).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toContain('bridge down');
  });

  it('Dismiss retires the lost session through the store (tombstone, record, inbox, dock card)', async () => {
    await click('dismiss-interruption');
    expect(h.dismissLostSession).toHaveBeenCalledWith('p-1');
  });
});

describe('PaneInterruptionMarker for a command that was cut off', () => {
  beforeEach(() => { h.runsAgain = true; });
  afterEach(() => { h.runsAgain = false; h.needsCwd = false; });
  const button = () => host!.querySelector('[data-testid="restart-interruption"]')?.textContent?.trim();

  it('says it was not run again, and offers to run it again', async () => {
    await mountMarker('daemon-restarted');
    expect(host!.querySelector('[data-testid="pane-interruption"]')?.textContent).toContain('It was not run again.');
    expect(button()).toBe('Run again');
    h.restart.mockResolvedValue({ ok: true });
    await clickRestart();
    expect(h.restart).toHaveBeenCalledWith('p-1');
  });

  it('still says it will ask for a directory', async () => {
    h.needsCwd = true;
    await mountMarker('daemon-restarted');
    expect(button()).toBe('Restart in…');
  });

  it("offers Resume when its program left a resume command: a press may use that", async () => {
    h.resumeCommand = { argv: ['deploy', '--resume', '7'] };
    await mountMarker('daemon-restarted');
    expect(host!.querySelector('[data-testid="resume-interruption"]')?.textContent?.trim()).toBe('Resume');
    expect(host!.querySelector('[data-testid="restart-interruption"]')).toBeNull();
  });
});

// A record from before rows carried `cwd`: Restart only ever said "Not restarted", and the user's
// one way out was Dismiss, which gave up the conversation. Now the user picks the directory —
// shown and editable, run only on confirm.
describe('PaneInterruptionMarker Restart in…', () => {
  const refusal = { ok: false, message: 'Not restarted: no directory.', chooseCwd: { suggested: '/home/u/proj' } };

  beforeEach(async () => {
    h.needsCwd = true;
    await mountMarker('daemon-restarted');
  });
  afterEach(() => { h.needsCwd = false; });

  const input = () => host!.querySelector('[data-testid="restart-cwd-input"]') as HTMLInputElement | null;

  it('says it will ask, and asks instead of failing, prefilled with the suggestion', async () => {
    expect(host!.querySelector('[data-testid="restart-interruption"]')?.textContent?.trim()).toBe('Restart in…');
    h.restart.mockReturnValue(refusal);
    await clickRestart();
    expect(h.restart).toHaveBeenCalledWith('p-1');
    expect(input()?.value).toBe('/home/u/proj');
    expect(host!.querySelector('[data-testid="restart-failure"]')).toBeNull();
    expect(h.dismissLostSession).not.toHaveBeenCalled();
  });

  it('runs only in the directory the user confirms, then settles the tombstone', async () => {
    h.restart.mockReturnValueOnce(refusal).mockResolvedValueOnce({ ok: true });
    await clickRestart();
    const box = input()!;
    box.value = '/srv/other';
    box.dispatchEvent(new Event('input', { bubbles: true }));
    await tick();
    expect(h.restart).toHaveBeenCalledTimes(1);
    await click('restart-cwd-confirm');
    expect(h.restart).toHaveBeenLastCalledWith('p-1', { cwd: '/srv/other' });
    expect(h.dismissLostSession).toHaveBeenCalledWith('p-1');
  });

  it('Cancel closes the choice and runs nothing', async () => {
    h.restart.mockReturnValue(refusal);
    await clickRestart();
    await click('restart-cwd-cancel');
    expect(input()).toBeNull();
    expect(h.restart).toHaveBeenCalledTimes(1);
    expect(host!.querySelector('[data-testid="restart-interruption"]')).not.toBeNull();
  });

  it('a restart refused in the chosen directory says why and keeps the tombstone', async () => {
    h.restart.mockReturnValueOnce(refusal).mockResolvedValueOnce({ ok: false, message: 'Not restarted: the tab is gone.' });
    await clickRestart();
    await click('restart-cwd-confirm');
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toBe('Not restarted: the tab is gone.');
    expect(h.dismissLostSession).not.toHaveBeenCalled();
  });
});

// Take over used to dismiss the marker as the attach left, so a refused takeover left a quiet pane.
describe('PaneInterruptionMarker Take over', () => {
  beforeEach(() => mountMarker('held-elsewhere'));

  it('names the holder and dismisses once the attach is answered', async () => {
    h.takeOverProcess.mockResolvedValue({ ok: true });
    await click('takeover-interruption');
    expect(h.takeOverProcess).toHaveBeenCalledWith('p-1', 'sm-1', 'client-other');
    expect(h.dismissSession).toHaveBeenCalledWith('p-1');
  });

  it('keeps the marker and shows why when the takeover was refused', async () => {
    h.takeOverProcess.mockResolvedValue({ ok: false, message: 'Not taken over: the host did not answer.' });
    await click('takeover-interruption');
    expect(h.dismissSession).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toBe('Not taken over: the host did not answer.');
    expect(host!.querySelector('[data-testid="takeover-interruption"]')).not.toBeNull();
  });
});

describe('PaneInterruptionMarker Resume (OSC 7577)', () => {
  it('offers Resume in place of Restart when the program recorded a resume command', async () => {
    h.resumeCommand = { argv: ['nvim', '-S', '/work/s.vim'], cwd: '/src' };
    await mountMarker('daemon-restarted');
    const button = host!.querySelector('[data-testid="resume-interruption"]') as HTMLButtonElement;
    expect(button?.textContent?.trim()).toBe('Resume');
    expect(button.title).toBe('Run nvim -S /work/s.vim in /src');
    expect(host!.querySelector('[data-testid="restart-interruption"]')).toBeNull();
  });

  it('runs the resume and dismisses the tombstone once it started', async () => {
    h.resumeCommand = { argv: ['htop'] };
    h.resume.mockResolvedValue({ ok: true });
    await mountMarker('daemon-restarted');
    await click('resume-interruption');
    expect(h.resume).toHaveBeenCalledWith('p-1');
    expect(h.restart).not.toHaveBeenCalled();
    expect(h.dismissLostSession).toHaveBeenCalledWith('p-1');
  });

  it('keeps the tombstone and says why when the resume did not start', async () => {
    h.resumeCommand = { argv: ['htop'] };
    h.resume.mockResolvedValue({ ok: false, message: 'Not restarted: the tab this terminal belonged to is no longer open.' });
    await mountMarker('daemon-restarted');
    await click('resume-interruption');
    expect(h.dismissLostSession).not.toHaveBeenCalled();
    expect(host!.querySelector('[data-testid="restart-failure"]')?.textContent).toContain('no longer open');
  });

  it('without a recorded command it is Restart, exactly as before', async () => {
    await mountMarker('daemon-restarted');
    expect(host!.querySelector('[data-testid="resume-interruption"]')).toBeNull();
    expect(host!.querySelector('[data-testid="restart-interruption"]')?.textContent?.trim()).toBe('Restart');
  });
});

describe('PaneInterruptionMarker after a restart of the computer', () => {
  const button = () => host!.querySelector('[data-testid="restart-interruption"]')?.textContent?.trim();
  const shell = { cause: 'machine', shell: true, folder: 'there', cwd: '/work/api', program: { name: 'npm', line: 'npm run dev' } };

  it('offers a command only as Run again', async () => {
    h.gone = { cause: 'machine', shell: false };
    await mountMarker('daemon-restarted');
    expect(button()).toBe('Run again');
    expect(h.restart).not.toHaveBeenCalled();
    h.restart.mockResolvedValue({ ok: true, executionId: 'e-2' });
    await clickRestart();
    expect(h.dismissLostSession).toHaveBeenCalledWith('p-1');
    expect(h.noteReopened).not.toHaveBeenCalled();
  });

  it('reopens a shell, whose new block names what ran', async () => {
    h.gone = shell;
    await mountMarker('daemon-restarted');
    expect(button()).toBe('Reopen');
    h.restart.mockResolvedValue({ ok: true, executionId: 'e-2' });
    await clickRestart();
    expect(h.noteReopened).toHaveBeenCalledWith('e-2', expect.objectContaining({ line: 'npm run dev' }));
  });

  it('asks for the folder when the shell\'s is gone, starting from it', async () => {
    h.gone = { ...shell, folder: 'gone' };
    await mountMarker('daemon-restarted');
    expect(button()).toBe('Reopen in…');
    await clickRestart();
    expect(h.restart).not.toHaveBeenCalled();
    expect((host!.querySelector('[data-testid="restart-cwd-input"]') as HTMLInputElement).value).toBe('/work/api');
  });
});

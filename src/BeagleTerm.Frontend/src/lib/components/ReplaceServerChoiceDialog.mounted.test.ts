// @vitest-environment happy-dom
import { describe, it, expect, vi, afterEach } from 'vitest';

// Mounts the REAL dialog; force Svelte's client build (see file-editor.test.ts).
vi.mock('svelte', async () => {
  const { default: pkg } = await import('svelte/package.json');
  const { createRequire } = await import('node:module');
  const { dirname, resolve } = await import('node:path');
  const packagePath = createRequire(import.meta.url).resolve('svelte/package.json');
  return vi.importActual<typeof import('svelte')>(resolve(dirname(packagePath), pkg.module));
});

vi.mock('$lib/stores/center-focus.svelte', () => ({
  centerFocus: { claimDialog: () => {}, releaseDialog: () => {} }
}));

import { mount, unmount, flushSync } from 'svelte';
import ReplaceServerChoiceDialog from './ReplaceServerChoiceDialog.svelte';
import { parseReplacePreview, type ReplaceChoiceHost } from '$lib/utils/server-replacement';

let host: HTMLElement | null = null;
let mounted: Record<string, unknown> | null = null;

const hub: ReplaceChoiceHost = {
  key: 'andy@hub:22',
  label: 'hub',
  preview: parseReplacePreview({
    total: 5, working: 3, needsInput: 1, idle: 1,
    terminals: [
      { processId: 'p1', name: 'claude', state: 'working', cwd: '~/work/core/agnt' },
      { processId: 'p2', name: 'claude', state: 'working', cwd: '~/work/core/bt-public' },
      { processId: 'p3', name: 'claude', state: 'working', cwd: '~/work/core/lci' },
      { processId: 'p4', name: 'codex', state: 'needs-input', cwd: '~/work/x' },
      { processId: 'p5', name: 'bash', state: 'idle', cwd: '~' }
    ]
  })
};
const quiet: ReplaceChoiceHost = { key: 'u@buildhost3:22', label: 'buildhost3', preview: parseReplacePreview({ total: 0, terminals: [] }) };
const unreachable: ReplaceChoiceHost = { key: 'u@ab:22', label: 'ab', preview: null, error: 'Could not ask u@ab:22 what is running on it' };

function render(hosts: ReplaceChoiceHost[]) {
  const onChoose = vi.fn();
  const onClose = vi.fn();
  host = document.createElement('div');
  document.body.appendChild(host);
  mounted = mount(ReplaceServerChoiceDialog, { target: host, props: { hosts, onChoose, onClose } });
  flushSync();
  return { el: host, onChoose, onClose };
}

afterEach(() => {
  if (mounted) unmount(mounted);
  host?.remove();
  mounted = null;
  host = null;
});

describe('ReplaceServerChoiceDialog', () => {
  it('a host the daemon will upgrade live: "Upgrade now — terminals keep running", listing only what restarts', () => {
    const liveHub: ReplaceChoiceHost = {
      key: 'andy@hub:22', label: 'hub',
      preview: parseReplacePreview({
        liveUpgrade: true, moving: 6, total: 0, working: 0, needsInput: 0, idle: 0, commands: 0, chats: 0, shells: 2,
        terminals: []
      })
    };
    const { el } = render([liveHub]);
    expect(el.querySelector('h2')!.textContent).toBe('Upgrade the session server on hub?');
    expect(el.querySelector('[data-testid="replace-choice-now"]')!.textContent!.trim()).toBe('Upgrade now — terminals keep running');
    expect(el.querySelector('[data-testid="replace-choice-idle"]')!.textContent!.trim()).toBe('Upgrade when idle');
    expect(el.querySelector('[data-testid="replace-choice-summary"]')!.textContent)
      .toBe('6 terminals keep running; 2 PowerShell tabs restart their session');
    expect(el.querySelectorAll('[data-testid="replace-choice-terminal"]')).toHaveLength(0);
    expect(el.textContent).not.toContain('stops every terminal');
    expect(el.textContent).not.toContain('stops 6');
  });

  it('says what will stop on the host before asking: the counts and each terminal by name and place', () => {
    const { el } = render([hub]);
    expect(el.querySelector('h2')!.textContent).toBe('Replace the session server on hub?');
    expect(el.querySelector('[data-testid="replace-choice-summary"]')!.textContent).toBe('5 terminals — 3 working, 1 waiting for you');
    const lines = [...el.querySelectorAll('[data-testid="replace-choice-terminal"]')].map((l) => l.textContent);
    expect(lines[0]).toBe('claude in ~/work/core/agnt — working');
    expect(lines).toContain('codex in ~/work/x — waiting for you');
    expect(lines).toContain('bash in ~ — idle');
  });

  it('offers Drain, then replace (focused, the default), Replace now — stops N terminals, and Keep older server', () => {
    const { el, onChoose } = render([hub]);
    const idle = el.querySelector<HTMLButtonElement>('[data-testid="replace-choice-idle"]')!;
    const now = el.querySelector<HTMLButtonElement>('[data-testid="replace-choice-now"]')!;
    const keep = el.querySelector<HTMLButtonElement>('[data-testid="replace-choice-keep"]')!;
    expect(idle.textContent!.trim()).toBe('Drain, then replace');
    expect(now.textContent!.trim()).toBe('Replace now — stops 5 terminals');
    expect(keep.textContent!.trim()).toBe('Keep older server');
    expect(el.textContent).toContain('with no deadline');
    expect(el.textContent).toContain('new terminals wait for the update while running ones continue');
    idle.click();
    now.click();
    keep.click();
    expect(onChoose.mock.calls).toEqual([['idle'], ['now'], ['keep']]);
  });

  it('Replace all lists every host with its own counts, and Replace now counts across them', () => {
    const { el } = render([hub, quiet, unreachable]);
    expect(el.querySelector('h2')!.textContent).toBe('Replace the session servers on 3 hosts?');
    const rows = [...el.querySelectorAll('[data-testid="replace-choice-host"]')];
    expect(rows.map((r) => r.getAttribute('data-connection'))).toEqual(['andy@hub:22', 'u@buildhost3:22', 'u@ab:22']);
    const summaries = rows.map((r) => r.querySelector('[data-testid="replace-choice-summary"]')!.textContent);
    expect(summaries).toEqual([
      '5 terminals — 3 working, 1 waiting for you',
      'Nothing running — replaced right away',
      'Could not ask u@ab:22 what is running on it'
    ]);
    // A host that could not be asked is never counted as empty.
    expect(el.querySelector('[data-testid="replace-choice-now"]')!.textContent!.trim()).toBe('Replace now — stops 5 terminals or more');
  });

  it('closes on Escape without choosing anything', () => {
    const { el, onChoose, onClose } = render([hub]);
    el.querySelector('[data-testid="replace-choice-dialog"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect(onClose).toHaveBeenCalledTimes(1);
    expect(onChoose).not.toHaveBeenCalled();
  });
});

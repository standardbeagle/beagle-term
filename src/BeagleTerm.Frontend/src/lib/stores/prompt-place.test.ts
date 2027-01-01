import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { desktopStore } from './desktop.svelte';
import { consoleStore } from './console.svelte';
import { sessionManagerStore } from './session-manager.svelte';
import { placeNotReady, promptPlace } from './prompt-place';
import type { ExecutionTarget } from './execution-actions.svelte';

/**
 * A `cd` to another host moves the console's prompt there; the tab's own session stays where it was, in whatever folder
 * it was last in. `/claude` read that session, and started an agent on the wrong machine in a leftover folder.
 */
const HOME = 'sm-home';
const BOX = 'sm-box';
const cli = { id: 'p1', type: 'powershell', cliRole: 'cli', sessionId: 's-1', sessionManagerId: HOME };
const at = (shell?: ExecutionTarget['shell']): ExecutionTarget => ({ desktopId: 'd1', processId: 'p1', ...(shell ? { shell } : {}) });
const box = { hostKey: 'dev@box:22', processId: 'm2' };

beforeEach(() => {
  consoleStore._reset();
  vi.spyOn(desktopStore, 'resolveExecutionTarget').mockReturnValue(cli as never);
  vi.spyOn(sessionManagerStore, 'getCwd').mockImplementation((id) => ({ [HOME]: '/old/folder', [BOX]: '/work/fivel' })[id ?? '']);
  vi.spyOn(sessionManagerStore, 'getSessionManager').mockReturnValue(undefined);
});
afterEach(() => { vi.restoreAllMocks(); consoleStore._reset(); });

describe('promptPlace', () => {
  it('is the tab\'s own shell and folder while the prompt is there', () => {
    expect(promptPlace(at())).toMatchObject({ sessionManagerId: HOME, cwd: '/old/folder', ownerProcessId: 'p1', sessionId: 's-1' });
  });

  it('after a jump is the other machine\'s shell and folder, and nothing of the tab\'s own', () => {
    const place = promptPlace(at({ ...box, sessionManagerId: BOX }));
    expect(place).toMatchObject({ sessionManagerId: BOX, cwd: '/work/fivel', ownerProcessId: 'm2' });
    expect(place.sessionId).toBeUndefined();
    // Still shown in the tab it was typed in.
    expect(place.process?.id).toBe('p1');
  });

  it('while the other machine connects is nowhere, never the tab\'s own shell', () => {
    expect(promptPlace(at(box))).toMatchObject({ sessionManagerId: undefined, cwd: undefined });
    expect(placeNotReady(at(box))).toContain('is not connected yet');
    expect(placeNotReady(at({ ...box, sessionManagerId: BOX }))).toBeNull();
    expect(placeNotReady(at())).toBeNull();
  });
});

describe('the machine the prompt names', () => {
  const hosts = [{ hostKey: 'local', number: 1 }, { hostKey: 'dev@box:22', number: 2, processId: 'm2' }];

  it('is read off the console\'s own settings', () => {
    consoleStore.applyRow('p1', { hosts, target: 'local', shell: 'pwsh' });
    expect(consoleStore.shellAt(cli as never)).toBeUndefined();
    consoleStore.applyRow('p1', { hosts, target: 'dev@box:22', shell: 'pwsh' });
    expect(consoleStore.shellAt(cli as never)).toEqual({ processId: 'm2', hostKey: 'dev@box:22', sessionManagerId: undefined });
    expect(consoleStore.shellAt({ ...cli, id: 'other' } as never)).toBeUndefined();
  });
});

describe('one reader', () => {
  // The bug was a second way to ask: these take what the user types, and the tab's own session is not where it runs.
  it.each(['Terminal.svelte', 'terminal/command-launch.svelte.ts', 'terminal/session-commands.ts', 'terminal/typed-transfers.ts', 'terminal/file-drop.svelte.ts',
      'CommandInput.svelte', 'command-input/prompt-target.svelte.ts', 'command-input/submit.svelte.ts', 'command-input/completions.svelte.ts', 'command-input/help.svelte.ts',
    'command-input/recall.svelte.ts', 'command-input/enhanced-preview.svelte.ts', 'command-input/last-command.svelte.ts', 'command-input/entry-keys.ts',
    'command-input/CompletionList.svelte', 'command-input/LastCommandLines.svelte', 'command-input/PromptPlace.svelte'])('%s never reads the tab\'s own session for a typed line', (file) => {
    const text = readFileSync(fileURLToPath(new URL(`../components/${file}`, import.meta.url)), 'utf8');
    expect(text.match(/(activeForegroundProcess|activeProc)\??\.sessionManagerId/g)).toBeNull();
  });
});

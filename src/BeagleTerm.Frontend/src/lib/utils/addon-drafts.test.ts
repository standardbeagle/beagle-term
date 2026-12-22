import { describe, expect, it } from 'vitest';
import {
  draftOfOffer, draftOfProgram, draftOfServer, draftOfStatus, nameFrom, newDraft, programErrors, programRequest, seemsToHoldSecret, serverOf, statusSettingOf,
} from './addon-drafts';

describe('the Add form', () => {
  it('turns a chosen program into the add-on it says it is', () => {
    const d = draftOfOffer({ name: 'ai-usage', command: 'ai-usage', args: ['--status'], about: 'What is left', installed: true, source: 'bundled' }, 'me@box:22');
    expect(d.host).toBe('me@box:22');
    expect(programRequest(d, false)).toEqual({ name: 'ai-usage', command: 'ai-usage', args: ['--status'], about: 'What is left', secrets: [], replace: false });
  });

  it('keeps what an edit does not show: a booking, another machine, a direct start', () => {
    const d = draftOfProgram('feed', 'local', { command: '/opt/my feed', args: ['--a b'], secrets: ['KEY'], host: 'hub', service: false, cores: 0.5, mem: 256 }, null);
    expect(d.command).toBe('"/opt/my feed" "--a b"');
    expect(programRequest(d, true)).toEqual({
      name: 'feed', command: '/opt/my feed', args: ['--a b'], about: '', secrets: ['KEY'], replace: true, host: 'hub', service: false, cores: 0.5, mem: 256,
    });
  });

  it('says what is wrong, by field', () => {
    expect(programErrors(newDraft(), [])).toEqual({ name: 'Give it a name.', command: 'Enter the program to run.' });
    expect(programErrors(newDraft({ name: 'Feed', command: 'x "y', secretsText: 'a-b' }), ['feed'])).toEqual({
      name: 'Feed is already on this host.', command: 'A quote is not closed.', secrets: '"a-b" is not a secret\'s name.',
    });
    expect(programErrors(newDraft({ name: 'feed', command: 'x' }), [])).toEqual({});
  });

  it('notices a key typed into a command line', () => {
    expect(seemsToHoldSecret('feed --api-key abc')).toBe(true);
    expect(seemsToHoldSecret('feed --token=abc')).toBe(true);
    expect(seemsToHoldSecret('feed --token --status')).toBe(false);
    expect(seemsToHoldSecret('token-counter --status')).toBe(false);
  });

  it('names a program from its file, never a name an add-on cannot have', () => {
    expect(nameFrom('/opt/tools/my feed.exe')).toBe('my-feed');
    expect(nameFrom('C:\\x\\..feed.cmd')).toBe('feed');
  });

  it('round-trips a status command and an MCP server', () => {
    const c = { id: 'cmd-1', label: 'Disk', command: 'df -h', host: 'local', intervalSeconds: null, timeoutSeconds: 5 };
    expect(statusSettingOf(draftOfStatus(c), 'cmd-1')).toEqual(c);
    const http = { name: 'gh', type: 'http' as const, url: 'https://x/mcp', headers: [{ name: 'Authorization', secret: 'GH', prefix: 'Bearer ' }] };
    expect(serverOf(draftOfServer(http))).toEqual(http);
    const stdio = { name: 's', type: 'stdio' as const, command: 'npx', args: ['-y', 'x y'], secrets: ['A', 'B'] };
    expect(serverOf(draftOfServer(stdio))).toEqual(stdio);
  });
});

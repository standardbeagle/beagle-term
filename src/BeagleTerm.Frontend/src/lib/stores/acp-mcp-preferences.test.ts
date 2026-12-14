import { describe, expect, it, vi } from 'vitest';

vi.mock('$lib/stores/messages', () => ({
  send: vi.fn(),
  on: vi.fn(() => () => {}),
  discardQueued: vi.fn(),
  onConnectionChange: vi.fn(() => () => {})
}));

import { parseServers, validateServer, type AcpMcpServerSetting } from './acp-mcp-preferences.svelte';

describe('acp MCP server settings', () => {
  it('reads only well-formed servers, and never a value field', () => {
    const list = parseServers(JSON.stringify([
      { name: 'gh', command: 'gh-mcp', args: ['--stdio'], secrets: ['GITHUB_TOKEN'], env: { GITHUB_TOKEN: 'leaked' } },
      { name: 'docs', type: 'http', url: 'https://x', headers: [{ name: 'Authorization', secret: 'DOCS', prefix: 'Bearer ' }, { name: 'X' }] },
      'junk', { type: 'stdio' },
    ]));
    expect(list).toEqual([
      { name: 'gh', type: 'stdio', command: 'gh-mcp', args: ['--stdio'], secrets: ['GITHUB_TOKEN'] },
      { name: 'docs', type: 'http', url: 'https://x', headers: [{ name: 'Authorization', secret: 'DOCS', prefix: 'Bearer ' }] },
    ]);
    expect(parseServers('not json')).toEqual([]);
  });

  it('refuses what the daemon would refuse', () => {
    const ok: AcpMcpServerSetting = { name: 'gh', type: 'stdio', command: 'gh-mcp' };
    expect(validateServer(ok, [])).toBeNull();
    expect(validateServer({ ...ok, name: 'beagleterm' }, [])).toMatch(/own server/);
    expect(validateServer(ok, [{ ...ok, name: 'GH' }])).toMatch(/already listed/);
    expect(validateServer({ ...ok, command: ' ' }, [])).toMatch(/command/);
    expect(validateServer({ ...ok, secrets: ['not a name'] }, [])).toMatch(/secret name/);
    expect(validateServer({ name: 'd', type: 'http', url: 'file:///etc' }, [])).toMatch(/URL/);
  });
});

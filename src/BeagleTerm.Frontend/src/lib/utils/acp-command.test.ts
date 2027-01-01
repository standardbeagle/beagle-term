import { describe, it, expect } from 'vitest';
import { filterAcpAgents, parseAcpCommand, readAcpAgentMenu } from './acp-command';

describe('parseAcpCommand', () => {
  it('reads bare /acp as the picker case', () => {
    expect(parseAcpCommand('/acp')).toEqual({ kind: 'bare' });
    expect(parseAcpCommand('  /acp   ')).toEqual({ kind: 'bare' });
  });

  it('reads /acp <name> as a named agent that skips the picker', () => {
    expect(parseAcpCommand('/acp copilot')).toEqual({ kind: 'named', command: 'copilot', args: [], label: 'ACP: copilot' });
  });

  it('passes a CLI and its arguments through verbatim', () => {
    expect(parseAcpCommand('/acp my-agent --serve "a b"')).toEqual({
      kind: 'named', command: 'my-agent --serve "a b"', args: ['--serve', 'a b'], label: 'ACP: my-agent'
    });
  });

  it('reads a leading --cwd on bare /acp, so the picker asks about that directory', () => {
    expect(parseAcpCommand('/acp --cwd ../web')).toEqual({ kind: 'bare', cwd: '../web' });
    expect(parseAcpCommand('/acp --cwd "my dir"')).toEqual({ kind: 'bare', cwd: 'my dir' });
  });

  it('reads a leading --cwd before a named agent and keeps the rest verbatim', () => {
    expect(parseAcpCommand('/acp --cwd ~/src codex --flag')).toEqual({
      kind: 'named', command: 'codex --flag', args: ['--flag'], label: 'ACP: codex', cwd: '~/src'
    });
  });

  it('reports a --cwd with no directory instead of opening the picker silently', () => {
    expect(parseAcpCommand('/acp --cwd')).toEqual({ kind: 'bare', cwdError: '--cwd needs a directory' });
  });

  it('reads --resume before the agent, beside --cwd in either order', () => {
    expect(parseAcpCommand('/acp --resume')).toEqual({ kind: 'bare', resume: true });
    expect(parseAcpCommand('/acp --resume agy')).toEqual({ kind: 'named', command: 'agy', args: [], label: 'ACP: agy', resume: true });
    expect(parseAcpCommand('/acp --resume --cwd ../web agy')).toMatchObject({ command: 'agy', cwd: '../web', resume: true });
    expect(parseAcpCommand('/acp --cwd ../web --resume agy')).toMatchObject({ command: 'agy', cwd: '../web', resume: true });
  });

  it('leaves the agent its own --resume', () => {
    expect(parseAcpCommand('/acp my-agent --resume x')).toEqual({
      kind: 'named', command: 'my-agent --resume x', args: ['--resume', 'x'], label: 'ACP: my-agent'
    });
  });

  it('is not /acp for other lines', () => {
    expect(parseAcpCommand('/acpx')).toBeNull();
    expect(parseAcpCommand('/claude')).toBeNull();
    expect(parseAcpCommand('echo /acp')).toBeNull();
  });
});

describe('readAcpAgentMenu', () => {
  it('reads the host reply and drops malformed entries', () => {
    const menu = readAcpAgentMenu({
      agents: [{ id: 'copilot', displayName: 'GitHub Copilot CLI', installHint: 'npm i' }, { displayName: 'no id' }, null],
      lastAgentId: 'cursor', preselect: 'cursor', useEnvCommand: false
    });
    expect(menu).toEqual({
      agents: [{ id: 'copilot', displayName: 'GitHub Copilot CLI', installHint: 'npm i' }],
      lastAgentId: 'cursor', preselect: 'cursor', useEnvCommand: false
    });
  });

  it('treats a missing reply as an empty menu that does not use the env command', () => {
    expect(readAcpAgentMenu(undefined)).toEqual({ agents: [], lastAgentId: null, preselect: null, useEnvCommand: false });
  });
});

describe('filterAcpAgents', () => {
  const agents = [
    { id: 'copilot', displayName: 'GitHub Copilot CLI' },
    { id: 'agy', displayName: 'Antigravity' },
    { id: 'cursor', displayName: 'Cursor' }
  ];

  it('keeps every agent for an empty query', () => {
    expect(filterAcpAgents(agents, '  ').map((a) => a.id)).toEqual(['copilot', 'agy', 'cursor']);
  });

  it('matches id or display name, case-insensitively, every word', () => {
    expect(filterAcpAgents(agents, 'GIT').map((a) => a.id)).toEqual(['copilot']);
    expect(filterAcpAgents(agents, 'anti').map((a) => a.id)).toEqual(['agy']);
    expect(filterAcpAgents(agents, 'github cli').map((a) => a.id)).toEqual(['copilot']);
    expect(filterAcpAgents(agents, 'zzz')).toEqual([]);
  });
});

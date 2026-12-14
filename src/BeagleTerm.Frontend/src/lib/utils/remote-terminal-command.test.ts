import { describe, expect, it } from 'vitest';
import { remoteTerminalCommand } from './remote-terminal-command';

describe('/ssh', () => {
  // The bug: both of these used to spawn on this computer (an empty command is its default shell).
  it('opens ssh to the host, never this computer’s shell', () => {
    expect(remoteTerminalCommand('/ssh dev@box')).toEqual({ command: 'ssh', args: ['-t', 'dev@box'] });
  });

  it('runs a command on the host, as typed, not here', () => {
    expect(remoteTerminalCommand(`/ssh prod rm -rf "old builds" && echo 'done'`)).toMatchObject({
      command: 'ssh',
      args: ['-t', 'prod', `rm -rf "old builds" && echo 'done'`]
    });
  });

  it('passes ssh’s own options through', () => {
    expect(remoteTerminalCommand('/ssh -p 2222 dev@box uptime')).toMatchObject({ args: ['-t', '-p', '2222', 'dev@box', 'uptime'] });
  });

  it('reads the addresses ssh can open and refuses the others', () => {
    expect(remoteTerminalCommand('/ssh ssh://dev@box:2222')).toMatchObject({ args: ['-t', 'ssh://dev@box:2222'] });
    expect(remoteTerminalCommand('/ssh workspace://dev@box')).toMatchObject({ args: ['-t', 'ssh://dev@box'] });
    expect(remoteTerminalCommand('/ssh wsl://Ubuntu')).toHaveProperty('error');
  });

  it('asks for a host instead of starting anything', () => {
    for (const line of ['/ssh', '/ssh   ', "/ssh ''"]) expect(remoteTerminalCommand(line)).toHaveProperty('error');
  });
});

describe('/docker', () => {
  it('runs inside the container, with a shell when none is named', () => {
    expect(remoteTerminalCommand('/docker web ls "a b"')).toMatchObject({ command: 'docker', args: ['exec', '-it', 'web', 'ls', 'a b'] });
    const shell = remoteTerminalCommand('/docker web') as { command: string; args: string[] };
    expect(shell.command).toBe('docker');
    expect(shell.args.slice(0, 4)).toEqual(['exec', '-it', 'web', 'sh']);
    expect(remoteTerminalCommand('/docker')).toHaveProperty('error');
  });
});

it('leaves every other line alone', () => {
  for (const line of ['/sshfs x', '/x ssh box', 'ssh box', '/dockerize']) expect(remoteTerminalCommand(line)).toBeNull();
});

import { describe, expect, it } from 'vitest';
import { remoteTargetOf, remoteTerminalCommand } from './remote-terminal-command';

describe('/ssh', () => {
  // The bug: both of these spawned on the tab's own host (an empty command is its default shell).
  it('opens ssh to the host, never the tab’s own shell', () => {
    expect(remoteTerminalCommand('/ssh dev@box')).toEqual({ command: 'ssh', args: ['-t', '--', 'dev@box'] });
  });

  it('hands the command to the host in one piece, as typed: nothing here reads its quotes or its ;', () => {
    expect(remoteTerminalCommand(`/ssh prod rm -rf "old builds"; echo $HOME && echo 'done'`)).toEqual({
      command: 'ssh',
      args: ['-t', '--', 'prod', `rm -rf "old builds"; echo $HOME && echo 'done'`]
    });
  });

  it('keeps ssh’s own options before the host', () => {
    expect(remoteTerminalCommand('/ssh -p 2222 -vA dev@box uptime')).toMatchObject({
      args: ['-t', '-p', '2222', '-vA', '--', 'dev@box', 'uptime']
    });
    expect(remoteTerminalCommand('/ssh -p2222 dev@box')).toMatchObject({ args: ['-t', '-p2222', '--', 'dev@box'] });
  });

  it('never takes an option for a host, or a word after the host for an option', () => {
    for (const line of ['/ssh -oProxyCommand=calc', '/ssh -- -oProxyCommand=calc', "/ssh '-Z' box", '/ssh -p 22', '/ssh -'])
      expect(remoteTerminalCommand(line), line).toHaveProperty('error');
    expect(remoteTerminalCommand('/ssh box -oProxyCommand=calc')).toMatchObject({ args: ['-t', '--', 'box', '-oProxyCommand=calc'] });
  });

  it('opens the addresses ssh can and refuses the others', () => {
    expect(remoteTerminalCommand('/ssh ssh://dev@box:2222')).toMatchObject({ args: ['-t', '--', 'ssh://dev@box:2222'] });
    expect(remoteTerminalCommand('/ssh workspace://dev@box')).toMatchObject({ args: ['-t', '--', 'ssh://dev@box'] });
    expect(remoteTerminalCommand('/ssh wsl://Ubuntu')).toHaveProperty('error');
  });

  it('asks for a host instead of starting anything', () => {
    for (const line of ['/ssh', '/ssh   ', "/ssh ''"]) expect(remoteTerminalCommand(line)).toHaveProperty('error');
  });
});

describe('/docker', () => {
  it('runs inside the container, with a shell when none is named', () => {
    expect(remoteTerminalCommand('/docker web ls "a b"')).toEqual({ command: 'docker', args: ['exec', '-it', '--', 'web', 'ls', 'a b'] });
    const shell = remoteTerminalCommand('/docker -u root web') as { args: string[] };
    expect(shell.args.slice(0, 7)).toEqual(['exec', '-it', '-u', 'root', '--', 'web', 'sh']);
  });

  it('refuses a container that reads as an option', () => {
    for (const line of ['/docker', '/docker --rm web', '/docker -- --privileged']) expect(remoteTerminalCommand(line), line).toHaveProperty('error');
  });
});

it('always names a program: only an empty one means the default shell', () => {
  for (const line of ['/ssh a', '/ssh a b', '/docker a', '/docker a b'])
    expect((remoteTerminalCommand(line) as { command: string }).command).toMatch(/^(ssh|docker)$/);
});

it('leaves every other line alone', () => {
  for (const line of ['/sshfs x', '/x ssh box', 'ssh box', '/dockerize']) expect(remoteTerminalCommand(line)).toBeNull();
});

describe('where a terminal’s program goes', () => {
  it('is read off the argv, however it was started', () => {
    expect(remoteTargetOf('ssh', ['-t', '--', 'dev@prod', 'uptime'])).toEqual({ name: 'prod', full: 'dev@prod' });
    expect(remoteTargetOf('C:\\Windows\\System32\\OpenSSH\\ssh.exe', ['-p', '22', 'prod'])?.name).toBe('prod');
    expect(remoteTargetOf('/usr/bin/ssh', ['ssh://dev@prod:2222'])?.name).toBe('prod');
    expect(remoteTargetOf('docker', ['exec', '-it', '--', 'web', 'sh'])?.name).toBe('web');
  });

  it('is nothing for a program that stays here', () => {
    expect(remoteTargetOf('docker', ['ps'])).toBeNull();
    expect(remoteTargetOf('htop', [])).toBeNull();
    expect(remoteTargetOf('', [])).toBeNull();
    expect(remoteTargetOf(undefined, undefined)).toBeNull();
  });
});

import { describe, expect, it } from 'vitest';
import {
  defaultUserNote,
  draftFromResolution,
  isConnectable,
  looksLikeHost,
  resolutionSource,
  resolutionTarget,
  tabName,
  type HostResolution
} from './host-box';

const literal: HostResolution = {
  input: '10.0.0.7',
  kind: 'workspace',
  uri: 'workspace://andy@10.0.0.7',
  host: '10.0.0.7',
  user: 'andy',
  userIsDefault: true,
  port: 22,
  portIsDefault: true,
  match: 'none',
  suggestedName: '10.0.0.7'
};

const viaAlias: HostResolution = {
  input: 'build4',
  kind: 'workspace',
  uri: 'workspace://build4',
  host: '10.0.0.4',
  user: 'ci',
  userIsDefault: false,
  port: 2204,
  portIsDefault: false,
  alias: 'build4',
  match: 'alias',
  suggestedName: 'build4'
};

describe('host box', () => {
  it('says who it logs in as, where, and on which port', () => {
    expect(resolutionTarget(literal)).toBe('andy@10.0.0.7');
    expect(resolutionTarget(viaAlias)).toBe('ci@10.0.0.4:2204');
    expect(resolutionTarget({ ...literal, host: 'fe80::1', port: 2200 })).toBe('andy@[fe80::1]:2200');
  });

  it('names the ~/.ssh/config Host it goes through, or says there is none', () => {
    expect(resolutionSource(literal)).toBe('not in ~/.ssh/config');
    expect(resolutionSource(viaAlias)).toBe('~/.ssh/config Host build4');
    expect(resolutionSource({ ...viaAlias, match: 'hostname' })).toBe('matches ~/.ssh/config Host build4');
  });

  it('points out a user name nobody chose', () => {
    expect(defaultUserNote(literal)).toContain('as andy, your user name here');
    expect(defaultUserNote(literal)).toContain('name@10.0.0.7');
    expect(defaultUserNote(viaAlias)).toBeNull();
  });

  it('is connectable only with a URI and no error', () => {
    expect(isConnectable(literal)).toBe(true);
    expect(isConnectable({ error: 'The port must be a number from 1 to 65535' })).toBe(false);
    expect(isConnectable(null)).toBe(false);
  });

  it('drafts a profile named by the alias or host, leaving a default user out', () => {
    expect(draftFromResolution(literal)).toEqual({
      name: '10.0.0.7',
      transportKind: 'ssh',
      hostname: '10.0.0.7',
      port: 22,
      username: undefined,
      authMethod: 'agent'
    });
    expect(draftFromResolution(viaAlias)).toMatchObject({ name: 'build4', hostname: 'build4', username: 'ci' });
    expect(draftFromResolution({ kind: 'wsl', uri: 'wsl://Ubuntu', host: 'Ubuntu', match: 'uri' }))
      .toEqual({ name: 'Ubuntu', transportKind: 'wsl', distro: 'Ubuntu' });
    expect(draftFromResolution({ error: 'no' })).toBeNull();
  });

  it('names the tab after the alias, else the host', () => {
    expect(tabName(viaAlias)).toBe('build4');
    expect(tabName(literal)).toBe('10.0.0.7');
  });

  it.each([
    ['beagle@10.0.0.7', true],
    ['10.0.0.7', true],
    ['10.0.0.7:2222', true],
    ['box.lan:2222', true],
    ['[fe80::1]:22', true],
    ['ls', false],
    ['git status', false],
    ['Get-Process', false],
    ['build4', false],
    ['./run.sh', false],
    ['1.5', false]
  ])('tells a host from a command: %s -> %s', (text, expected) => {
    expect(looksLikeHost(text)).toBe(expected);
  });
});

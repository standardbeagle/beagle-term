import { describe, it, expect, afterEach } from 'vitest';
import { desktopHomeKey, homeConnectionKey, homeKeyOfSource } from './desktop-home';
import { learnConnectionKey, resetLearnedConnectionKeys } from './connection';

/** Decision 3: the home is the daemon's stored fact; the window only maps it, and derives it only from an older daemon. */
describe('desktop home machine', () => {
  afterEach(() => resetLearnedConnectionKeys());

  it('stores what the daemon stores: local, else the source URI', () => {
    expect(homeKeyOfSource(undefined)).toBe('local');
    expect(homeKeyOfSource({ kind: 'local', uri: 'x' })).toBe('local');
    expect(homeKeyOfSource({ kind: 'wsl', uri: 'wsl://Ubuntu' })).toBe('wsl://Ubuntu');
  });

  it('maps a stored URI to the connection key a live terminal on that host has', () => {
    expect(homeConnectionKey(null)).toBeNull();
    expect(homeConnectionKey('local')).toBe('local');
    expect(homeConnectionKey('wsl://')).toBe('default');
    learnConnectionKey('workspace://dev@buildhost3', 'dev@buildhost3:22');
    expect(homeConnectionKey('workspace://dev@buildhost3')).toBe('dev@buildhost3:22');
  });

  it('reads the stored home over the first terminal, and falls back to it only when none is stored', () => {
    const processes = [{ type: 'browser', key: 'x' }, { type: 'pty', key: 'wsl-key' }, { type: 'powershell', key: 'local' }];
    const keyOf = (p: { key: string }) => p.key;
    expect(desktopHomeKey({ homeHostKey: 'local', processes }, keyOf)).toBe('local');
    expect(desktopHomeKey({ processes }, keyOf)).toBe('wsl-key');
    expect(desktopHomeKey({ processes: [] }, keyOf)).toBeNull();
  });
});

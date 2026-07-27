import { describe, it, expect } from 'vitest';
import { kindIcon, filterConnections, type ConnectionEntry } from './connection-autocomplete';

describe('kindIcon', () => {
  it('returns ~ for local', () => {
    expect(kindIcon('local')).toBe('~');
  });

  it('returns WSL for wsl', () => {
    expect(kindIcon('wsl')).toBe('WSL');
  });

  it('returns WS for workspace', () => {
    expect(kindIcon('workspace')).toBe('WS');
  });

  it('returns kind as-is for unknown kinds', () => {
    expect(kindIcon('custom-kind')).toBe('custom-kind');
  });
});

describe('filterConnections', () => {
  const connections: ConnectionEntry[] = [
    { kind: 'local', name: 'Local' },
    { kind: 'wsl', name: 'Ubuntu', uri: 'wsl://Ubuntu' },
    { kind: 'ssh', name: 'prod-server', uri: 'ssh://prod-server.example.com' },
    { kind: 'workspace', name: 'dev-box', uri: 'workspace://dev-box' },
  ];

  it('returns all items when filter is empty', () => {
    expect(filterConnections(connections, '')).toEqual(connections);
  });

  it('filters by partial name match', () => {
    const result = filterConnections(connections, 'prod');
    expect(result).toEqual([connections[2]]);
  });

  it('filters by kind', () => {
    const result = filterConnections(connections, 'wsl');
    expect(result).toEqual([connections[1]]);
  });

  it('matches case-insensitively', () => {
    const result = filterConnections(connections, 'UBUNTU');
    expect(result).toEqual([connections[1]]);
  });

  it('returns empty list when nothing matches', () => {
    const result = filterConnections(connections, 'nonexistent');
    expect(result).toEqual([]);
  });
});

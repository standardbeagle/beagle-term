import { describe, it, expect } from 'vitest';
import { connectionKindFromString } from './connection';

describe('connectionKindFromString', () => {
  it('returns ssh for ssh kind', () => {
    expect(connectionKindFromString('ssh')).toBe('ssh');
  });

  it('returns wsl for wsl kind', () => {
    expect(connectionKindFromString('wsl')).toBe('wsl');
  });

  it('returns docker for docker kind', () => {
    expect(connectionKindFromString('docker')).toBe('docker');
  });

  it('returns local for local kind', () => {
    expect(connectionKindFromString('local')).toBe('local');
  });

  it('returns ssh for workspace kind', () => {
    expect(connectionKindFromString('workspace')).toBe('ssh');
  });

  it('returns mosh for mosh kind', () => {
    expect(connectionKindFromString('mosh')).toBe('mosh');
  });

  it('returns local for unknown kind', () => {
    expect(connectionKindFromString('unknown-kind')).toBe('local');
  });

  it('returns local for empty string', () => {
    expect(connectionKindFromString('')).toBe('local');
  });
});

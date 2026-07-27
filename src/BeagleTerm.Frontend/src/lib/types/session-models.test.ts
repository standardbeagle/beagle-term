import { describe, it, expect } from 'vitest';
import {
  isValidTransition,
  tryTransition,
} from './session-models';
import type {
  SessionManagerModel,
  ProcessModel,
  HistoryEntryModel,
  ConnectionKind,
  SessionManagerState,
  ProcessKind,
  ProcessModelState,
  HistoryEntryKind,
} from './session-models';

describe('SessionManagerModel', () => {
  it('has all required fields', () => {
    const sm: SessionManagerModel = {
      id: 'sm-1',
      connectionKind: 'local',
      connectionUri: null,
      cwd: '/home/user',
      env: {},
      shellPath: '/bin/bash',
      state: 'connected',
    };

    expect(sm.id).toBe('sm-1');
    expect(sm.connectionKind).toBe('local');
    expect(sm.connectionUri).toBeNull();
    expect(sm.cwd).toBe('/home/user');
    expect(sm.env).toEqual({});
    expect(sm.shellPath).toBe('/bin/bash');
    expect(sm.state).toBe('connected');
  });

  it('accepts all connection kinds', () => {
    const kinds: ConnectionKind[] = ['local', 'ssh', 'wsl', 'docker'];
    kinds.forEach((kind) => {
      const sm: SessionManagerModel = {
        id: 'sm',
        connectionKind: kind,
        connectionUri: kind === 'ssh' ? 'ssh://user@host' : null,
        cwd: '/',
        env: {},
        shellPath: '/bin/sh',
        state: 'connected',
      };
      expect(sm.connectionKind).toBe(kind);
    });
  });

  it('accepts all session manager states', () => {
    const states: SessionManagerState[] = ['connected', 'reconnecting', 'disconnected', 'failed'];
    states.forEach((state) => {
      const sm: SessionManagerModel = {
        id: 'sm',
        connectionKind: 'local',
        connectionUri: null,
        cwd: '/',
        env: {},
        shellPath: '/bin/sh',
        state,
      };
      expect(sm.state).toBe(state);
    });
  });
});

describe('ProcessModel', () => {
  it('has all required fields', () => {
    const proc: ProcessModel = {
      id: 'p-1',
      sessionManagerId: 'sm-1',
      pid: 12345,
      kind: 'pty',
      command: '/bin/bash',
      name: 'bash',
      state: 'running',
      exitCode: null,
      cols: 80,
      rows: 24,
      history: [],
      startedAt: '2026-04-01T00:00:00Z',
      exitedAt: null,
    };

    expect(proc.id).toBe('p-1');
    expect(proc.sessionManagerId).toBe('sm-1');
    expect(proc.pid).toBe(12345);
    expect(proc.kind).toBe('pty');
    expect(proc.command).toBe('/bin/bash');
    expect(proc.name).toBe('bash');
    expect(proc.state).toBe('running');
    expect(proc.exitCode).toBeNull();
    expect(proc.cols).toBe(80);
    expect(proc.rows).toBe(24);
    expect(proc.history).toEqual([]);
    expect(proc.startedAt).toBe('2026-04-01T00:00:00Z');
    expect(proc.exitedAt).toBeNull();
  });

  it('accepts all process kinds', () => {
    const kinds: ProcessKind[] = ['pty', 'job', 'console'];
    kinds.forEach((kind) => {
      const proc: ProcessModel = {
        id: 'p',
        sessionManagerId: 'sm',
        pid: null,
        kind,
        command: 'cmd',
        name: 'n',
        state: 'running',
        exitCode: null,
        cols: 80,
        rows: 24,
        history: [],
        startedAt: '2026-04-01T00:00:00Z',
        exitedAt: null,
      };
      expect(proc.kind).toBe(kind);
    });
  });
});

describe('HistoryEntryModel', () => {
  it('has all required fields', () => {
    const entry: HistoryEntryModel = {
      id: 'h-1',
      seq: 42,
      timestamp: '2026-04-01T00:00:00Z',
      kind: 'output',
      data: 'hello world',
    };

    expect(entry.id).toBe('h-1');
    expect(entry.seq).toBe(42);
    expect(entry.timestamp).toBe('2026-04-01T00:00:00Z');
    expect(entry.kind).toBe('output');
    expect(entry.data).toBe('hello world');
  });

  it('accepts all history entry kinds', () => {
    const kinds: HistoryEntryKind[] = ['output', 'object', 'error', 'snapshot', 'system'];
    kinds.forEach((kind) => {
      const entry: HistoryEntryModel = {
        id: 'h',
        seq: 1,
        timestamp: '2026-04-01T00:00:00Z',
        kind,
        data: null,
      };
      expect(entry.kind).toBe(kind);
    });
  });
});

describe('ProcessModelState transitions', () => {
  describe('isValidTransition', () => {
    it.each([
      ['running', 'backgrounded'],
      ['running', 'exited'],
      ['running', 'detached'],
      ['backgrounded', 'running'],
      ['backgrounded', 'exited'],
      ['backgrounded', 'detached'],
      ['detached', 'running'],
      ['detached', 'exited'],
    ] as [ProcessModelState, ProcessModelState][])(
      'allows %s -> %s',
      (from, to) => {
        expect(isValidTransition(from, to)).toBe(true);
      },
    );

    it.each([
      ['exited', 'running'],
      ['exited', 'backgrounded'],
      ['exited', 'detached'],
      ['exited', 'exited'],
      ['detached', 'backgrounded'],
    ] as [ProcessModelState, ProcessModelState][])(
      'rejects %s -> %s',
      (from, to) => {
        expect(isValidTransition(from, to)).toBe(false);
      },
    );

    it.each([
      ['running', 'running'],
      ['backgrounded', 'backgrounded'],
      ['detached', 'detached'],
    ] as [ProcessModelState, ProcessModelState][])(
      'rejects self-transition %s -> %s',
      (from, to) => {
        expect(isValidTransition(from, to)).toBe(false);
      },
    );
  });

  describe('tryTransition', () => {
    it('returns new state for valid transitions', () => {
      const proc = { state: 'running' as ProcessModelState };
      expect(tryTransition(proc, 'backgrounded')).toBe('backgrounded');
    });

    it('returns null for invalid transitions', () => {
      const proc = { state: 'exited' as ProcessModelState };
      expect(tryTransition(proc, 'running')).toBeNull();
    });

    it('does not mutate input process', () => {
      const proc = { state: 'running' as ProcessModelState };
      tryTransition(proc, 'backgrounded');
      expect(proc.state).toBe('running');
    });
  });
});
